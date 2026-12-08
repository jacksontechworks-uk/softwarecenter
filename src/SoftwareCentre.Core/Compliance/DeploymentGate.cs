using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Core.Compliance;

/// <summary>What kind of software change is about to happen.</summary>
public enum DeploymentKind
{
    /// <summary>The agent's (or Linux schedule's) own automatic updates.</summary>
    AutomaticUpdate = 0,
    /// <summary>Installing software assigned by an Operating Policy (or removing software taken out of it).</summary>
    AssignmentChange = 1,
    /// <summary>A restart scheduled automatically after updates.</summary>
    AutomaticRestart = 2,
    /// <summary>An administrator's explicit action (install now, deploy update, restart now).</summary>
    Manual = 3,
    /// <summary>A Compliance Policy rollout.</summary>
    Rollout = 4,
}

public sealed class GateRequest
{
    public bool Linux { get; init; }
    public string EndpointId { get; init; } = "";
    public string? PlacementId { get; init; }
    public DeploymentKind Kind { get; init; }
    public string? AppKey { get; init; }
    public string? Version { get; init; }
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
}

public sealed class GateResult
{
    public bool Allowed => Reasons.Count == 0;
    public List<string> Reasons { get; } = new();
    public List<EmergencySuspension> Suspensions { get; } = new();
    public CompliancePolicy? Compliance { get; set; }
    public string? RingId { get; set; }
    public override string ToString() => Allowed ? "Allowed" : "Blocked: " + string.Join("; ", Reasons);
}

/// <summary>
/// The central deployment eligibility resolver. Every software-changing operation (agent dispatch, agent auto-updates,
/// Linux SSH changes, rollouts, manual actions) asks it first; any blocking restriction stops the operation.
/// Emergency suspension comes first and applies to everything, manual actions included (no override in this version).
/// </summary>
public static class DeploymentGate
{
    public static GateResult Check(GateRequest r, IReadOnlyList<PolicyNode> nodes, IReadOnlyList<CompliancePolicy> policies, IReadOnlyList<EmergencySuspension> suspensions)
    {
        var result = new GateResult();
        var ep = ComplianceEngine.Resolve(nodes, r.PlacementId, r.Linux);
        var cp = policies.FirstOrDefault(p => p.Id == ep.CompliancePolicyId);
        result.Compliance = cp;
        if (cp != null) result.RingId = ComplianceEngine.RingFor(cp, nodes, r.EndpointId, r.PlacementId).Ring?.Id;

        // 1. Emergency suspension (all kinds).
        foreach (var s in suspensions.Where(s => s.IsActive && Applies(s, r, nodes, ep, cp?.Id, result.RingId)))
        {
            result.Suspensions.Add(s);
            result.Reasons.Add($"Emergency suspension {s.Id} active ({s.Describe}): {s.Reason}");
        }

        // 2. Compliance enforcement mode (automatic changes only; administrators' explicit actions are allowed).
        if (cp is { Enabled: true } && r.Kind != DeploymentKind.Manual)
        {
            switch (r.Kind)
            {
                case DeploymentKind.AutomaticUpdate:
                    result.Reasons.Add(cp.Mode == EnforcementMode.Automatic
                        ? $"Updates are deployed by Compliance Policy \"{cp.Name}\" through its deployment rings"
                        : $"Compliance Policy \"{cp.Name}\" is in {ModeText(cp.Mode)}: no automatic updates");
                    break;
                default:
                    if (cp.Mode == EnforcementMode.AuditOnly) result.Reasons.Add($"Compliance Policy \"{cp.Name}\" is in Audit Only: no automatic changes");
                    else if (cp.Mode == EnforcementMode.Suspended) result.Reasons.Add($"Compliance Policy \"{cp.Name}\" enforcement is temporarily suspended");
                    else
                    {
                        var local = cp.Maintenance.Local(r.Now);
                        var window = r.Kind == DeploymentKind.AutomaticRestart ? cp.Maintenance.Restart : cp.Maintenance.Install;
                        if (!window.IsOpen(local))
                            result.Reasons.Add($"{(r.Kind == DeploymentKind.AutomaticRestart ? "Restart" : "Install")} window closed ({window.Describe()})");
                    }
                    break;
            }
        }
        return result;
    }

    public static string ModeText(EnforcementMode m) => m switch
    {
        EnforcementMode.Automatic => "Automatic Enforcement",
        EnforcementMode.Suspended => "Temporarily Suspended",
        _ => "Audit Only",
    };

    /// <summary>Does a suspension cover this endpoint (and app, when one is given)?</summary>
    public static bool Applies(EmergencySuspension s, GateRequest r, IReadOnlyList<PolicyNode> nodes, EndpointPolicy ep, string? complianceId, string? ringId) => s.Scope switch
    {
        SuspensionScope.Estate => true,
        SuspensionScope.Windows => !r.Linux,
        SuspensionScope.Linux => r.Linux,
        SuspensionScope.CompliancePolicy => s.TargetId != null && s.TargetId == complianceId,
        SuspensionScope.OperatingPolicy => s.TargetId != null && ComplianceEngine.OrderedChain(nodes, r.PlacementId).Any(p => p.Id == s.TargetId),
        SuspensionScope.Folder => s.TargetId != null && ComplianceEngine.Ancestors(nodes, r.PlacementId).Contains(s.TargetId),
        SuspensionScope.Ring => s.TargetId == complianceId && s.RingId != null && s.RingId == ringId,
        // App-scoped suspensions only block requests for that app (callers holding "all apps" skip suspended apps one by one).
        SuspensionScope.Application => r.AppKey != null && string.Equals(r.AppKey, s.AppKey, StringComparison.OrdinalIgnoreCase),
        SuspensionScope.ApplicationVersion => r.AppKey != null && string.Equals(r.AppKey, s.AppKey, StringComparison.OrdinalIgnoreCase) && (r.Version == null || string.Equals(r.Version, s.Version, StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    /// <summary>Application keys suspended for an endpoint (app-scoped suspensions), so agents can skip just those apps.</summary>
    public static HashSet<string> SuspendedApps(IReadOnlyList<EmergencySuspension> suspensions) =>
        suspensions.Where(s => s.IsActive && s.Scope is SuspensionScope.Application or SuspensionScope.ApplicationVersion && s.AppKey != null)
            .Select(s => s.AppKey!).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
