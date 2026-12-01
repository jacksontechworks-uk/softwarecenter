using System.Text.Json.Serialization;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Server;

public sealed class ClientRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Hostname { get; set; } = "";
    public string? Domain { get; set; }
    public List<string> Macs { get; set; } = new();
    public List<string> IpAddresses { get; set; } = new();
    public string? OsVersion { get; set; }
    public string? LoggedOnUser { get; set; }
    public string? AgentVersion { get; set; }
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

    /// <summary>Software assigned directly to this client (includes approved self-service requests).</summary>
    public List<SoftwareItem> Items { get; set; } = new();
    /// <summary>Software lists assigned directly to this client.</summary>
    public List<string> ListIds { get; set; } = new();
    public List<SoftwareItem> Managed { get; set; } = new();
    public List<InstalledPackage> Inventory { get; set; } = new();
    public DateTimeOffset? InventoryAt { get; set; }
    public List<DeploymentResult> History { get; set; } = new();
    public List<AgentAction> PendingActions { get; set; } = new();

    [JsonIgnore] public string MacSummary => string.Join(", ", Macs);
}

/// <summary>A named, reusable software list (e.g. "Office PCs", "Developers").</summary>
public sealed class SoftwareList
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<SoftwareItem> Items { get; set; } = new();
    [JsonIgnore] public int ItemCount => Items.Count;
}

public enum RuleMatch { Hostname, MacAddress, AllClients, Domain }

/// <summary>Maps clients to software lists by hostname wildcard, MAC address or domain.</summary>
public sealed class AssignmentRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public RuleMatch Match { get; set; } = RuleMatch.Hostname;
    /// <summary>Comma/semicolon separated. Hostname supports * and ? wildcards.</summary>
    public string Pattern { get; set; } = "";
    public List<string> ListIds { get; set; } = new();
    public bool Enabled { get; set; } = true;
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
    /// <summary>True when policy allowed the install to proceed before review (InstallThenReview).</summary>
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
    public string? CreatedBy { get; set; }
}

public sealed class ServerState
{
    public List<ClientRecord> Clients { get; set; } = new();
    public List<SoftwareList> Lists { get; set; } = new();
    public List<AssignmentRule> Rules { get; set; } = new();
    public List<ReviewItem> Reviews { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
    public List<EnrolmentToken> EnrolmentTokens { get; set; } = new();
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
    public List<SoftwareList> Lists { get; set; } = new();
    public List<AssignmentRule> Rules { get; set; } = new();
    public List<ReviewItem> Reviews { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
}

/// <summary>Client as shown in the console, with computed status and desired software.</summary>
public sealed class ClientView
{
    public ClientRecord Record { get; set; } = new();
    public bool Online { get; set; }
    public List<SoftwareItem> Desired { get; set; } = new();
    public List<string> MatchedRuleNames { get; set; } = new();
    public int OutstandingCount { get; set; }

    [JsonIgnore] public string Id => Record.Id;
    [JsonIgnore] public string Hostname => Record.Hostname;
    [JsonIgnore] public string StatusText => Record.Status switch
    {
        ClientStatus.Pending => "Awaiting approval",
        ClientStatus.PreStaged => "Pre-staged (no agent yet)",
        ClientStatus.Rejected => "Rejected",
        _ => Online ? "Online" : "Unreachable",
    };
}

public sealed class ApproveReviewRequest
{
    public List<string> ClientIds { get; set; } = new();
    public string? AddToListId { get; set; }
    public string? Note { get; set; }
}

public sealed class RejectRequest
{
    public string? Note { get; set; }
}

public sealed class AssignmentUpdate
{
    public List<string> ListIds { get; set; } = new();
    public List<SoftwareItem> Items { get; set; } = new();
}

public sealed class PreStageRequest
{
    public string Hostname { get; set; } = "";
    public List<string> Macs { get; set; } = new();
    public string? Notes { get; set; }
    public List<string> ListIds { get; set; } = new();
}

public sealed class EnrolmentTokenRequest
{
    public bool AutoApprove { get; set; }
    public int ValidHours { get; set; } = 24;
}

public sealed class EnrolmentTokenResponse
{
    public string Token { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
