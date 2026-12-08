using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SoftwareCentre.Core.Compliance;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Server;

public sealed class ComplianceSaveRequest
{
    public CompliancePolicy Policy { get; set; } = new();
    /// <summary>Operating Policies to assign it to (replacing its current assignments); null = leave assignments alone.</summary>
    public List<string>? AssignTo { get; set; }
    public bool ConfirmAutomatic { get; set; }
}

public sealed class ComplianceIdResponse { public string Id { get; set; } = ""; }

public sealed class ModeRequest
{
    public EnforcementMode Mode { get; set; }
    public bool Confirm { get; set; }
    public string? Reason { get; set; }
}

public sealed class NameRequest { public string Name { get; set; } = ""; }
public sealed class EnabledRequest { public bool Enabled { get; set; } }
public sealed class AssignRequest { public List<string> NodeIds { get; set; } = new(); public bool Replace { get; set; } }
public sealed class NodeIdsRequest { public List<string> NodeIds { get; set; } = new(); }
public sealed class SimulateRequest { public CompliancePolicy Policy { get; set; } = new(); public List<string>? AssignTo { get; set; } }
public sealed class RolloutActionRequest { public string? RingId { get; set; } public string? Reason { get; set; } }
public sealed class RingRequest { public string EndpointId { get; set; } = ""; public string? RingId { get; set; } }
public sealed class ResumeRequest { public string? Note { get; set; } public int? ReducedConcurrency { get; set; } public int Hours { get; set; } = 4; }
public sealed class InventoryRefreshRequest { public List<string> EndpointIds { get; set; } = new(); }

public sealed partial class ServerHost
{
    /// <summary>Compliance, emergency suspension and task-history endpoints (administrators only).</summary>
    void MapCompliance(WebApplication app, ServerStore s, Func<HttpRequest, bool> isAdmin, Func<HttpRequest, string> by)
    {
        IResult Admin(HttpRequest h, Func<IResult> f) => isAdmin(h) ? f() : Results.Unauthorized();
        IResult Done(string? error) => error == null ? Results.Ok() : Results.BadRequest(error);
        ComplianceService C() => Compliance!;

        app.MapGet("/api/admin/compliance", (HttpRequest h) => Admin(h, () => Results.Ok(C().Snapshot())));

        app.MapPost("/api/admin/compliance/policies", (HttpRequest h, ComplianceSaveRequest r) => Admin(h, () =>
        {
            var error = C().Save(r.Policy, r.AssignTo, r.ConfirmAutomatic, by(h), out var id);
            return error == null ? Results.Ok(new ComplianceIdResponse { Id = id }) : Results.BadRequest(error);
        }));
        app.MapDelete("/api/admin/compliance/policies/{id}", (HttpRequest h, string id) => Admin(h, () => Done(C().Delete(id, by(h)))));
        app.MapPost("/api/admin/compliance/policies/{id}/mode", (HttpRequest h, string id, ModeRequest r) => Admin(h, () => Done(C().SetMode(id, r.Mode, r.Confirm, by(h), r.Reason))));
        app.MapPost("/api/admin/compliance/policies/{id}/enabled", (HttpRequest h, string id, EnabledRequest r) => Admin(h, () => Done(C().SetEnabled(id, r.Enabled, by(h)))));
        app.MapPost("/api/admin/compliance/policies/{id}/rename", (HttpRequest h, string id, NameRequest r) => Admin(h, () => Done(C().Rename(id, r.Name, by(h)))));
        app.MapPost("/api/admin/compliance/policies/{id}/clone", (HttpRequest h, string id, NameRequest r) => Admin(h, () =>
        {
            var error = C().Clone(id, r.Name, by(h), out var newId);
            return error == null ? Results.Ok(new ComplianceIdResponse { Id = newId }) : Results.BadRequest(error);
        }));
        app.MapPost("/api/admin/compliance/policies/{id}/assign", (HttpRequest h, string id, AssignRequest r) => Admin(h, () => Done(C().Assign(id, r.NodeIds, r.Replace, by(h)))));
        app.MapPost("/api/admin/compliance/policies/{id}/ring", (HttpRequest h, string id, RingRequest r) => Admin(h, () => Done(C().SetEndpointRing(id, r.EndpointId, r.RingId, by(h)))));
        app.MapPost("/api/admin/compliance/unassign/{nodeId}", (HttpRequest h, string nodeId) => Admin(h, () => Done(C().Unassign(nodeId, by(h)))));
        app.MapPost("/api/admin/compliance/release-impact", (HttpRequest h, NodeIdsRequest r) => Admin(h, () => Results.Ok(C().ReleaseImpact(r.NodeIds))));
        app.MapPost("/api/admin/compliance/simulate", (HttpRequest h, SimulateRequest r) => Admin(h, () => Results.Ok(C().Simulate(r.Policy, r.AssignTo, by(h)))));
        app.MapPost("/api/admin/compliance/evaluate", (HttpRequest h) => Admin(h, () =>
        {
            var who = by(h);
            _ = Task.Run(async () =>
            {
                using var task = LinuxMgr?.Ops.Begin("Assessing compliance", $"Requested by {who}");
                try { await C().EvaluateAllAsync($"requested by {who}", _stop.Token, task); }
                catch (Exception ex) { task?.Fail(ex.Message); }
            });
            return Results.Ok();
        }));
        app.MapPost("/api/admin/compliance/refresh-inventory", (HttpRequest h, InventoryRefreshRequest r) => Admin(h, () =>
        {
            // Read-only: agents send inventory, Linux computers are checked without installing or removing anything.
            var who = by(h);
            var hosts = s.LinuxHostsSnapshot().Select(x => x.Id).ToHashSet();
            foreach (var id in r.EndpointIds.Distinct())
            {
                if (hosts.Contains(id)) { var hid = id; _ = Task.Run(() => LinuxMgr!.CheckAsync(hid, $"Inventory refresh by {who}", _stop.Token, readOnly: true)); }
                else s.QueueAction(id, new AgentAction { Type = AgentActionType.Inventory, Trigger = $"Inventory refresh by {who}" }, who);
            }
            C().RequestEvaluation("inventory refresh requested");
            return Results.Ok();
        }));
        app.MapPost("/api/admin/compliance/rollouts/{id}/{action}", (HttpRequest h, string id, string action, RolloutActionRequest r) => Admin(h, () =>
            Done(C().RolloutAction(id, action, r.RingId, by(h), r.Reason))));

        app.MapPost("/api/admin/compliance/exceptions", (HttpRequest h, ComplianceException x) => Admin(h, () => Done(C().AddException(x, by(h)))));
        app.MapDelete("/api/admin/compliance/exceptions/{id}", (HttpRequest h, string id) => Admin(h, () => Done(C().RevokeException(id, by(h)))));

        app.MapPost("/api/admin/compliance/suspensions", (HttpRequest h, EmergencySuspension x) => Admin(h, () => Done(C().Suspend(x, by(h)))));
        app.MapPost("/api/admin/compliance/suspensions/impact", (HttpRequest h, EmergencySuspension x) => Admin(h, () => Results.Ok(C().Impact(x))));
        app.MapPost("/api/admin/compliance/suspensions/{id}/resume", (HttpRequest h, string id, ResumeRequest r) => Admin(h, () =>
            Done(C().Resume(id, by(h), r.Note, r.ReducedConcurrency, r.Hours))));

        app.MapGet("/api/admin/tasks/history", (HttpRequest h, int? hours) => Admin(h, () => Results.Ok(LinuxMgr!.Ops.History(TimeSpan.FromHours(Math.Clamp(hours ?? 24, 1, 24 * 31))))));
        app.MapGet("/api/admin/tasks/{id}", (HttpRequest h, string id, int? from) => Admin(h, () => Results.Ok(LinuxMgr!.Ops.OutputAny(id, from ?? 0))));
    }
}
