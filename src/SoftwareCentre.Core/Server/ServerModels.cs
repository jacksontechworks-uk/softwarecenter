using System.Text.Json.Serialization;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Server;

public sealed class ClientRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Short, human-friendly identifier (SC-XXXX-XXXX). Survives Windows reinstalls and hardware replacement.</summary>
    public string Code { get; set; } = "";
    public string Hostname { get; set; } = "";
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
    public int FormatVersion { get; set; } = 1;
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

/// <summary>
/// A node in the policy tree. Top-level nodes (ParentId == null) are policies (e.g. "Classroom 4");
/// child nodes are folders (e.g. "Student PCs", "Teacher"). Each node has its own software list and,
/// for folders, can inherit its parent's software.
/// </summary>
public sealed class PolicyNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? ParentId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool InheritParent { get; set; } = true;
    public int Order { get; set; }
    public List<SoftwareItem> Items { get; set; } = new();

    [JsonIgnore] public bool IsPolicy => ParentId == null;
    public PolicyNode Clone()
    {
        var c = (PolicyNode)MemberwiseClone();
        c.Items = Items.Select(i => i.Clone()).ToList();
        return c;
    }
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
    public List<PolicyNode> Policies { get; set; } = new();
    public List<ReviewItem> Reviews { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
    public List<EnrolmentToken> EnrolmentTokens { get; set; } = new();
    public string? NvdApiKey { get; set; }
    public string? JoinKey { get; set; }
    public Repository.RepositorySettings Repository { get; set; } = new();
}

public sealed class ServerConfig
{
    public int Port { get; set; } = AppPaths.DefaultServerPort;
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
    [JsonIgnore] public string StatusText => Record.Status switch
    {
        ClientStatus.Pending => "Awaiting approval",
        ClientStatus.PreStaged => "Pre-staged",
        ClientStatus.Rejected => "Rejected",
        _ => Online ? "Online" : "Unreachable",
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
