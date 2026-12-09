using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Server;

public sealed class RecheckRequest
{
    public List<string> NodeIds { get; set; } = new();
    public List<string> ClientIds { get; set; } = new();
}

public sealed class FixRequest
{
    public List<string> ClientIds { get; set; } = new();
    public FixAction Fix { get; set; }
}

public sealed class RunModeRequest
{
    public List<string> ClientIds { get; set; } = new();
    /// <summary>null = leave it to the computer (the workstation's choice, or System).</summary>
    public AgentRunMode? Mode { get; set; }
    public bool Locked { get; set; }
}

public sealed class RetryRequest
{
    public string ClientId { get; set; } = "";
    public PackageSource Source { get; set; }
    public string PackageId { get; set; } = "";
    public PackageAction Action { get; set; } = PackageAction.Install;
}

public sealed class LinesResponse { public List<string> Lines { get; set; } = new(); }

public sealed partial class ServerHost
{
    /// <summary>Recheck, Retry, Fix it and agent run modes (1.0.9.1). Each shows as a Software Centre task.</summary>
    void MapTroubleshooting(WebApplication app, ServerStore s, Func<HttpRequest, bool> isAdmin, Func<HttpRequest, string> by)
    {
        app.MapPost("/api/admin/recheck", (HttpRequest h, RecheckRequest r) =>
        {
            if (!isAdmin(h)) return Results.Unauthorized();
            var who = by(h);
            var outcome = s.Recheck(r.NodeIds, r.ClientIds, who);
            var names = s.PoliciesSnapshot().Where(n => r.NodeIds.Contains(n.Id)).Select(n => n.Name).ToList();
            var title = names.Count > 0 ? $"Recheck: {string.Join(", ", names)}" : "Recheck computers";
            _ = Task.Run(async () =>
            {
                using var task = LinuxMgr?.Ops.Begin(title, $"Requested by {who}");
                foreach (var line in outcome.Lines) task?.Info(line);
                if (outcome.Agents + outcome.OlderAgents > 0)
                    task?.Info($"Windows computers get the request at their next check-in (usually within a minute) and report results to the Activity log.");
                var failed = 0;
                foreach (var id in outcome.LinuxHostIds)
                    if (LinuxMgr != null && !await LinuxMgr.CheckAsync(id, $"Recheck by {who}", _stop.Token)) failed++;
                var total = outcome.Agents + outcome.OlderAgents + outcome.LinuxHostIds.Count;
                if (total == 0) task?.Result("No computers in that policy or folder.");
                else if (failed > 0) task?.Fail($"{failed} of {outcome.LinuxHostIds.Count} Linux computer(s) failed; Windows computers: {outcome.Agents + outcome.OlderAgents} asked to re-apply.");
                else task?.Result($"{outcome.Agents + outcome.OlderAgents} Windows computer(s) asked to re-apply{(outcome.InstallsQueued > 0 ? $" ({outcome.InstallsQueued} install(s) queued for older agents)" : "")}; {outcome.LinuxHostIds.Count} Linux computer(s) checked.");
            });
            Compliance?.RequestEvaluation("recheck requested");
            return Results.Ok(new LinesResponse { Lines = outcome.Lines });
        });

        app.MapPost("/api/admin/clients/fix", (HttpRequest h, FixRequest r) =>
        {
            if (!isAdmin(h)) return Results.Unauthorized();
            var who = by(h);
            var lines = s.QueueFix(r.ClientIds, r.Fix, who);
            using (var task = LinuxMgr?.Ops.Begin($"Fix: {Troubleshooter.FixText(r.Fix)}", $"Requested by {who}"))
            {
                foreach (var line in lines) task?.Info(line);
                task?.Result(lines.Count == 1 ? lines[0] : $"{lines.Count} computer(s): queued.");
            }
            return Results.Ok(new LinesResponse { Lines = lines });
        });

        app.MapPost("/api/admin/clients/runmode", (HttpRequest h, RunModeRequest r) =>
        {
            if (!isAdmin(h)) return Results.Unauthorized();
            s.SetRunMode(r.ClientIds, r.Mode, r.Locked, by(h));
            return Results.Ok();
        });

        app.MapPost("/api/admin/clients/retry", (HttpRequest h, RetryRequest r) =>
        {
            if (!isAdmin(h)) return Results.Unauthorized();
            var error = s.Retry(r.ClientId, r.Source, r.PackageId, r.Action, by(h));
            return error == null ? Results.Ok() : Results.BadRequest(error);
        });
    }
}
