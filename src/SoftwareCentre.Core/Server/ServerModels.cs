using System.Text.Json.Serialization;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

public sealed class ClientRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Short, human-friendly identifier (SC-XXXX-XXXX). Survives Windows reinstalls and hardware replacement.</summary>
    public string Code { get; set; } = "";
    public bool OfflineNotified { get; set; }
    /// <summary>Policy identifier this computer had on its previous server; it waits here until that policy is imported.</summary>
    public string? AwaitingPolicyCode { get; set; }
    public string Hostname { get; set; } = "";
    /// <summary>Name shown in the console instead of the host name (set by an administrator).</summary>
    public string? DisplayName { get; set; }
    /// <summary>The display name, or the host name when none is set.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Name => string.IsNullOrWhiteSpace(DisplayName) ? Hostname : DisplayName!;
    public string? Domain { get; set; }
    public List<string> Macs { get; set; } = new();
    public List<string> IpAddresses { get; set; } = new();
    public string? OsVersion { get; set; }
    public string? LoggedOnUser { get; set; }
    public string? AgentVersion { get; set; }
    public double DiskTotalGb { get; set; }
    public double DiskFreeGb { get; set; }
    public ClientStatus Status { get; set; } = ClientStatus.Pending;
    public string? TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? RegisteredAt { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string? Notes { get; set; }
    public bool WingetAvailable { get; set; }
    public bool ChocolateyAvailable { get; set; }
    public bool Busy { get; set; }
    /// <summary>What the agent says it is doing (while busy).</summary>
    public string? Activity { get; set; }
    /// <summary>Queued jobs held back at the last check-in, with why (emergency suspension, compliance mode, window…).</summary>
    public List<string> HeldActions { get; set; } = new();
    /// <summary>Assigned software not sent for installation at the last check-in because automatic changes are blocked.</summary>
    public List<string> WithheldInstalls { get; set; } = new();
    /// <summary>Features the agent reported at its last check-in (e.g. "actions-2" = understands Recheck/Remediate).</summary>
    public List<string> Capabilities { get; set; } = new();
    /// <summary>Run mode chosen on the server (null = not set: the agent's own choice or System), when, and whether locked.</summary>
    public Protocol.AgentRunMode? RunMode { get; set; }
    public DateTimeOffset? RunModeSetAt { get; set; }
    public bool RunModeLocked { get; set; }
    /// <summary>Run mode the agent reported, and where it was set ("server", "workstation", "default").</summary>
    public Protocol.AgentRunMode? ReportedRunMode { get; set; }
    public string? RunModeSource { get; set; }
    /// <summary>Problems the agent reported (health check), and the latest diagnosed failures (one per cause).</summary>
    public List<Protocol.AgentProblem> Health { get; set; } = new();
    public List<Protocol.AgentProblem> Problems { get; set; } = new();
    public bool Supports(string capability) => Capabilities.Contains(capability);

    /// <summary>Policy or folder this computer sits in (null = Unassigned).</summary>
    public string? PolicyNodeId { get; set; }
    /// <summary>Software assigned to this computer only (e.g. approved self-service requests).</summary>
    public List<SoftwareItem> Items { get; set; } = new();
    public List<SoftwareItem> Managed { get; set; } = new();
    public List<InstalledPackage> Inventory { get; set; } = new();
    public DateTimeOffset? InventoryAt { get; set; }
    public List<DeploymentResult> History { get; set; } = new();
    public List<AgentAction> PendingActions { get; set; } = new();
    public PolicyVerification? Verification { get; set; }

    [JsonIgnore] public string MacSummary => string.Join(", ", Macs);
}

public sealed class PolicyVerification
{
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? At { get; set; }
    public bool? Ok { get; set; }
    public string Detail { get; set; } = "Waiting for the agent to check in";
}

/// <summary>One top-level policy with its folders and members, as stored in %ProgramData%\SoftwareCentre\Policies and in exports.</summary>
public sealed class PolicyFile
{
    public int FormatVersion { get; set; } = 2;
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
    public string? Server { get; set; }
    public PolicyNode Policy { get; set; } = new();
    public List<PolicyNode> Folders { get; set; } = new();
    public List<PolicyMember> Members { get; set; } = new();
}

public sealed class PolicyMember
{
    public string Code { get; set; } = "";
    public string Hostname { get; set; } = "";
    public List<string> Macs { get; set; } = new();
    public string NodeId { get; set; } = "";
    public List<SoftwareItem> Items { get; set; } = new();
}

public sealed class PolicyImportResult
{
    public int Policies { get; set; }
    public int Folders { get; set; }
    public int MembersMatched { get; set; }
    public int MembersPreStaged { get; set; }
    public int VerificationsQueued { get; set; }
}

public sealed class ManageRequest
{
    public SoftwareItem Item { get; set; } = new();
}

public sealed class JoinKeyRequest
{
    public string Key { get; set; } = "";
}

public enum PolicyNodeKind { Policy = 0, Folder = 1 }

/// <summary>
/// A node in the policy tree.
///  • Policy — holds software. Can sit at the root, in a folder or inside another policy.
///  • Folder — organises things and holds no software of its own. A root folder (e.g. "Art Department") groups
///    policies; a sub-folder (e.g. "Student PCs") groups computers and normally inherits the software of the policy above it.
/// Computers can be placed in any policy or folder.
/// </summary>
public enum PolicyUpdateMode
{
    /// <summary>Agents install updates for this policy's software as soon as they find them.</summary>
    Automatic = 0,
    /// <summary>Updates are only installed when deployed from the console (e.g. after testing in a pilot policy).</summary>
    Manual = 1,
}

public sealed class PolicyNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Short unique identifier shown to administrators (e.g. POL-7K3M9Q, FLD-2H8D4X).</summary>
    public string Code { get; set; } = "";
    /// <summary>Disabled policies keep their settings but deploy nothing (no installs, no updates) until enabled again.</summary>
    public bool Enabled { get; set; } = true;
    public PolicyUpdateMode UpdateMode { get; set; } = PolicyUpdateMode.Automatic;
    /// <summary>Windows or Linux; chosen when the policy is created and never changed. Folders ignore it.</summary>
    public PolicyPlatform Platform { get; set; } = PolicyPlatform.Windows;
    public LinuxPolicySettings Linux { get; set; } = new();
    /// <summary>Windows policies: the saved account used to install the agent on computers added to this policy by address.</summary>
    public string? DeployProfileId { get; set; }
    /// <summary>
    /// Operating Policies: the Compliance Policy assigned to it (one at a time). Changed only through the assignment
    /// workflow, never by editing the policy tree. While an enabled Compliance Policy is assigned, its update settings
    /// (UpdateMode, Schedule, per-app holds and auto-approval, Linux check frequency and scope) are kept but locked.
    /// </summary>
    public string? CompliancePolicyId { get; set; }
    [JsonIgnore] public bool IsLinux => IsPolicy && Platform == PolicyPlatform.Linux;
    /// <summary>When automatic updates run (immediately or in a maintenance window) and the restart behaviour.</summary>
    public UpdateSchedule Schedule { get; set; } = new();
    public string? ParentId { get; set; }
    public PolicyNodeKind Kind { get; set; } = PolicyNodeKind.Policy;
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Sub-folder: inherit the software of the policy above. Policy: also inherit the software of a policy above it.</summary>
    public bool InheritParent { get; set; } = true;
    /// <summary>Root folders only: optionally inherit the software of a root-level policy.</summary>
    public string? InheritFromPolicyId { get; set; }
    public int Order { get; set; }
    /// <summary>Software (policies only).</summary>
    public List<SoftwareItem> Items { get; set; } = new();

    [JsonIgnore] public bool IsPolicy => Kind == PolicyNodeKind.Policy;
    [JsonIgnore] public bool IsFolder => Kind == PolicyNodeKind.Folder;
    public PolicyNode Clone()
    {
        var c = (PolicyNode)MemberwiseClone();
        c.Items = Items.Select(i => i.Clone()).ToList();
        c.Schedule = (Schedule ?? new UpdateSchedule()).Clone();
        c.Linux = (Linux ?? new LinuxPolicySettings()).Clone();
        return c;
    }
}

/// <summary>Inheritance rules shared by the server (what agents install) and the console (what it shows).</summary>
public static class PolicyTree
{
    public sealed record Effective(SoftwareItem Item, string FromNodeId);

    /// <summary>Software that computers placed in <paramref name="nodeId"/> receive, with the node each item comes from.</summary>
    /// <summary>
    /// Software a computer placed at <paramref name="nodeId"/> receives. Windows computers get winget/Chocolatey apps
    /// from Windows policies; with <paramref name="linux"/> the Linux packages from Linux policies are returned instead.
    /// </summary>
    public static List<Effective> EffectiveItems(IReadOnlyList<PolicyNode> nodes, string? nodeId, bool linux = false)
    {
        var result = new List<Effective>();
        Collect(nodes, nodeId, result, 0, new HashSet<string>());
        return result.Where(e => (e.Item.Source == PackageSource.Linux) == linux)
            .GroupBy(e => e.Item.Key).Select(g => g.First()).ToList();
    }

    /// <summary>Policies a computer at this node gets software from (whether or not they currently have items).</summary>
    public static HashSet<string> PolicyChain(IReadOnlyList<PolicyNode> nodes, string? nodeId)
    {
        var ids = new HashSet<string>();
        var n = nodes.FirstOrDefault(x => x.Id == nodeId);
        var guard = 0;
        while (n != null && guard++ < 64)
        {
            if (n.IsPolicy) ids.Add(n.Id);
            var above = n.IsPolicy ? (n.InheritParent ? NearestPolicyAbove(nodes, n) : null)
                : n.ParentId == null ? n.InheritFromPolicyId : n.InheritParent ? n.ParentId : null;
            n = nodes.FirstOrDefault(x => x.Id == above);
        }
        return ids;
    }

    /// <summary>The nearest Linux policy that applies at a node (its update, restart and sign-in settings).</summary>
    public static PolicyNode? GoverningLinuxPolicy(IReadOnlyList<PolicyNode> nodes, string? nodeId)
    {
        var n = nodes.FirstOrDefault(x => x.Id == nodeId);
        var guard = 0;
        while (n != null && guard++ < 64)
        {
            if (n.IsPolicy && n.Platform == PolicyPlatform.Linux) return n;
            var above = n.IsPolicy ? (n.InheritParent ? NearestPolicyAbove(nodes, n) : null)
                : n.ParentId == null ? n.InheritFromPolicyId : n.InheritParent ? n.ParentId : null;
            n = nodes.FirstOrDefault(x => x.Id == above);
        }
        return null;
    }

    static void Collect(IReadOnlyList<PolicyNode> nodes, string? nodeId, List<Effective> into, int depth, HashSet<string> seen)
    {
        if (nodeId == null || depth > 64 || !seen.Add(nodeId)) return;
        var n = nodes.FirstOrDefault(x => x.Id == nodeId);
        if (n == null) return;
        if (n.IsPolicy)
        {
            if (n.Enabled) into.AddRange(n.Items.Select(i => new Effective(i, n.Id)));
            if (n.InheritParent && n.ParentId != null) Collect(nodes, NearestPolicyAbove(nodes, n), into, depth + 1, seen);
            return;
        }
        // Folder
        if (n.ParentId == null)
        {
            if (!string.IsNullOrEmpty(n.InheritFromPolicyId)) Collect(nodes, n.InheritFromPolicyId, into, depth + 1, seen);
        }
        else if (n.InheritParent) Collect(nodes, n.ParentId, into, depth + 1, seen);
    }

    /// <summary>The closest policy above a node, passing through folders that inherit.</summary>
    public static string? NearestPolicyAbove(IReadOnlyList<PolicyNode> nodes, PolicyNode n)
    {
        var cur = nodes.FirstOrDefault(x => x.Id == n.ParentId);
        var guard = 0;
        while (cur != null && guard++ < 64)
        {
            if (cur.IsPolicy) return cur.Id;
            if (cur.ParentId == null) return cur.InheritFromPolicyId;
            if (!cur.InheritParent) return null;
            cur = nodes.FirstOrDefault(x => x.Id == cur.ParentId);
        }
        return null;
    }

    /// <summary>Does this node receive software from above (drives the "inheriting" folder icon)?</summary>
    public static bool Inherits(IReadOnlyList<PolicyNode> nodes, PolicyNode n) =>
        n.ParentId == null
            ? n.IsFolder && !string.IsNullOrEmpty(n.InheritFromPolicyId)
            : n.InheritParent && NearestPolicyAbove(nodes, n) != null;

    const string CodeChars = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    public static string NewCode(PolicyNode n, IEnumerable<PolicyNode> all)
    {
        var used = all.Select(x => x.Code).Where(c => !string.IsNullOrEmpty(c)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var code = (n.IsPolicy ? "POL-" : "FLD-") + new string(Enumerable.Range(0, 6).Select(_ => CodeChars[System.Security.Cryptography.RandomNumberGenerator.GetInt32(CodeChars.Length)]).ToArray());
            if (!used.Contains(code)) return code;
        }
    }

    /// <summary>Gives every node a unique code (new nodes, or duplicates after an import).</summary>
    public static void EnsureCodes(List<PolicyNode> nodes)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
        {
            var prefix = n.IsPolicy ? "POL-" : "FLD-";
            if (string.IsNullOrEmpty(n.Code) || !n.Code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !seen.Add(n.Code))
            {
                n.Code = NewCode(n, nodes);
                seen.Add(n.Code);
            }
        }
    }

    /// <summary>Policy names are unique; folders are unique among their siblings. Returns an error or null.</summary>
    public static string? ValidateNames(IReadOnlyList<PolicyNode> nodes)
    {
        var dupPolicy = nodes.Where(n => n.IsPolicy).GroupBy(n => n.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dupPolicy != null) return $"There is more than one policy called \"{dupPolicy.Key}\". Policy names must be unique.";
        var dupFolder = nodes.Where(n => n.IsFolder).GroupBy(n => (n.ParentId ?? "") + "|" + n.Name.Trim().ToLowerInvariant()).FirstOrDefault(g => g.Count() > 1);
        if (dupFolder != null) return $"There is more than one folder called \"{dupFolder.First().Name}\" in the same place. Give each one a different name.";
        return null;
    }

    /// <summary>The computers (placement node ids) that receive a given policy's software.</summary>
    /// <summary>Does a computer placed at <paramref name="placementNodeId"/> get this policy (directly or through folders below it)?</summary>
    public static bool Receives(IReadOnlyList<PolicyNode> nodes, string? placementNodeId, string policyId) =>
        placementNodeId == policyId || PolicyChain(nodes, placementNodeId).Contains(policyId);

    /// <summary>Is there a policy anywhere inside this node (at any depth)?</summary>
    public static bool HasPolicyInside(IReadOnlyList<PolicyNode> nodes, string nodeId)
    {
        var stack = new Stack<string>();
        stack.Push(nodeId);
        var seen = new HashSet<string>();
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id)) continue;
            foreach (var child in nodes.Where(n => n.ParentId == id))
            {
                if (child.IsPolicy) return true;
                stack.Push(child.Id);
            }
        }
        return false;
    }

    /// <summary>
    /// Folders below a policy only sort computers: a folder under a policy that doesn't inherit it, and has no policy of
    /// its own inside, would leave its computers with no policy at all. That happened when a folder was created at the
    /// top level (where there is nothing to inherit) and then dragged under a policy. Such folders are set to inherit
    /// again. Folders that contain their own policies keep their setting (not inheriting can be deliberate there).
    /// Returns the folders changed.
    /// </summary>
    public static List<PolicyNode> ReattachFolders(IReadOnlyList<PolicyNode> nodes)
    {
        var changed = new List<PolicyNode>();
        int Depth(PolicyNode n)
        {
            var d = 0;
            for (var cur = n; cur.ParentId != null && d < 64; d++)
            {
                var parent = nodes.FirstOrDefault(x => x.Id == cur.ParentId);
                if (parent == null) break;
                cur = parent;
            }
            return d;
        }
        // Top-down, so a repaired parent lets its sub-folders see the policy above too.
        foreach (var f in nodes.Where(n => n.IsFolder && n.ParentId != null).OrderBy(Depth))
        {
            if (f.InheritParent || HasPolicyInside(nodes, f.Id)) continue;
            if (NearestPolicyAbove(nodes, new PolicyNode { ParentId = f.ParentId }) == null) continue;
            f.InheritParent = true;
            changed.Add(f);
        }
        return changed;
    }

    /// <summary>
    /// Updates found on agents for software their policies deploy: one entry per policy and app, with the computers
    /// that have an older version.
    /// </summary>
    public static List<PolicyUpdate> PendingUpdates(IReadOnlyList<PolicyNode> nodes, IEnumerable<ClientRecord> clients)
    {
        var list = new List<PolicyUpdate>();
        var approved = clients.Where(c => c.Status == ClientStatus.Approved && c.PolicyNodeId != null).ToList();
        var effectiveByPlacement = approved.Select(c => c.PolicyNodeId!).Distinct()
            .ToDictionary(id => id, id => EffectiveItems(nodes, id));
        foreach (var policy in nodes.Where(n => n.IsPolicy && n.Enabled))
        {
            foreach (var item in policy.Items)
            {
                var u = new PolicyUpdate { PolicyId = policy.Id, PolicyCode = policy.Code, PolicyPath = PathOf(nodes, policy.Id), Item = item, Hold = item.HoldUpdates, Mode = policy.UpdateMode, ScheduleText = (policy.Schedule ?? new UpdateSchedule()).Describe() };
                foreach (var c in approved)
                {
                    if (!effectiveByPlacement[c.PolicyNodeId!].Any(e => e.FromNodeId == policy.Id && e.Item.Key == item.Key)) continue;
                    var inv = c.Inventory.FirstOrDefault(p => PackageInfo.MakeKey(p.Source, p.Id) == item.Key);
                    if (inv == null || string.IsNullOrWhiteSpace(inv.Available) || inv.Available == inv.Version) continue;
                    if (!string.IsNullOrWhiteSpace(inv.Version) && !SemVer.IsNewer(inv.Available, inv.Version)) continue;
                    if (!string.IsNullOrWhiteSpace(item.Version)) continue;     // pinned (e.g. after a rollback)
                    u.Computers.Add(new PolicyUpdateComputer { ClientId = c.Id, Hostname = c.Hostname, Installed = inv.Version, Available = inv.Available! });
                }
                if (u.Computers.Count == 0) continue;
                u.Available = u.Computers.Select(x => x.Available).OrderByDescending(v => v, Comparer<string>.Create((a, b) => SemVer.Compare(a, b))).First();
                u.Excluded = item.ExcludedVersions.Contains(u.Available, StringComparer.OrdinalIgnoreCase);
                u.AutoApproved = item.AutoApproveUpdates;
                list.Add(u);
            }
        }
        return list.OrderBy(u => u.PolicyPath, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Item.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string PathOf(IReadOnlyList<PolicyNode> nodes, string id)
    {
        var parts = new List<string>();
        var cur = nodes.FirstOrDefault(n => n.Id == id);
        var guard = 0;
        while (cur != null && guard++ < 64) { parts.Insert(0, cur.Name); cur = nodes.FirstOrDefault(n => n.Id == cur.ParentId); }
        return string.Join(" › ", parts);
    }

    /// <summary>
    /// Converts the original model (top-level = policy, children = folders with software) to the current one:
    /// children without software become sub-folders; children with software become policies that inherit.
    /// </summary>
    public static void MigrateV1(List<PolicyNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n.ParentId == null) { n.Kind = PolicyNodeKind.Policy; continue; }
            n.Kind = n.Items.Count == 0 ? PolicyNodeKind.Folder : PolicyNodeKind.Policy;
        }
    }
}

public sealed class PolicyUpdate
{
    public string PolicyId { get; set; } = "";
    public string PolicyCode { get; set; } = "";
    public string PolicyPath { get; set; } = "";
    public SoftwareItem Item { get; set; } = new();
    public bool Hold { get; set; }
    public PolicyUpdateMode Mode { get; set; }
    public string ScheduleText { get; set; } = "";
    /// <summary>The available version is on the policy's excluded list.</summary>
    public bool Excluded { get; set; }
    /// <summary>The app's updates are approved automatically.</summary>
    public bool AutoApproved { get; set; }
    public string Available { get; set; } = "";
    public List<PolicyUpdateComputer> Computers { get; set; } = new();
}

public sealed class PolicyUpdateComputer
{
    public string ClientId { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string? Installed { get; set; }
    public string Available { get; set; } = "";
}

/// <summary>Deploy detected updates. Null lists mean "all".</summary>
public sealed class DeployUpdatesRequest
{
    public List<string>? PolicyIds { get; set; }
    /// <summary>Package keys to update (source:id); null = every app with an update.</summary>
    public List<string>? Keys { get; set; }
}

public sealed class DeployUpdatesResult
{
    public int Computers { get; set; }
    public int Updates { get; set; }
    public int Held { get; set; }
}

public sealed class ReviewItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ClientId { get; set; } = "";
    public string Hostname { get; set; } = "";
    public SoftwareItem Item { get; set; } = new();
    public Packages.PackageAction Action { get; set; }
    public string? RequestedBy { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset RequestedAt { get; set; } = DateTimeOffset.Now;
    public ReviewStatus Status { get; set; } = ReviewStatus.Pending;
    public bool InstalledBeforeReview { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    public string? DecisionNote { get; set; }
    public List<string> DeployedTo { get; set; } = new();
}

public sealed class EnrolmentToken
{
    public string TokenHash { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public bool AutoApprove { get; set; }
    public string? PolicyNodeId { get; set; }
    public string? CreatedBy { get; set; }
}

public sealed class ServerState
{
    public List<ClientRecord> Clients { get; set; } = new();
    public List<LinuxHost> LinuxHosts { get; set; } = new();
    public List<CredentialProfile> CredentialProfiles { get; set; } = new();
    public LinuxSettings Linux { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();
    public List<NotificationItem> NotificationFeed { get; set; } = new();
    public DateTimeOffset? LastSummaryAt { get; set; }
    public List<PolicyNode> Policies { get; set; } = new();
    public List<ReviewItem> Reviews { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
    public List<EnrolmentToken> EnrolmentTokens { get; set; } = new();
    public string? NvdApiKey { get; set; }
    public string? JoinKey { get; set; }
    /// <summary>2 = policy tree with root folders, policies and sub-folders.</summary>
    public int SchemaVersion { get; set; }
    public Repository.RepositorySettings Repository { get; set; } = new();
    public Repository.UpdateCacheSettings UpdateCache { get; set; } = new();
}

public sealed class ServerConfig
{
    public int Port { get; set; } = AppPaths.DefaultServerPort;
    /// <summary>IPv4 address of the network interface to listen on; null = all interfaces.</summary>
    public string? BindAddress { get; set; }
    /// <summary>After a port change the old port stays open for a while so agents that haven't checked in yet can move over.</summary>
    public int? PreviousPort { get; set; }
    public DateTimeOffset? PreviousPortUntil { get; set; }

    public bool PreviousPortActive => PreviousPort is > 0 && PreviousPort != Port && PreviousPortUntil > DateTimeOffset.Now;
}

public sealed class NetworkInterfaceInfo
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>Server network settings shown and edited in Settings → Computer role.</summary>
public sealed class ServerNetworkSettings
{
    public int Port { get; set; }
    public string? BindAddress { get; set; }
    public List<NetworkInterfaceInfo> Interfaces { get; set; } = new();
    public string Thumbprint { get; set; } = "";
    /// <summary>Address agents should use (host name of this server and the port).</summary>
    public string PreferredUrl { get; set; } = "";
    public List<string> Endpoints { get; set; } = new();
    public int? PreviousPort { get; set; }
    public DateTimeOffset? PreviousPortUntil { get; set; }
    /// <summary>Set when the saved settings differ from what the running service is using (restart pending).</summary>
    public bool RestartRequired { get; set; }
}

// ---------- Admin API payloads ----------

public sealed class AdminSnapshot
{
    public ServerInfo Info { get; set; } = new();
    public List<ClientView> Clients { get; set; } = new();
    public List<PolicyNode> Policies { get; set; } = new();
    public List<ReviewItem> Reviews { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
    public bool HasNvdApiKey { get; set; }
    public string JoinKey { get; set; } = "";
    public Repository.UpdateCacheStatus? Cache { get; set; }
    public List<LinuxHost> LinuxHosts { get; set; } = new();
    public List<CredentialProfileView> CredentialProfiles { get; set; } = new();
    public LinuxSettings Linux { get; set; } = new();
    /// <summary>Notification settings with secrets removed (HasSmtpPassword / HasNtfyToken tell whether they're set).</summary>
    public NotificationSettings Notifications { get; set; } = new();
    public bool HasSmtpPassword { get; set; }
    public bool HasNtfyToken { get; set; }
    public List<NotificationItem> NotificationFeed { get; set; } = new();
    public int UnreadNotifications { get; set; }
    /// <summary>Size of the local winget repository folder (0 when not used).</summary>
    public long RepositoryBytes { get; set; }
    public bool RepositoryEnabled { get; set; }
}

public sealed class RollbackRequest
{
    public string Key { get; set; } = "";
    public string Version { get; set; } = "";
}

public sealed class RollbackResult
{
    public int Computers { get; set; }
    public bool FromCache { get; set; }
}

public sealed class ClientView
{
    public ClientRecord Record { get; set; } = new();
    public bool Online { get; set; }
    public List<SoftwareItem> Desired { get; set; } = new();
    public string PolicyPath { get; set; } = "Unassigned";
    public int OutstandingCount { get; set; }
    /// <summary>This record is the server machine itself (never placed in a policy).</summary>
    public bool IsServer { get; set; }

    [JsonIgnore] public string Id => Record.Id;
    [JsonIgnore] public string Hostname => Record.Hostname;
    /// <summary>Display name or host name, for showing in the console.</summary>
    [JsonIgnore] public string Name => Record.Name;
    [JsonIgnore] public string StatusText => Record.Status switch
    {
        ClientStatus.Pending => "Awaiting approval",
        ClientStatus.PreStaged => "Pre-staged",
        ClientStatus.Rejected => "Rejected",
        _ => (Online ? "Online" : "Unreachable") + (Record.AwaitingPolicyCode != null ? $" · waiting for policy {Record.AwaitingPolicyCode} (import policies)" : ""),
    };
}

/// <summary>Replaces the whole policy tree and computer placements in one step ("Apply").</summary>
public sealed class PolicyTreeUpdate
{
    public List<PolicyNode> Nodes { get; set; } = new();
    /// <summary>clientId → policy node id (null/empty = Unassigned).</summary>
    public Dictionary<string, string?> Placements { get; set; } = new();
}

public sealed class ApproveReviewRequest
{
    public List<string> ClientIds { get; set; } = new();
    public string? AddToPolicyNodeId { get; set; }
    /// <summary>Place the requesting computer in this policy/folder (used when it is unassigned).</summary>
    public string? AssignClientToNodeId { get; set; }
    /// <summary>Create a new top-level policy with this name, place the computer in it and add the software.</summary>
    public string? CreatePolicyName { get; set; }
    public string? Note { get; set; }
}

public sealed class RejectRequest
{
    public string? Note { get; set; }
}

public sealed class AssignmentUpdate
{
    public List<SoftwareItem> Items { get; set; } = new();
}

public sealed class PreStageRequest
{
    public string Hostname { get; set; } = "";
    public List<string> Macs { get; set; } = new();
    public string? Notes { get; set; }
    public string? PolicyNodeId { get; set; }
}

public sealed class ReplaceClientRequest
{
    /// <summary>Identifier (code) or id of the old computer being replaced.</summary>
    public string Old { get; set; } = "";
}

public sealed class EnrolmentTokenRequest
{
    public bool AutoApprove { get; set; }
    public int ValidHours { get; set; } = 24;
    public string? PolicyNodeId { get; set; }
}

public sealed class EnrolmentTokenResponse
{
    public string Token { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class NvdKeyRequest
{
    public string? ApiKey { get; set; }
}

public sealed class ClientDetails
{
    public string? DisplayName { get; set; }
}
