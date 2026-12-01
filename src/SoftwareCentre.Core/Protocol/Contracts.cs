using System.Text.Json.Serialization;
using SoftwareCentre.Core.Packages;

namespace SoftwareCentre.Core.Protocol;

// Wire contracts shared by the server, the agent and the console. JSON (camelCase, string enums).

public enum ClientStatus { PreStaged, Pending, Approved, Rejected }
public enum SelfServiceMode { RequireApproval, InstallThenReview }
public enum ReviewStatus { Pending, Approved, Rejected }
public enum AgentActionType { Install, Upgrade, Uninstall, Inventory, UpdateAll, CheckIn, UpdateAgent, VerifyPolicy, AdoptManaged }
public enum AgentUpdateMode { Manual, Scheduled, Automatic }
public enum SelfServiceDecision { PendingReview, InstallNow, AlreadyAssigned, Rejected, NotApproved }

/// <summary>A piece of software as assigned by the server.</summary>
public sealed class SoftwareItem
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public InstallScope Scope { get; set; } = InstallScope.Machine;
    public string? Version { get; set; }
    /// <summary>Policy setting: never update this app (e.g. a recent update has a bug). Deployed updates skip it too.</summary>
    public bool HoldUpdates { get; set; }
    /// <summary>Sent to agents: don't update this app automatically; the server deploys its updates.</summary>
    public bool ManualUpdates { get; set; }

    [JsonIgnore] public string Key => PackageInfo.MakeKey(Source, Id);
    [JsonIgnore] public string SourceLabel => Source == PackageSource.Winget ? "winget" : "choco";
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;
    public SoftwareItem Clone() => (SoftwareItem)MemberwiseClone();
}

public sealed class ServerInfo
{
    public string ServerName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string Version { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public DateTimeOffset ServerTime { get; set; }
}

public sealed class AgentIdentity
{
    public string Hostname { get; set; } = "";
    public string? Domain { get; set; }
    public List<string> Macs { get; set; } = new();
    public List<string> IpAddresses { get; set; } = new();
    public string? OsVersion { get; set; }
    public string? LoggedOnUser { get; set; }
    public string? AgentVersion { get; set; }
    public double DiskTotalGb { get; set; }
    public double DiskFreeGb { get; set; }
}

public sealed class RegisterRequest
{
    public AgentIdentity Identity { get; set; } = new();
    public string? EnrolmentToken { get; set; }
    /// <summary>8-digit join key generated on the server (Dashboard / Settings).</summary>
    public string? JoinKey { get; set; }
    /// <summary>Identifier of an existing computer this one replaces (new hardware).</summary>
    public string? ReplaceCode { get; set; }
    /// <summary>The identifier this agent had before (lets agents re-join a restored server without a key, when the MAC also matches).</summary>
    public string? PreviousCode { get; set; }
}

/// <summary>Agent's view of its policy, sent when the server asks it to verify (e.g. after a policy import).</summary>
public sealed class PolicyVerifyReport
{
    public string? PolicyPath { get; set; }
    public List<string> DesiredKeys { get; set; } = new();
    public List<string> ManagedKeys { get; set; } = new();
}

public sealed class RegisterResponse
{
    public string AgentId { get; set; } = "";
    /// <summary>Short human identifier (e.g. SC-7F3K-92QD), stable across Windows reinstalls.</summary>
    public string Code { get; set; } = "";
    public string Token { get; set; } = "";
    public ClientStatus Status { get; set; }
    public string? Message { get; set; }
    /// <summary>True when the server refused to join this computer (missing/invalid join key).</summary>
    public bool Refused { get; set; }
}

public sealed class JoinVerifyRequest
{
    public string Nonce { get; set; } = "";
}

public sealed class JoinVerifyResponse
{
    /// <summary>HMAC-SHA256(joinKey, nonce + ":" + certificate thumbprint). Proves the server knows the key the user typed.</summary>
    public string Proof { get; set; } = "";
    public string ServerName { get; set; } = "";
}

public sealed class RepoManifestResponse
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>winget singleton manifest; "{{SERVER}}" placeholders are replaced by the agent with its server URL.</summary>
    public string Manifest { get; set; } = "";
}

public sealed class RepoIndexEntry
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
}

public sealed class AgentPolicy
{
    public int CheckInSeconds { get; set; } = 60;
    public int UpdateCheckHours { get; set; } = 6;
    public int InventoryHours { get; set; } = 6;
    public bool AutoUpdateManaged { get; set; } = true;
    public SelfServiceMode SelfServiceMode { get; set; } = SelfServiceMode.RequireApproval;
    public string? ChocolateySource { get; set; }
    public bool InstallChocolateyIfMissing { get; set; } = true;
    public bool InstallWingetIfMissing { get; set; } = true;
    /// <summary>Computers can only join with the server's 8-digit join key (or a deployment token).</summary>
    public bool RequireJoinKey { get; set; } = true;
    /// <summary>Users may request software from the agent window (requests go to Review).</summary>
    public bool AllowSelfService { get; set; } = true;
    /// <summary>Agents install winget software from the server's local repository instead of the internet.</summary>
    public bool UseServerRepository { get; set; }
    /// <summary>If a package isn't in the server repository, fall back to the internet.</summary>
    public bool RepositoryInternetFallback { get; set; } = true;
    public AgentUpdateMode AgentUpdateMode { get; set; } = AgentUpdateMode.Automatic;
    /// <summary>Hour of day (0–23, agent local time) for scheduled agent updates.</summary>
    public int AgentUpdateHour { get; set; } = 2;
}

public sealed class AgentUpdateInfo
{
    public string Version { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class AgentAction
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public AgentActionType Type { get; set; }
    public SoftwareItem? Item { get; set; }
    public string Trigger { get; set; } = "Admin";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class CheckInRequest
{
    public AgentIdentity Identity { get; set; } = new();
    public List<SoftwareItem> Managed { get; set; } = new();
    public bool WingetAvailable { get; set; }
    public bool ChocolateyAvailable { get; set; }
    public bool Busy { get; set; }
}

public sealed class CheckInResponse
{
    public ClientStatus Status { get; set; }
    public List<SoftwareItem> Desired { get; set; } = new();
    public List<AgentAction> Actions { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
    public BrandingInfo? Branding { get; set; }
    public string? Code { get; set; }
    public string? PolicyPath { get; set; }
    public string? ServerName { get; set; }
    /// <summary>The server's agent build; agents update to it according to the update mode.</summary>
    public AgentUpdateInfo? AgentUpdate { get; set; }
}

public sealed class BrandingInfo
{
    public string ProductName { get; set; } = "";
    public string ShortName { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string AccentColor { get; set; } = "";
    public string? SupportUrl { get; set; }
    public string? SupportEmail { get; set; }
    public string? LogoSha256 { get; set; }
}

public sealed class InstalledPackage
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Version { get; set; }
    public string? Available { get; set; }
    public bool Managed { get; set; }
}

public sealed class InventoryReport
{
    public List<InstalledPackage> Packages { get; set; } = new();
}

public sealed class DeploymentResult
{
    public string? ActionId { get; set; }
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public PackageAction Action { get; set; }
    public bool Success { get; set; }
    public int ExitCode { get; set; }
    public string Message { get; set; } = "";
    public string Trigger { get; set; } = "Assignment";
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
}

public sealed class ResultReport
{
    public List<DeploymentResult> Results { get; set; } = new();
}

public sealed class SelfServiceRequest
{
    public SoftwareItem Item { get; set; } = new();
    public PackageAction Action { get; set; } = PackageAction.Install;
    public string? RequestedBy { get; set; }
    public string? Reason { get; set; }
}

public sealed class SelfServiceResponse
{
    public SelfServiceDecision Decision { get; set; }
    public string? ReviewId { get; set; }
    public string Message { get; set; } = "";
}

// ---------- Local named-pipe protocol between the UI/tray (user session) and the agent service ----------

public sealed class PipeRequest
{
    public string Type { get; set; } = "status"; // status | request | checkin | requests
    public SelfServiceRequest? Request { get; set; }
}

public sealed class AgentStatus
{
    public bool Running { get; set; } = true;
    public string? ServerUrl { get; set; }
    public string? AgentId { get; set; }
    public string? AgentCode { get; set; }
    public string? PolicyPath { get; set; }
    public string? ServerName { get; set; }
    public bool AllowSelfService { get; set; } = true;
    public ClientStatus? Status { get; set; }
    public DateTimeOffset? LastCheckIn { get; set; }
    public DateTimeOffset? LastAttempt { get; set; }
    public string? LastError { get; set; }
    public bool ServerReachable { get; set; }
    public bool Busy { get; set; }
    public string? CurrentActivity { get; set; }
    public SelfServiceMode SelfServiceMode { get; set; }
    public List<SoftwareItem> Desired { get; set; } = new();
    public List<LocalRequest> Requests { get; set; } = new();
    public string? AgentVersion { get; set; }
}

public sealed class LocalRequest
{
    public SoftwareItem Item { get; set; } = new();
    public PackageAction Action { get; set; }
    public string? RequestedBy { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public SelfServiceDecision Decision { get; set; }
    public string? Message { get; set; }
}

public sealed class PipeResponse
{
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public AgentStatus? Status { get; set; }
    public SelfServiceResponse? SelfService { get; set; }
}
