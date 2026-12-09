using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Server;

public sealed class RecheckOutcome
{
    /// <summary>Windows agents told to re-apply their policy (1.0.9.1+ agents).</summary>
    public int Agents { get; set; }
    /// <summary>Older agents: installs queued for software they're missing.</summary>
    public int OlderAgents { get; set; }
    public int InstallsQueued { get; set; }
    /// <summary>Linux computers to check (the caller runs those checks).</summary>
    public List<string> LinuxHostIds { get; set; } = new();
    public List<string> Lines { get; set; } = new();
}

/// <summary>Recheck, Retry, Fix it and agent run modes (1.0.9.1).</summary>
public sealed partial class ServerStore
{
    /// <summary>Raises a notification with its details (computer, package, cause, fix); falls back to <see cref="Notify"/>.</summary>
    public Action<NotificationItem>? NotifyItem { get; set; }

    /// <summary>Keeps the latest failure per cause on the computer (shown on the Computers page and in Troubleshoot).</summary>
    static void RecordProblem(ClientRecord c, Diagnosis d, DeploymentResult r)
    {
        c.Problems.RemoveAll(p => p.Code == d.Code.ToString());
        c.Problems.Insert(0, new AgentProblem
        {
            Code = d.Code.ToString(), Title = d.Title, At = r.Timestamp, Remediation = r.Remediation,
            Detail = $"{r.Action} of {r.Name} failed: {r.Message}",
        });
        if (c.Problems.Count > 10) c.Problems.RemoveRange(10, c.Problems.Count - 10);
    }

    /// <summary>A computer's placement is the node or anywhere below it.</summary>
    bool IsAtOrBelow(string? placement, string nodeId)
    {
        var guard = 0;
        for (var cur = placement; cur != null && guard++ < 64; cur = _state.Policies.FirstOrDefault(n => n.Id == cur)?.ParentId)
            if (cur == nodeId) return true;
        return false;
    }

    /// <summary>
    /// Re-applies policies now on every computer in the given policies/folders (at any depth) and the given computers:
    /// failed installs are retried and anything missing (e.g. an app just added) is installed. 1.0.9.1 agents get a
    /// Recheck job; older agents get an install job for each assigned app they don't have yet. It's an administrator's
    /// request, so it counts as a manual deployment (emergency suspensions still hold it).
    /// </summary>
    public RecheckOutcome Recheck(IReadOnlyCollection<string> nodeIds, IReadOnlyCollection<string> clientIds, string by)
    {
        var outcome = new RecheckOutcome();
        lock (_gate)
        {
            bool InScope(string id, string? placement) => clientIds.Contains(id) || nodeIds.Any(n => placement != null && IsAtOrBelow(placement, n));
            foreach (var c in _state.Clients.Where(c => c.Status == ClientStatus.Approved && InScope(c.Id, c.PolicyNodeId)))
            {
                var trigger = $"Recheck by {by}";
                if (c.Supports("actions-2"))
                {
                    if (!c.PendingActions.Any(a => a.Type == AgentActionType.Recheck))
                        c.PendingActions.Add(new AgentAction { Type = AgentActionType.Recheck, Trigger = trigger });
                    outcome.Agents++;
                    outcome.Lines.Add($"{c.Name}: re-applying its policy.");
                }
                else
                {
                    var have = c.Managed.Select(m => m.Key).Concat(c.Inventory.Select(i => PackageInfo.MakeKey(i.Source, i.Id))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var missing = DesiredFor(c).Where(d => !have.Contains(d.Key)).ToList();
                    foreach (var item in missing.Where(i => !c.PendingActions.Any(a => a.Type == AgentActionType.Install && a.Item?.Key == i.Key)))
                    {
                        c.PendingActions.Add(new AgentAction { Type = AgentActionType.Install, Item = item.Clone(), Trigger = trigger });
                        outcome.InstallsQueued++;
                    }
                    outcome.OlderAgents++;
                    outcome.Lines.Add(missing.Count == 0
                        ? $"{c.Name}: nothing missing (agent {c.AgentVersion}; update it for full Recheck)."
                        : $"{c.Name}: queued {missing.Count} install(s): {string.Join(", ", missing.Take(6).Select(m => m.DisplayName))}{(missing.Count > 6 ? "…" : "")}.");
                }
                if (!c.PendingActions.Any(a => a.Type == AgentActionType.Inventory))
                    c.PendingActions.Add(new AgentAction { Type = AgentActionType.Inventory, Trigger = trigger });
            }
            foreach (var h in _state.LinuxHosts.Where(h => InScope(h.Id, h.PolicyNodeId)))
            {
                outcome.LinuxHostIds.Add(h.Id);
                outcome.Lines.Add($"{h.Name} (Linux): checking and installing policy packages.");
            }
            Save();
        }
        AuditLog.Info("Policies", $"Recheck by {by}: {outcome.Agents + outcome.OlderAgents} Windows computer(s), {outcome.LinuxHostIds.Count} Linux computer(s).");
        return outcome;
    }

    /// <summary>Queues the failed job again (Retry on a notification or a failed result).</summary>
    public string? Retry(string clientId, PackageSource source, string packageId, PackageAction action, string by)
    {
        lock (_gate)
        {
            var c = _state.Clients.FirstOrDefault(x => x.Id == clientId);
            if (c == null) return "That computer no longer exists.";
            if (packageId == "SoftwareCentre.Fix") return "Use Fix it to run the fix again.";
            var key = PackageInfo.MakeKey(source, packageId);
            var name = c.History.FirstOrDefault(x => PackageInfo.MakeKey(x.Source, x.Id) == key)?.Name ?? "";
            var item = DesiredFor(c).FirstOrDefault(d => d.Key == key)?.Clone() ?? new SoftwareItem { Source = source, Id = packageId, Name = name };
            var type = action switch { PackageAction.Uninstall => AgentActionType.Uninstall, PackageAction.Upgrade => AgentActionType.Upgrade, _ => AgentActionType.Install };
            c.PendingActions.Add(new AgentAction { Type = type, Item = item, Trigger = $"Retry by {by}" });
            Save();
            AuditLog.Info("Server", $"Retry of {action} {item.DisplayName} queued for {c.Name} (by {by}).");
            return null;
        }
    }

    /// <summary>
    /// "Fix it": runs a fix on computers. Run mode fixes change the run mode; agent fixes (Visual C++ runtime, winget
    /// repair, source reset) need a 1.0.9.1 agent — older agents are updated first, after which they fix it themselves.
    /// </summary>
    public List<string> QueueFix(IReadOnlyCollection<string> clientIds, FixAction fix, string by)
    {
        var lines = new List<string>();
        lock (_gate)
        {
            foreach (var c in _state.Clients.Where(c => clientIds.Contains(c.Id)))
            {
                switch (fix)
                {
                    case FixAction.UseHybridMode:
                    case FixAction.UseUserSessionMode:
                        var mode = fix == FixAction.UseHybridMode ? AgentRunMode.Hybrid : AgentRunMode.UserSession;
                        SetRunModeLocked(c, mode, c.RunModeLocked, by);
                        c.PendingActions.Add(new AgentAction { Type = AgentActionType.Recheck, Trigger = $"Fix by {by}" });
                        lines.Add(c.Supports("runmode-1") ? $"{c.Name}: run mode set to {mode}; retrying." : $"{c.Name}: run mode set to {mode} (applies once its agent is updated to 1.0.9.1).");
                        break;
                    case FixAction.Retry:
                        if (c.Supports("actions-2")) c.PendingActions.Add(new AgentAction { Type = AgentActionType.Recheck, Trigger = $"Retry by {by}" });
                        lines.Add($"{c.Name}: retrying failed installs.");
                        break;
                    case FixAction.RestartComputer:
                        lines.Add($"{c.Name}: restart it from Windows (or wait for its policy's restart settings), then Retry.");
                        break;
                    default:
                        if (c.Supports("actions-2"))
                        {
                            c.PendingActions.Add(new AgentAction { Type = AgentActionType.Remediate, Fix = fix.ToString(), Trigger = $"Fix by {by}" });
                            lines.Add($"{c.Name}: {Troubleshooter.FixText(fix).ToLowerInvariant()} queued.");
                        }
                        else
                        {
                            if (!c.PendingActions.Any(a => a.Type == AgentActionType.UpdateAgent))
                                c.PendingActions.Add(new AgentAction { Type = AgentActionType.UpdateAgent, Trigger = $"Fix by {by}" });
                            lines.Add($"{c.Name}: its agent ({c.AgentVersion ?? "older"}) can't run fixes, so it's being updated; 1.0.9.1 agents fix this by themselves and retry.");
                        }
                        break;
                }
            }
            Save();
        }
        AuditLog.Info("Server", $"Fix \"{Troubleshooter.FixText(fix)}\" requested by {by}: {string.Join(" ", lines)}");
        return lines;
    }

    void SetRunModeLocked(ClientRecord c, AgentRunMode? mode, bool locked, string by)
    {
        c.RunMode = mode;
        c.RunModeSetAt = DateTimeOffset.Now;
        c.RunModeLocked = mode != null && locked;
        AuditLog.Info("Server", $"{c.Name}: agent run mode {(mode == null ? "left to the computer" : $"set to {mode}{(c.RunModeLocked ? " (locked)" : "")}")} by {by}.");
    }

    /// <summary>Sets (or clears, with null) the run mode chosen on the server; locked = the workstation can't change it.</summary>
    public void SetRunMode(IReadOnlyCollection<string> clientIds, AgentRunMode? mode, bool locked, string by)
    {
        lock (_gate)
        {
            foreach (var c in _state.Clients.Where(c => clientIds.Contains(c.Id))) SetRunModeLocked(c, mode, locked, by);
            Save();
        }
    }
}
