using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Core.Compliance;

/// <summary>Read-only data the engine evaluates. The same engine serves real assessments and simulations.</summary>
public sealed class ComplianceInput
{
    public IReadOnlyList<PolicyNode> Nodes { get; init; } = Array.Empty<PolicyNode>();
    public IReadOnlyList<ClientRecord> Clients { get; init; } = Array.Empty<ClientRecord>();
    public IReadOnlyList<LinuxHost> Hosts { get; init; } = Array.Empty<LinuxHost>();
    public IReadOnlyList<CompliancePolicy> Policies { get; init; } = Array.Empty<CompliancePolicy>();
    public IReadOnlyList<ComplianceException> Exceptions { get; init; } = Array.Empty<ComplianceException>();
    public IReadOnlyList<Rollout> Rollouts { get; init; } = Array.Empty<Rollout>();
    public IReadOnlyDictionary<string, Detection> Detections { get; init; } = new Dictionary<string, Detection>();
    public IReadOnlyCollection<string> BusyEndpoints { get; init; } = Array.Empty<string>();
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
}

/// <summary>Who controls an endpoint's compliance, worked out from the policy tree.</summary>
public sealed record EndpointPolicy(string? OperatingPolicyId, string? AssigningPolicyId, string? CompliancePolicyId);

/// <summary>
/// The compliance evaluation engine: effective requirements against actual inventory, deployment results, exceptions
/// and freshness. Pure: it never changes anything (the caller persists detections and results), so simulations use the
/// exact same logic as real assessments.
/// </summary>
public static class ComplianceEngine
{
    /// <summary>Windows applications treated as security-critical (commonly targeted; matched on winget/Chocolatey ids).</summary>
    public static readonly string[] SecurityCriticalWindows =
    {
        "google.chrome", "mozilla.firefox", "microsoft.edge", "7zip.7zip", "adobe.acrobat.reader", "oracle.javaruntimeenvironment",
        "eclipseadoptium", "zoom.zoom", "videolan.vlc", "notepad++.notepad++", "putty.putty", "winscp.winscp", "openssl",
        "python.python", "git.git", "microsoft.teams", "foxit", "wireshark", "googlechrome", "firefox", "7zip", "adobereader", "vlc", "notepadplusplus",
    };

    static readonly string[] OsPackagePrefixes = { "linux-image", "linux-headers", "linux-modules", "linux-generic", "kernel", "systemd", "glibc", "libc6", "openssl", "libssl", "openssh", "sudo", "grub" };

    public static bool IsOsPackage(string name) => OsPackagePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ policy resolution

    /// <summary>Policies an endpoint at <paramref name="nodeId"/> is governed by, nearest first (the same walk as software inheritance).</summary>
    public static List<PolicyNode> OrderedChain(IReadOnlyList<PolicyNode> nodes, string? nodeId)
    {
        var list = new List<PolicyNode>();
        var n = nodes.FirstOrDefault(x => x.Id == nodeId);
        var guard = 0;
        while (n != null && guard++ < 64)
        {
            if (n.IsPolicy && list.All(p => p.Id != n.Id)) list.Add(n);
            var above = n.IsPolicy ? (n.InheritParent ? PolicyTree.NearestPolicyAbove(nodes, n) : null)
                : n.ParentId == null ? n.InheritFromPolicyId : n.InheritParent ? n.ParentId : null;
            n = nodes.FirstOrDefault(x => x.Id == above);
        }
        return list;
    }

    /// <summary>
    /// The governing Operating Policy (nearest policy of the endpoint's platform) and the Compliance Policy that controls
    /// the endpoint: the nearest policy in its chain with an assignment. Deterministic: one Compliance Policy per endpoint.
    /// </summary>
    public static EndpointPolicy Resolve(IReadOnlyList<PolicyNode> nodes, string? placementId, bool linux)
    {
        var chain = OrderedChain(nodes, placementId).Where(p => p.Platform == (linux ? PolicyPlatform.Linux : PolicyPlatform.Windows)).ToList();
        var governing = chain.FirstOrDefault();
        var assigning = chain.FirstOrDefault(p => !string.IsNullOrEmpty(p.CompliancePolicyId));
        return new EndpointPolicy(governing?.Id, assigning?.Id, assigning?.CompliancePolicyId);
    }

    /// <summary>Folders above (and including) a node, nearest first.</summary>
    public static List<string> FolderAncestors(IReadOnlyList<PolicyNode> nodes, string? nodeId)
    {
        var list = new List<string>();
        var n = nodes.FirstOrDefault(x => x.Id == nodeId);
        var guard = 0;
        while (n != null && guard++ < 64)
        {
            if (n.IsFolder) list.Add(n.Id);
            n = nodes.FirstOrDefault(x => x.Id == n.ParentId);
        }
        return list;
    }

    /// <summary>Every node above (and including) a node.</summary>
    public static HashSet<string> Ancestors(IReadOnlyList<PolicyNode> nodes, string? nodeId)
    {
        var set = new HashSet<string>();
        var n = nodes.FirstOrDefault(x => x.Id == nodeId);
        var guard = 0;
        while (n != null && guard++ < 64 && set.Add(n.Id)) n = nodes.FirstOrDefault(x => x.Id == n.ParentId);
        return set;
    }

    /// <summary>Ring precedence: endpoint assignment, then folder (nearest), then Operating Policy (nearest in the chain), then the default ring.</summary>
    public static (DeploymentRing? Ring, string Source) RingFor(CompliancePolicy policy, IReadOnlyList<PolicyNode> nodes, string endpointId, string? placementId)
    {
        DeploymentRing? Find(string id) => policy.Rings.FirstOrDefault(r => r.Id == id);
        var byEndpoint = policy.RingAssignments.FirstOrDefault(a => a.Kind == RingTargetKind.Endpoint && a.TargetId == endpointId);
        if (byEndpoint != null && Find(byEndpoint.RingId) is { } r1) return (r1, "assigned to this computer");
        foreach (var folder in FolderAncestors(nodes, placementId))
        {
            var a = policy.RingAssignments.FirstOrDefault(x => x.Kind == RingTargetKind.Folder && x.TargetId == folder);
            if (a != null && Find(a.RingId) is { } r2) return (r2, $"from folder \"{nodes.FirstOrDefault(n => n.Id == folder)?.Name}\"");
        }
        foreach (var p in OrderedChain(nodes, placementId))
        {
            var a = policy.RingAssignments.FirstOrDefault(x => x.Kind == RingTargetKind.OperatingPolicy && x.TargetId == p.Id);
            if (a != null && Find(a.RingId) is { } r3) return (r3, $"from Operating Policy \"{p.Name}\"");
        }
        if (policy.DefaultRingId != null && Find(policy.DefaultRingId) is { } d) return (d, "default ring");
        return (policy.Rings.LastOrDefault(), policy.Rings.Count == 0 ? "no rings" : "no ring set (last ring used)");
    }

    // ------------------------------------------------------------------ endpoints in scope

    public sealed record EndpointRef(string Id, string Name, bool Linux, string? PlacementId, ClientRecord? Client, LinuxHost? Host, EndpointPolicy Policy);

    public static List<EndpointRef> Endpoints(ComplianceInput input)
    {
        var list = new List<EndpointRef>();
        foreach (var c in input.Clients.Where(c => c.Status == ClientStatus.Approved))
            list.Add(new EndpointRef(c.Id, c.Name, false, c.PolicyNodeId, c, null, Resolve(input.Nodes, c.PolicyNodeId, false)));
        foreach (var h in input.Hosts)
            list.Add(new EndpointRef(h.Id, h.Name, true, h.PolicyNodeId, null, h, Resolve(input.Nodes, h.PolicyNodeId, true)));
        return list;
    }

    public static List<EndpointRef> InScope(ComplianceInput input, CompliancePolicy policy) =>
        Endpoints(input).Where(e => e.Policy.CompliancePolicyId == policy.Id && policy.Supports(e.Linux)).ToList();

    // ------------------------------------------------------------------ assessment

    public static string DetectionKey(string endpointId, string what) => $"{endpointId}|{what}";

    public static PolicyAssessment Assess(CompliancePolicy policy, ComplianceInput input, List<Detection>? observed = null, bool simulated = false)
    {
        var result = new PolicyAssessment { PolicyId = policy.Id, Revision = policy.Revision, At = input.Now, Simulated = simulated };
        foreach (var e in InScope(input, policy))
            result.Endpoints.Add(AssessEndpoint(policy, input, e, observed));
        result.Status = Aggregate(result);
        return result;
    }

    public static ComplianceStatus Aggregate(PolicyAssessment a)
    {
        if (a.Total == 0) return ComplianceStatus.NotEvaluated;
        if (a.NonCompliant > 0) return ComplianceStatus.NonCompliant;
        if (a.Unknown > 0 || a.NotEvaluated > 0) return ComplianceStatus.Unknown;
        if (a.Pending > 0) return ComplianceStatus.Pending;
        return ComplianceStatus.Compliant;
    }

    static DateTimeOffset FirstSeen(ComplianceInput input, List<Detection>? observed, string key, string? version)
    {
        var first = input.Detections.TryGetValue(key, out var d) ? d.FirstDetected : input.Now;
        observed?.Add(new Detection { Key = key, Version = version, FirstDetected = first, LastSeen = input.Now });
        return first;
    }

    static ComplianceException? ExceptionFor(ComplianceInput input, CompliancePolicy policy, EndpointRef e, string? appKey, string? version)
    {
        var ancestors = Ancestors(input.Nodes, e.PlacementId);
        foreach (var x in input.Exceptions.Where(x => x.IsActive(input.Now) && (x.PolicyId == null || x.PolicyId == policy.Id)))
        {
            var forEndpoint = x.EndpointId == null || x.EndpointId == e.Id;
            switch (x.Scope)
            {
                case ExceptionScope.Endpoint when x.EndpointId == e.Id && appKey == null: return x;
                case ExceptionScope.Folder when x.FolderId != null && ancestors.Contains(x.FolderId) && appKey == null: return x;
                case ExceptionScope.Application when appKey != null && forEndpoint && string.Equals(x.AppKey, appKey, StringComparison.OrdinalIgnoreCase): return x;
                case ExceptionScope.ApplicationVersion when appKey != null && forEndpoint && string.Equals(x.AppKey, appKey, StringComparison.OrdinalIgnoreCase) && version != null && string.Equals(x.Version, version, StringComparison.OrdinalIgnoreCase): return x;
            }
        }
        return null;
    }

    sealed record Candidate(string Key, string Name, string? Installed, string? Available, bool Security, bool InstallWanted, AppRule? Rule, string? Conflict, List<string> Excluded, string? LinuxName);

    public static EndpointAssessment AssessEndpoint(CompliancePolicy policy, ComplianceInput input, EndpointRef e, List<Detection>? observed)
    {
        var now = input.Now;
        var av = policy.Availability;
        var (ring, ringSource) = RingFor(policy, input.Nodes, e.Id, e.PlacementId);
        var a = new EndpointAssessment
        {
            EndpointId = e.Id, Name = e.Name, Linux = e.Linux, PlacementId = e.PlacementId, CompliancePolicyId = policy.Id, AssessedAt = now,
            OperatingPolicyId = e.Policy.OperatingPolicyId, OperatingPolicyName = input.Nodes.FirstOrDefault(n => n.Id == e.Policy.OperatingPolicyId)?.Name,
            RingId = ring?.Id, RingName = ring?.Name, RingSource = ringSource, Updating = input.BusyEndpoints.Contains(e.Id),
        };
        PackageFamily? family = null;
        DateTimeOffset? lastContact, lastInventory;
        bool providerOk;
        if (e.Client is { } c)
        {
            a.Os = c.OsVersion;
            lastContact = c.LastSeen;
            lastInventory = c.InventoryAt;
            a.Online = c.LastSeen is { } seen && now - seen < TimeSpan.FromMinutes(10);
            a.Updating |= c.Busy && a.Online;
            providerOk = c.WingetAvailable || c.ChocolateyAvailable || c.Inventory.Count > 0;
        }
        else
        {
            var h = e.Host!;
            a.Os = h.Os.PrettyName;
            family = h.Os.Family;
            lastContact = h.LastContact;
            lastInventory = h.LastCheck;
            a.Online = h.LastError == null && h.LastContact is { } lc && now - lc < TimeSpan.FromHours(Math.Max(1, h.LastCheck == null ? 1 : 24));
            a.PendingRestart = h.RebootRequired;
            providerOk = h.Os.Family != PackageFamily.Unknown;
        }
        a.LastCheckIn = lastContact;
        a.LastInventory = lastInventory;

        // Requirements (evaluated even when the endpoint is stale, so the detail is visible).
        foreach (var cand in Candidates(policy, input, e))
            a.Apps.Add(AssessApp(policy, input, e, cand, family, observed));
        if (a.PendingRestart && policy.Maintenance.ReportPendingRestart)
            FirstSeen(input, observed, DetectionKey(e.Id, "__restart__"), null);

        // Endpoint status.
        var endpointException = ExceptionFor(input, policy, e, null, null);
        if (lastInventory == null)
        {
            a.Status = ComplianceStatus.NotEvaluated;
            a.Reason = e.Linux ? "Not checked yet: waiting for the first check over SSH." : "Waiting for the agent's first inventory.";
        }
        else if (!providerOk)
        {
            a.Status = ComplianceStatus.Unknown;
            a.Reason = "No supported package provider was reported, so installed software can't be assessed.";
        }
        else if (lastContact == null || now - lastContact.Value > TimeSpan.FromHours(av.MaxCheckInHours))
        {
            a.Status = av.Offline == UnavailableHandling.NonCompliant ? ComplianceStatus.NonCompliant : ComplianceStatus.Unknown;
            a.Reason = $"Offline: last {(e.Linux ? "contact" : "check-in")} {Ago(now, lastContact)} (limit {av.MaxCheckInHours} h).";
        }
        else if (now - lastInventory.Value > TimeSpan.FromHours(av.MaxInventoryHours))
        {
            a.Status = av.Stale == UnavailableHandling.NonCompliant ? ComplianceStatus.NonCompliant : ComplianceStatus.Unknown;
            a.Reason = $"Stale: last inventory {Ago(now, lastInventory)} (limit {av.MaxInventoryHours} h).";
        }
        else if (endpointException != null)
        {
            a.Status = ComplianceStatus.Exempt;
            a.Reason = $"Approved exception: {endpointException.Reason}{(endpointException.Ticket != null ? $" ({endpointException.Ticket})" : "")}.";
        }
        else if (a.Apps.Any(x => x.Status == ComplianceStatus.NonCompliant))
        {
            var bad = a.Apps.Where(x => x.Status == ComplianceStatus.NonCompliant).ToList();
            a.Status = ComplianceStatus.NonCompliant;
            a.Reason = $"{bad.Count} requirement(s) overdue or violated: {string.Join(", ", bad.Take(5).Select(x => x.Name))}{(bad.Count > 5 ? "…" : "")}.";
        }
        else if (a.Apps.Any(x => x.Status == ComplianceStatus.Pending || x.Failed))
        {
            var open = a.Apps.Where(x => x.Status == ComplianceStatus.Pending || x.Failed).ToList();
            a.Status = ComplianceStatus.Pending;
            var next = open.Where(x => x.DueAt != null).OrderBy(x => x.DueAt).FirstOrDefault();
            a.Reason = $"{open.Count} requirement(s) outstanding within their deadline{(next != null ? $"; next due {next.DueAt:dd MMM HH:mm} ({next.Name})" : "")}." +
                       (open.Any(x => x.Failed) ? $" {open.Count(x => x.Failed)} failed installation(s)." : "");
        }
        else if (a.PendingRestart && av.PendingRestart == PendingRestartHandling.Pending)
        {
            a.Status = ComplianceStatus.Pending;
            a.Reason = "A restart is pending to finish installing updates.";
        }
        else
        {
            a.Status = ComplianceStatus.Compliant;
            a.Reason = a.Apps.Count == 0 ? "No requirements apply to this computer's software." : "All requirements are met.";
        }
        return a;
    }

    static string Ago(DateTimeOffset now, DateTimeOffset? t) => t == null ? "never" : (now - t.Value) switch
    {
        var d when d.TotalHours < 1 => $"{d.TotalMinutes:0} min ago",
        var d when d.TotalDays < 2 => $"{d.TotalHours:0} h ago",
        var d => $"{d.TotalDays:0} days ago",
    };

    static List<Candidate> Candidates(CompliancePolicy policy, ComplianceInput input, EndpointRef e)
    {
        var scope = policy.Scope;
        var rules = scope.Rules.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);
        var list = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        if (e.Client is { } c)
        {
            var assigned = PolicyTree.EffectiveItems(input.Nodes, c.PolicyNodeId).Select(x => x.Item).Concat(c.Items)
                .GroupBy(i => i.Key).Select(g => g.First()).ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);
            var inventory = c.Inventory.GroupBy(p => PackageInfo.MakeKey(p.Source, p.Id)).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            void Add(string key, bool install)
            {
                if (list.ContainsKey(key)) return;
                inventory.TryGetValue(key, out var inv);
                assigned.TryGetValue(key, out var item);
                rules.TryGetValue(key, out var rule);
                if (rule?.Behaviour == AppBehaviour.Excluded) return;
                var conflict = item == null ? null : item.HoldUpdates ? "on hold in the Operating Policy" : !string.IsNullOrWhiteSpace(item.Version) ? $"pinned to {item.Version} in the Operating Policy" : null;
                var excluded = (item?.ExcludedVersions ?? new()).Concat(rule?.ExcludedVersions ?? new()).ToList();
                list[key] = new Candidate(key, inv?.Name is { Length: > 0 } n ? n : item?.DisplayName ?? rule?.DisplayName ?? key, inv?.Version, inv?.Available, false, install, rule, conflict, excluded, null);
            }
            if (scope.AssignedApps) foreach (var k in assigned.Keys) Add(k, install: true);
            if (scope.AllInstalled) foreach (var k in inventory.Keys) Add(k, install: false);
            if (scope.SecurityCritical)
                foreach (var (k, p) in inventory)
                    if (SecurityCriticalWindows.Any(s => p.Id.Contains(s, StringComparison.OrdinalIgnoreCase))) Add(k, install: false);
            foreach (var r in scope.Rules.Where(r => r.Source != PackageSource.Linux)) Add(r.Key, install: r.Behaviour is AppBehaviour.InstallIfMissing or AppBehaviour.FixedVersion or AppBehaviour.MinimumVersion);
        }
        else
        {
            var h = e.Host!;
            var family = h.Os.Family;
            var assigned = PolicyTree.EffectiveItems(input.Nodes, h.PolicyNodeId, linux: true)
                .Select(x => LinuxOps.NameFor(family, x.Item.Id, x.Item.RpmName)).Distinct().ToHashSet();
            void Add(string name, bool install)
            {
                var key = PackageInfo.MakeKey(PackageSource.Linux, name);
                if (list.ContainsKey(key)) return;
                rules.TryGetValue(key, out var rule);
                if (rule?.Behaviour == AppBehaviour.Excluded) return;
                var update = h.Updates.FirstOrDefault(u => u.Name == name);
                var state = h.Packages.FirstOrDefault(p => p.Name == name);
                var installed = update?.Installed ?? state?.Version;
                // Packages only known from the update list are installed (that's why they have an update).
                list[key] = new Candidate(key, name, installed, update?.Available, update?.Security == true, install, rule, null, rule?.ExcludedVersions ?? new(), name);
            }
            if (scope.AssignedApps) foreach (var n in assigned) Add(n, install: true);
            if (scope.AllInstalled) foreach (var u in h.Updates) Add(u.Name, install: false);
            if (scope.SecurityCritical) foreach (var u in h.Updates.Where(u => u.Security)) Add(u.Name, install: false);
            if (scope.OperatingSystem) foreach (var u in h.Updates.Where(u => IsOsPackage(u.Name))) Add(u.Name, install: false);
            foreach (var r in scope.Rules.Where(r => r.Source == PackageSource.Linux)) Add(r.Id, install: r.Behaviour == AppBehaviour.InstallIfMissing);
        }
        return list.Values.ToList();
    }

    static AppAssessment AssessApp(CompliancePolicy policy, ComplianceInput input, EndpointRef e, Candidate cand, PackageFamily? family, List<Detection>? observed)
    {
        var now = input.Now;
        var rule = cand.Rule;
        var behaviour = rule?.Behaviour ?? AppBehaviour.KeepUpdated;
        var app = new AppAssessment { Key = cand.Key, Name = cand.Name, Installed = cand.Installed, AuditOnlyRule = behaviour == AppBehaviour.AuditOnly };
        var deadlines = policy.Deadlines;

        // Failures: latest rollout outcome or (Windows) the latest result for this app since it was first needed.
        var rollout = input.Rollouts.Where(r => r.PolicyId == policy.Id && string.Equals(r.AppKey, cand.Key, StringComparison.OrdinalIgnoreCase) && !r.IsClosed)
            .OrderByDescending(r => r.DiscoveredAt).FirstOrDefault();
        var outcome = rollout?.Outcomes.FirstOrDefault(o => o.EndpointId == e.Id);
        if (rollout != null) { app.RolloutId = rollout.Id; app.Rollout = rollout.State; }
        if (outcome?.State == OutcomeState.Failed) { app.Failed = true; app.FailureReason = outcome.Message; }

        string Verdict(ComplianceStatus s) => s switch
        {
            ComplianceStatus.NonCompliant => "non-compliant",
            ComplianceStatus.Pending => "pending",
            _ => "compliant",
        };

        void Due(string what, string detectionKey, string? version, UpdateCategory category)
        {
            app.Category = category;
            var rule2 = deadlines.For(category);
            if (category == UpdateCategory.CriticalSecurity || !rule2.Enabled)
            {
                // Category not enforced: reported, never overdue.
                app.Status = ComplianceStatus.Pending;
                app.Explanation = $"{cand.Name}: {what} available; no deadline applies to {category} updates in this policy.";
                FirstSeen(input, observed, detectionKey, version);
                return;
            }
            var first = FirstSeen(input, observed, detectionKey, version);
            app.DetectedAt = first;
            DateTimeOffset? start = first;
            var basis = deadlines.Basis == DeadlineBasis.PublicationDate ? deadlines.Fallback : deadlines.Basis;
            if (basis == DeadlineBasis.Approval)
            {
                if (rollout is { ApprovalRequired: true })
                    start = rollout.ApprovedAt;
                // Approval isn't required for this app: the deadline runs from first detection.
            }
            if (start == null)
            {
                app.Status = ComplianceStatus.Pending;
                app.Explanation = $"{cand.Name}: {what} is waiting for administrator approval; its deadline starts when it's approved.";
                return;
            }
            app.DueAt = start.Value.AddHours(rule2.Hours);
            if (app.DueAt <= now)
            {
                app.Status = ComplianceStatus.NonCompliant;
                app.Explanation = $"{cand.Name} is non-compliant because {what} was required by {app.DueAt:HH:mm} on {app.DueAt:d MMMM} and has not been successfully installed" +
                                  (app.Failed ? $" (last attempt failed: {app.FailureReason})." : ".");
            }
            else
            {
                app.Status = ComplianceStatus.Pending;
                app.Explanation = $"{cand.Name}: {what} is due by {app.DueAt:HH:mm} on {app.DueAt:d MMMM} ({DeadlineRule.Describe(rule2.Hours)} from {(basis == DeadlineBasis.Approval && rollout?.ApprovedAt != null ? "approval" : "first detection")}).";
            }
            if (cand.Conflict != null) app.Explanation += $" Note: {cand.Conflict}, which conflicts with this requirement.";
        }

        // Prohibited software.
        if (behaviour == AppBehaviour.Prohibited)
        {
            app.Requirement = "Must not be installed";
            app.Remove = cand.Installed != null;
            app.Status = cand.Installed == null ? ComplianceStatus.Compliant : ComplianceStatus.NonCompliant;
            app.Explanation = cand.Installed == null ? $"{cand.Name} is not installed (prohibited)." : $"{cand.Name} {cand.Installed} is installed but is prohibited by this policy.";
            ApplyException();
            return app;
        }

        if (cand.Installed == null)
        {
            if (!cand.InstallWanted || behaviour == AppBehaviour.UpdateIfInstalled)
            {
                app.Requirement = "Only checked when installed";
                app.Status = ComplianceStatus.Compliant;
                app.Explanation = $"{cand.Name} isn't installed; it's only required to be up to date when installed.";
                return app;
            }
            app.Requirement = "Must be installed";
            app.Target = rule?.Behaviour == AppBehaviour.FixedVersion ? rule.Version : null;
            Due("installing it", DetectionKey(e.Id, cand.Key + "|install"), null, UpdateCategory.Standard);
            ApplyException();
            return app;
        }

        switch (behaviour)
        {
            case AppBehaviour.FixedVersion when !string.IsNullOrWhiteSpace(rule!.Version):
                app.Requirement = $"Fixed at {rule.Version}";
                app.Target = rule.Version;
                if (VersionComparer.Compare(cand.Installed, rule.Version, family) == 0)
                {
                    app.Status = ComplianceStatus.Compliant;
                    app.Explanation = $"{cand.Name} is at the approved version {rule.Version}.";
                }
                else Due($"the approved version {rule.Version}", DetectionKey(e.Id, cand.Key), rule.Version, UpdateCategory.Standard);
                ApplyException();
                return app;
            case AppBehaviour.MinimumVersion when !string.IsNullOrWhiteSpace(rule!.Version):
                app.Requirement = $"At least {rule.Version}";
                app.Target = rule.Version;
                if (VersionComparer.Compare(cand.Installed, rule.Version, family) >= 0)
                {
                    app.Status = ComplianceStatus.Compliant;
                    app.Explanation = $"{cand.Name} {cand.Installed} meets the minimum version {rule.Version}.";
                }
                else Due($"version {rule.Version} or later", DetectionKey(e.Id, cand.Key), cand.Available ?? rule.Version, UpdateCategory.Standard);
                ApplyException();
                return app;
        }

        // Keep updated.
        app.Requirement = behaviour == AppBehaviour.AuditOnly ? "Kept updated (audit only)" : behaviour == AppBehaviour.RequireApproval ? "Kept updated (approval required)" : "Kept updated";
        var newer = cand.Available != null && VersionComparer.Compare(cand.Available, cand.Installed, family) > 0;
        if (!newer || cand.Excluded.Any(v => string.Equals(v, cand.Available, StringComparison.OrdinalIgnoreCase)))
        {
            app.Status = ComplianceStatus.Compliant;
            app.Explanation = newer ? $"{cand.Name}: version {cand.Available} is excluded by policy; {cand.Installed} is accepted." : $"{cand.Name} {cand.Installed} is up to date.";
            return app;
        }
        app.Target = cand.Available;
        var category = e.Linux && IsOsPackage(cand.LinuxName ?? "") ? UpdateCategory.OperatingSystem
            : cand.Security ? UpdateCategory.Security
            : VersionComparer.Major(cand.Available) is int ma && VersionComparer.Major(cand.Installed) is int mi && ma > mi ? UpdateCategory.Major
            : UpdateCategory.Standard;
        Due($"the update to {cand.Available}", DetectionKey(e.Id, cand.Key), cand.Available, category);
        ApplyException();
        return app;

        void ApplyException()
        {
            if (app.Status is ComplianceStatus.Compliant) return;
            var x = ExceptionFor(input, policy, e, cand.Key, app.Target ?? cand.Available ?? cand.Installed);
            if (x == null) return;
            app.Status = ComplianceStatus.Exempt;
            app.ExceptionId = x.Id;
            app.Explanation = $"{cand.Name}: exempt ({x.Reason}{(x.Ticket != null ? $", {x.Ticket}" : "")}{(x.Indefinite ? ", no expiry" : x.ExpiresAt != null ? $", until {x.ExpiresAt:dd MMM yyyy}" : "")}). Without the exception it would be {Verdict(ComplianceStatus.Pending)}.";
        }
    }

    // ------------------------------------------------------------------ simulation

    public sealed class RingForecast
    {
        public string RingId { get; set; } = "";
        public string Name { get; set; } = "";
        public int Endpoints { get; set; }
        public int Windows { get; set; }
        public int Linux { get; set; }
        public DateTimeOffset? EarliestEligible { get; set; }
        public DateTimeOffset? WindowOpens { get; set; }
        public bool NeedsApproval { get; set; }
        public bool ManualPromotion { get; set; }
        public List<string> Warnings { get; set; } = new();
    }

    public sealed class SimulationResult
    {
        public DateTimeOffset At { get; set; }
        public string PolicyName { get; set; } = "";
        public CompliancePolicy Policy { get; set; } = new();
        public PolicyAssessment Proposed { get; set; } = new();
        public PolicyAssessment? Current { get; set; }
        public List<string> OperatingPolicies { get; set; } = new();
        public int Installs { get; set; }
        public int Updates { get; set; }
        public int Removals { get; set; }
        public int Restarts { get; set; }
        public List<RingForecast> Rings { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public List<string> Unsupported { get; set; } = new();
        public List<string> LockedSettings { get; set; } = new();
        public List<string> Replaced { get; set; } = new();
        public DateTimeOffset? OldestInventory { get; set; }
        public DateTimeOffset? NewestInventory { get; set; }
        public string Fingerprint { get; set; } = "";
    }

    /// <summary>The settings an assigned, enabled Compliance Policy takes over from an Operating Policy.</summary>
    public static readonly string[] LockedSettings =
    {
        "Automatic or manual updates (update mode)", "Update schedule and maintenance window", "Restart behaviour and timing",
        "App-closing prompts", "Per-app auto-approval and update holds", "Linux: check frequency and update scope (all / security)",
    };

    /// <summary>
    /// Predicts results for a (possibly unsaved) Compliance Policy and assignments with the real engine on a copy of the
    /// data. Nothing is saved and no jobs are created.
    /// </summary>
    public static SimulationResult Simulate(CompliancePolicy proposed, IReadOnlyCollection<string>? assignTo, ComplianceInput real, CompliancePolicy? existing)
    {
        // Proposed assignments on a copy of the tree.
        var nodes = real.Nodes.Select(n => n.Clone()).ToList();
        var replaced = new List<string>();
        if (assignTo != null)
        {
            foreach (var n in nodes.Where(n => n.CompliancePolicyId == proposed.Id && !assignTo.Contains(n.Id))) n.CompliancePolicyId = null;
            foreach (var id in assignTo)
                if (nodes.FirstOrDefault(n => n.Id == id) is { IsPolicy: true } n)
                {
                    if (!string.IsNullOrEmpty(n.CompliancePolicyId) && n.CompliancePolicyId != proposed.Id)
                        replaced.Add($"{n.Name}: replaces \"{real.Policies.FirstOrDefault(p => p.Id == n.CompliancePolicyId)?.Name ?? n.CompliancePolicyId}\"");
                    n.CompliancePolicyId = proposed.Id;
                }
        }
        var policies = real.Policies.Where(p => p.Id != proposed.Id).Append(proposed).ToList();
        var input = new ComplianceInput
        {
            Nodes = nodes, Clients = real.Clients, Hosts = real.Hosts, Policies = policies, Exceptions = real.Exceptions, Rollouts = real.Rollouts,
            Detections = real.Detections, BusyEndpoints = real.BusyEndpoints, Now = real.Now,
        };
        var result = new SimulationResult
        {
            At = real.Now, PolicyName = proposed.Name, Policy = proposed, Replaced = replaced, LockedSettings = LockedSettings.ToList(),
            Proposed = Assess(proposed, input, null, simulated: true),
            OperatingPolicies = nodes.Where(n => n.CompliancePolicyId == proposed.Id).Select(n => n.Name).ToList(),
        };
        if (existing != null) result.Current = Assess(existing, real, null, simulated: true);

        var automatic = proposed.Enabled && proposed.Mode == EnforcementMode.Automatic;
        foreach (var ep in result.Proposed.Endpoints)
            foreach (var app in ep.Apps.Where(x => x.Status is ComplianceStatus.Pending or ComplianceStatus.NonCompliant && !x.AuditOnlyRule))
            {
                if (app.Remove) result.Removals++;
                else if (app.Installed == null) result.Installs++;
                else result.Updates++;
            }
        result.Restarts = result.Proposed.Endpoints.Count(e => e.PendingRestart) +
                          (proposed.Maintenance.Reboot == RebootBehaviour.Always ? result.Proposed.Endpoints.Count(e => e.Apps.Any(x => x.Status is ComplianceStatus.Pending or ComplianceStatus.NonCompliant)) : 0);
        var inv = result.Proposed.Endpoints.Where(e => e.LastInventory != null).Select(e => e.LastInventory!.Value).ToList();
        if (inv.Count > 0) { result.OldestInventory = inv.Min(); result.NewestInventory = inv.Max(); }

        // Schedule forecast per ring.
        var minDeadline = new[] { proposed.Deadlines.Security, proposed.Deadlines.Standard, proposed.Deadlines.Major, proposed.Deadlines.OperatingSystem }
            .Where(d => d.Enabled).Select(d => d.Hours).DefaultIfEmpty(int.MaxValue).Min();
        var maint = proposed.Maintenance;
        DateTimeOffset? previous = real.Now;
        foreach (var ring in proposed.Rings)
        {
            var members = result.Proposed.Endpoints.Where(e => e.RingId == ring.Id).ToList();
            var f = new RingForecast
            {
                RingId = ring.Id, Name = ring.Name, Endpoints = members.Count, Windows = members.Count(m => !m.Linux), Linux = members.Count(m => m.Linux),
                NeedsApproval = ring.RequireApproval, ManualPromotion = ring.ManualPromotion,
            };
            var eligible = real.Now.AddHours(ring.DelayHours);
            if (previous is { } p && p > eligible) eligible = p;
            f.EarliestEligible = eligible;
            var local = maint.Local(eligible);
            var opens = maint.Install.NextOpen(local);
            f.WindowOpens = opens == null ? null : eligible + (opens.Value - local);
            if (opens == null) f.Warnings.Add("The install window never opens (no days selected).");
            else if ((f.WindowOpens!.Value - real.Now).TotalHours > minDeadline)
                f.Warnings.Add($"Can't install before the shortest deadline ({DeadlineRule.Describe(minDeadline)}): the ring becomes eligible {f.WindowOpens:ddd dd MMM HH:mm}.");
            if (ring.DelayHours > minDeadline) f.Warnings.Add($"Ring delay ({DeadlineRule.Describe(ring.DelayHours)}) is longer than the shortest deadline ({DeadlineRule.Describe(minDeadline)}): its computers will become non-compliant before they are eligible.");
            if (members.Count == 0) f.Warnings.Add("Empty ring: no computers are in it (it is skipped).");
            else if (ring.MinSuccess > members.Count) f.Warnings.Add($"Needs {ring.MinSuccess} successful installs but has only {members.Count} computer(s): the next ring can only start by manual promotion.");
            if (ring.ManualPromotion) f.Warnings.Add("The next ring waits for manual promotion.");
            result.Rings.Add(f);
            previous = (f.WindowOpens ?? eligible).AddHours(ring.ObservationHours);
        }
        var noRing = result.Proposed.Endpoints.Count(e => e.RingId == null);
        if (proposed.Rings.Count == 0) result.Warnings.Add("No deployment rings: nothing can be deployed automatically.");
        else if (noRing > 0) result.Warnings.Add($"{noRing} computer(s) have no deployment ring.");
        if (result.Proposed.Total == 0) result.Warnings.Add("No computers are in scope: assign the policy to Operating Policies with computers (an empty policy is never shown as compliant).");
        if (result.Proposed.Unknown + result.Proposed.NotEvaluated > 0) result.Warnings.Add($"{result.Proposed.Unknown + result.Proposed.NotEvaluated} computer(s) have missing or stale data and are shown as Unknown / Not evaluated, not compliant.");
        if (proposed.Mode == EnforcementMode.AuditOnly) result.Warnings.Add("Audit Only: these actions would NOT be carried out; they show what Automatic Enforcement would do.");
        else if (!automatic) result.Warnings.Add("Automatic remediation is off (policy disabled or enforcement suspended).");

        // Provider limitations.
        if (proposed.Deadlines.Critical.Enabled) result.Unsupported.Add("Critical security deadline: no supported provider reports update severity, so it is never applied.");
        if (proposed.IncludeWindows && proposed.Deadlines.Security.Enabled) result.Unsupported.Add("Windows: winget and Chocolatey don't classify security updates; Windows updates use the standard or major deadline.");
        if (proposed.Deadlines.Basis == DeadlineBasis.PublicationDate) result.Unsupported.Add($"Publication dates aren't provided by any supported provider; the fallback ({proposed.Deadlines.Fallback}) is used.");
        if (proposed.IncludeWindows && !proposed.Maintenance.Download.AnyTime) result.Unsupported.Add("Windows: the agent downloads as part of installing, so the download window applies to Linux only.");
        if (proposed.IncludeWindows && proposed.Availability.PendingRestart == PendingRestartHandling.Pending) result.Unsupported.Add("Windows: agents don't report pending restarts yet, so only Linux pending restarts are assessed.");
        if (proposed.Scope.OperatingSystem && proposed.IncludeWindows) result.Unsupported.Add("Operating-system updates: Windows Update isn't managed by Software Centre; only Linux OS packages are assessed.");
        result.Fingerprint = Fingerprint(real);
        return result;
    }

    /// <summary>Changes when inventory or configuration changes (to flag outdated simulations).</summary>
    public static string Fingerprint(ComplianceInput input) =>
        string.Join("|", input.Clients.Sum(c => (c.InventoryAt?.Ticks ?? 0) % 100000), input.Hosts.Sum(h => (h.LastCheck?.Ticks ?? 0) % 100000),
            input.Nodes.Count, input.Policies.Sum(p => p.Revision), input.Exceptions.Count);
}
