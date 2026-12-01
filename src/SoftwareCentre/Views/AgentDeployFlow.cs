using System.Windows;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Deploy;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>Credentialed push install / reinstall of the agent (Detection & deploy, Policies, Computers).</summary>
public static class AgentDeployFlow
{
    /// <param name="targets">Host names or IP addresses.</param>
    /// <param name="status">Per-target progress callback (target, message).</param>
    /// <returns>Targets that succeeded, or null if cancelled.</returns>
    public static async Task<List<string>?> DeployAsync(Window? owner, IReadOnlyList<string> targets, bool reinstall, Action<string, string>? status = null, bool askPolicy = true)
    {
        var snap = ServerContext.Snapshot;
        if (snap == null) { Ui.Error("Server unavailable", "The server snapshot could not be loaded."); return null; }

        var title = reinstall ? "Reinstall agent" : "Deploy agent";
        var defaultUser = SystemInfo.IsDomainJoined ? $"{SystemInfo.Domain.Split('.')[0].ToUpperInvariant()}\\" : ".\\Administrator";
        var form = new FormDialog(owner, title,
                $"{(reinstall ? "Reinstall" : "Install")} the agent on {targets.Count} computer(s): {string.Join(", ", targets.Take(8))}{(targets.Count > 8 ? "…" : "")}. " +
                (reinstall ? "The computer keeps its identifier, policy and software (matched by MAC address)." : ""), reinstall ? "Reinstall" : "Deploy")
            .Text("user", "Administrator account", defaultUser, "DOMAIN\\user, user@domain, or .\\LocalAdmin for workgroup computers.", required: true)
            .Password("password", "Password");
        if (!reinstall)
        {
            form.Check("approve", "Approve these computers automatically when their agents join", true, "Uses a one-day deployment token instead of the join key.");
            if (askPolicy)
                form.Choice("node", "Place new computers in", new[] { ("Unassigned", "") }.Concat(snap.Policies.Select(p => (ServerStore.PolicyPathOf(snap.Policies, p.Id) + (p.IsFolder ? "  (folder)" : ""), p.Id)).OrderBy(x => x.Item1)), "",
                    "Re-installed computers recognised by MAC address keep their existing policy.");
        }
        form.Validate(f => f.S("password").Length == 0 ? "Enter the password." : null);
        if (!form.ShowForm()) return null;

        var cred = new RemoteCredential(form.S("user"), form.S("password"));
        var node = reinstall ? null : form.V<string>("node");
        var token = await ServerContext.GetAsync(c => c.CreateEnrolmentTokenAsync(new EnrolmentTokenRequest
        {
            AutoApprove = reinstall || form.B("approve"),
            ValidHours = 24,
            PolicyNodeId = string.IsNullOrEmpty(node) ? null : node,
        }));
        string fqdn;
        try { fqdn = System.Net.Dns.GetHostEntry(Environment.MachineName).HostName; } catch { fqdn = Environment.MachineName; }
        var bootstrap = new SetupBootstrap
        {
            ServerUrl = $"https://{fqdn}:{ServerHost.LoadConfig().Port}",
            Thumbprint = snap.Info.Thumbprint,
            EnrolmentToken = token?.Token,
        };

        AuditLog.Info("Deploy", $"{title} on {targets.Count} computer(s) as {form.S("user")} (server {bootstrap.ServerUrl}).");
        var ok = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(targets.Select(async target =>
        {
            await gate.WaitAsync();
            try
            {
                status?.Invoke(target, "Starting…");
                var result = await RemoteDeployer.DeployAgentAsync(target, cred, bootstrap,
                    msg =>
                    {
                        AuditLog.Info("Deploy", msg);
                        var text = msg.Contains(':') ? msg[(msg.IndexOf(':') + 1)..].Trim() : msg;
                        Application.Current.Dispatcher.BeginInvoke(() => status?.Invoke(target, text));
                    }, CancellationToken.None);
                status?.Invoke(target, result.Success ? "Agent installed ✓" : $"Failed: {result.Message}");
                AuditLog.Write(result.Success ? AuditLevel.Success : AuditLevel.Error, "Deploy", $"{target}: {result.Message}");
                if (result.Success) ok.Add(target);
            }
            finally { gate.Release(); }
        }));
        await ServerContext.RefreshAsync();
        var failed = targets.Count - ok.Count;
        if (failed > 0) Ui.Error($"{title} failed on {failed} computer(s)", "See the Activity log for details.");
        else Ui.Info(reinstall ? "Agent reinstalled" : "Agents deployed", $"Done on {ok.Count} computer(s).");
        return ok.ToList();
    }
}
