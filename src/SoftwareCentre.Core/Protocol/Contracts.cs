using System.Text.Json.Serialization;
using SoftwareCentre.Core.Packages;

namespace SoftwareCentre.Core.Protocol;

// Wire contracts shared by the server, the agent and the console. JSON (camelCase, string enums).

public enum ClientStatus { PreStaged, Pending, Approved, Rejected }
public enum SelfServiceMode { RequireApproval, InstallThenReview }
public enum ReviewStatus { Pending, Approved, Rejected }
public enum AgentActionType
{
    Install, Upgrade, Uninstall, Inventory, UpdateAll, CheckIn, UpdateAgent, VerifyPolicy, AdoptManaged,
    // 1.0.9.1 (sent only to agents reporting the "actions-2" capability; older agents can't read them):
    /// <summary>Re-apply the policy now: forget failure back-off and install anything missing (an administrator's request).</summary>
    Recheck,
    /// <summary>Run a fix (<see cref="AgentAction.Fix"/>), e.g. install the Visual C++ runtime or repair winget.</summary>
    Remediate,
    /// <summary>Change the agent run mode (<see cref="AgentAction.RunMode"/>).</summary>
    SetRunMode,
}

/// <summary>
/// How the agent runs package managers. System: as the agent service (LocalSystem). UserSession: in the signed-in
/// user's session (needs someone signed in). Hybrid: as SYSTEM first, then in the user's session if SYSTEM can't.
/// </summary>
public enum AgentRunMode { System, UserSession, Hybrid }

/// <summary>A problem the agent found on its computer (e.g. winget can't start as SYSTEM), with any fix it applied.</summary>
public sealed class AgentProblem
{
    public string Code { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Detail { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public bool Fixed { get; set; }
    public string? Remediation { get; set; }
}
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
    /// <summary>Sent to agents: when automatic updates may run and whether to restart afterwards (from the app's policy).</summary>
    public UpdateSchedule? Schedule { get; set; }
    /// <summary>Policy setting: install this app's updates automatically even when the policy deploys updates manually.</summary>
    public bool AutoApproveUpdates { get; set; }
    /// <summary>Policy setting: versions that must not be installed (e.g. a known-bad release). Agents skip them.</summary>
    public List<string> ExcludedVersions { get; set; } = new();

    [JsonIgnore] public string Key => PackageInfo.MakeKey(Source, Id);
    [JsonIgnore] public string SourceLabel => Source switch { PackageSource.Winget => "winget", PackageSource.Linux => "linux", _ => "choco" };
    /// <summary>Linux packages: the name on RPM-based systems (dnf/zypper) when it differs from the Debian/apt name in <see cref="Id"/>.</summary>
    public string? RpmName { get; set; }
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;
    public SoftwareItem Clone()
    {
        var c = (SoftwareItem)MemberwiseClone();
        c.ExcludedVersions = ExcludedVersions.ToList();
        c.Schedule = Schedule?.Clone();
        return c;
    }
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
    /// <summary>The policy (POL-/FLD- identifier) this computer was in on its previous server, so a new server can place it.</summary>
    public string? LastPolicyCode { get; set; }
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

/// <summary>A package version held in the server's update cache.</summary>
public sealed class CacheIndexEntry
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>SHA-256 of the cached file (Chocolatey .nupkg or winget installer).</summary>
    public string Sha256 { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string Key => PackageInfo.MakeKey(Source, Id);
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
    /// <summary>
    /// A computer that joins from another server (or after a server re-install) with a policy identifier this server
    /// doesn't have waits, unchanged, until that policy is imported and is then placed in it automatically.
    /// </summary>
    public bool WaitForPoliciesOnJoin { get; set; } = true;
    /// <summary>Set by the server when its update cache is on: agents install cached versions from the server first.</summary>
    public bool UseUpdateCache { get; set; }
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
    /// <summary>Install an older version over a newer one (rollback).</summary>
    public bool AllowDowngrade { get; set; }
    public string Trigger { get; set; } = "Admin";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>For <see cref="AgentActionType.Remediate"/>: the fix to run (a <c>FixAction</c> name).</summary>
    public string? Fix { get; set; }
    /// <summary>For <see cref="AgentActionType.SetRunMode"/>.</summary>
    public AgentRunMode? RunMode { get; set; }
}

public sealed class CheckInRequest
{
    public AgentIdentity Identity { get; set; } = new();
    public List<SoftwareItem> Managed { get; set; } = new();
    public bool WingetAvailable { get; set; }
    public bool ChocolateyAvailable { get; set; }
    public bool Busy { get; set; }
    /// <summary>What the agent is doing now (shown in the console's Tasks bar).</summary>
    public string? Activity { get; set; }
    /// <summary>Features this agent supports, e.g. "restrictions-1" (it enforces and confirms deployment restrictions).</summary>
    public List<string> Capabilities { get; set; } = new();
    /// <summary>Version of the deployment restrictions the agent applied from its previous check-in.</summary>
    public string? RestrictionAck { get; set; }
    /// <summary>The run mode in effect, and where it was set ("server", "workstation" or "default").</summary>
    public AgentRunMode? RunMode { get; set; }
    public string? RunModeSource { get; set; }
    /// <summary>When the mode was last changed on the workstation (so the newer of server and workstation wins).</summary>
    public DateTimeOffset? LocalRunModeAt { get; set; }
    /// <summary>Problems the agent found on this computer (current state; empty when healthy).</summary>
    public List<AgentProblem>? Health { get; set; }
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
    /// <summary>Identifier of the policy or folder this computer is placed in (remembered for moving to another server).</summary>
    public string? PolicyCode { get; set; }
    /// <summary>
    /// The address agents should use. If the server's port or network interface changed, agents switch to it after
    /// confirming it presents the same certificate.
    /// </summary>
    public string? PreferredUrl { get; set; }
    /// <summary>Every address this server can be reached on (tried, with the same certificate pin, if the usual one fails).</summary>
    public List<string> Endpoints { get; set; } = new();
    /// <summary>Set when the server is holding this computer until its previous policy is imported.</summary>
    public string? AwaitingPolicyCode { get; set; }
    /// <summary>Deployment restrictions from compliance and emergency suspensions (null from older servers).</summary>
    public DeploymentRestrictions? Restrictions { get; set; }
    /// <summary>Run mode chosen on the server (null = not set there), when, and whether the workstation may change it.</summary>
    public AgentRunMode? RunMode { get; set; }
    public DateTimeOffset? RunModeSetAt { get; set; }
    public bool RunModeLocked { get; set; }
}

/// <summary>
/// What an agent may change on its own. Older agents ignore this (the server enforces it through AutoUpdateManaged,
/// per-app ManualUpdates, restart settings and by holding jobs); newer agents also check it before every software
/// change, stop automatic changes if they can't reach the server for AuthorisationMinutes, and confirm the Version.
/// </summary>
public sealed class DeploymentRestrictions
{
    public string Version { get; set; } = "";
    public bool AutomaticUpdatesBlocked { get; set; }
    public bool AutomaticChangesBlocked { get; set; }
    public bool RestartsBlocked { get; set; }
    /// <summary>An emergency suspension covers this computer: hold even jobs already received.</summary>
    public bool ManualChangesBlocked { get; set; }
    public List<string> SuspendedApps { get; set; } = new();
    public List<string> Reasons { get; set; } = new();
    public int? AuthorisationMinutes { get; set; }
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
    public string? IconSha256 { get; set; }
    /// <summary>True when the server sends branding v2 (logo and icon only); agents then mirror it exactly, including resets.</summary>
    public bool IconsOnly { get; set; }
}

/// <summary>When policy software is updated automatically, and whether computers restart afterwards.</summary>
public enum UpdateTiming
{
    /// <summary>As soon as the agent finds an update.</summary>
    Immediately = 0,
    /// <summary>Only during the maintenance window (days and hours, agent local time).</summary>
    MaintenanceWindow = 1,
    /// <summary>On selected days at a set time (or later that day if the computer was off).</summary>
    Scheduled = 2,
}

/// <summary>Shown to signed-in users by the tray when an update needs apps closed, or a restart is due.</summary>
public sealed class UserPrompt
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>"close-apps" or "restart".</summary>
    public string Kind { get; set; } = "close-apps";
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public List<string> Apps { get; set; } = new();
    /// <summary>Final prompt: no postponing; the action happens at the deadline.</summary>
    public bool Final { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public string NowLabel { get; set; } = "Update now";
    public string LaterLabel { get; set; } = "Remind me later";
}

/// <summary>What happens when an app being updated is open.</summary>
public enum CloseAppsBehaviour
{
    /// <summary>Ask the user to close it (they can postpone a set number of times).</summary>
    Prompt = 0,
    /// <summary>Close it automatically, then update.</summary>
    CloseAutomatically = 1,
    /// <summary>Never close it: wait until it isn't running.</summary>
    DoNotClose = 2,
}

/// <summary>How a restart after updates is carried out.</summary>
public enum RestartTiming
{
    /// <summary>Restart after a warning period.</summary>
    AfterWarning = 0,
    /// <summary>Restart at a set time (e.g. 03:00), outside working hours.</summary>
    AtTime = 1,
    /// <summary>Ask the signed-in user; they can postpone a set number of times.</summary>
    AskUser = 2,
}

public enum RebootBehaviour
{
    Never = 0,
    /// <summary>Restart only when an installer reports that a restart is needed.</summary>
    IfRequired = 1,
    /// <summary>Restart after any update was installed.</summary>
    Always = 2,
}

public sealed class UpdateSchedule
{
    public UpdateTiming Timing { get; set; } = UpdateTiming.Immediately;
    public List<DayOfWeek> Days { get; set; } = Enum.GetValues<DayOfWeek>().ToList();
    /// <summary>Window start hour (0–23). When the end is earlier than the start, the window runs past midnight.</summary>
    public int StartHour { get; set; } = 18;
    public int EndHour { get; set; } = 6;
    public int StartMinute { get; set; }
    public RebootBehaviour Reboot { get; set; } = RebootBehaviour.Never;
    /// <summary>Warning given to signed-in users before the restart.</summary>
    public int RebootDelayMinutes { get; set; } = 15;
    public RestartTiming RestartTiming { get; set; } = RestartTiming.AfterWarning;
    /// <summary>Hour (0–23) for <see cref="RestartTiming.AtTime"/>.</summary>
    public int RestartAtHour { get; set; } = 3;
    public int RestartPostponeMinutes { get; set; } = 60;
    public int RestartMaxPostpones { get; set; } = 3;

    // Open apps
    public CloseAppsBehaviour CloseApps { get; set; } = CloseAppsBehaviour.Prompt;
    public int PromptCount { get; set; } = 2;
    public int PromptIntervalMinutes { get; set; } = 120;
    public bool ForceAfterPrompts { get; set; } = true;
    public int FinalPromptMinutes { get; set; } = 5;

    public bool IsOpen(DateTime now)
    {
        if (Timing == UpdateTiming.Immediately) return true;
        if (Timing == UpdateTiming.Scheduled)
            return Days.Contains(now.DayOfWeek) && now.TimeOfDay >= new TimeSpan(StartHour, StartMinute, 0);
        var h = now.Hour;
        var today = Days.Contains(now.DayOfWeek);
        if (StartHour == EndHour) return today;                              // whole day
        if (StartHour < EndHour) return today && h >= StartHour && h < EndHour;
        var yesterday = Days.Contains(now.AddDays(-1).DayOfWeek);           // window crosses midnight
        return (today && h >= StartHour) || (yesterday && h < EndHour);
    }

    /// <summary>Identifies the current window occurrence (so an agent runs one update pass per window).</summary>
    public string WindowKey(DateTime now) =>
        StartHour > EndHour && now.Hour < EndHour ? now.AddDays(-1).ToString("yyyy-MM-dd") : now.ToString("yyyy-MM-dd");

    public string Describe()
    {
        var when = Timing switch
        {
            UpdateTiming.Immediately => "as soon as found",
            UpdateTiming.Scheduled => $"{DaysText()} at {StartHour:00}:{StartMinute:00}",
            _ => $"{DaysText()} {StartHour:00}:00–{EndHour:00}:00",
        };
        var how = RestartTiming switch
        {
            RestartTiming.AtTime => $"at {RestartAtHour:00}:00",
            RestartTiming.AskUser => $"when the user agrees (max {RestartMaxPostpones} postpones)",
            _ => $"after a {RebootDelayMinutes} min warning",
        };
        var reboot = Reboot switch
        {
            RebootBehaviour.Always => $", restart {how}",
            RebootBehaviour.IfRequired => $", restart if needed {how}",
            _ => "",
        };
        return when + reboot;
    }

    public string DaysText()
    {
        if (Days.Count == 7) return "Every day";
        var set = Days.ToHashSet();
        if (set.SetEquals(new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday })) return "Mon–Fri";
        if (set.SetEquals(new[] { DayOfWeek.Saturday, DayOfWeek.Sunday })) return "Weekends";
        var order = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        return string.Join(", ", order.Where(set.Contains).Select(d => d.ToString()[..3]));
    }

    public UpdateSchedule Clone()
    {
        var c = (UpdateSchedule)MemberwiseClone();
        c.Days = Days.ToList();
        return c;
    }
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
    /// <summary>Why it failed (a <c>ProblemCode</c> name; set by 1.0.9.1+ agents, otherwise worked out by the server).</summary>
    public string? Cause { get; set; }
    /// <summary>What the agent did about it (e.g. "Installed the Visual C++ runtime and retried").</summary>
    public string? Remediation { get; set; }
    /// <summary>How it ran: "System" or "UserSession".</summary>
    public string? RanAs { get; set; }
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
    public string Type { get; set; } = "status"; // status | request | checkin | requests | prompt
    public SelfServiceRequest? Request { get; set; }
    /// <summary>Answer to a user prompt shown by the tray: "now" or "later".</summary>
    public string? PromptId { get; set; }
    public string? Answer { get; set; }
    /// <summary>For "runmode": the mode to use on this computer.</summary>
    public AgentRunMode? RunMode { get; set; }
    /// <summary>Set by the agent from the caller's token (never trusted from the request): an elevated administrator.</summary>
    public bool CallerIsAdmin { get; set; }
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
    /// <summary>The server presented a different certificate than the one this agent trusts: it stays disconnected.</summary>
    public bool IdentityMismatch { get; set; }
    public string? Thumbprint { get; set; }
    public string? PolicyCode { get; set; }
    public string? AwaitingPolicyCode { get; set; }
    public List<string> KnownEndpoints { get; set; } = new();
    /// <summary>A question for the signed-in user (close apps for an update, or restart), shown by the tray icon.</summary>
    public UserPrompt? Prompt { get; set; }
    public bool ServerReachable { get; set; }
    public bool Busy { get; set; }
    public string? CurrentActivity { get; set; }
    public SelfServiceMode SelfServiceMode { get; set; }
    public List<SoftwareItem> Desired { get; set; } = new();
    public List<LocalRequest> Requests { get; set; } = new();
    public string? AgentVersion { get; set; }
    public AgentRunMode RunMode { get; set; }
    public string? RunModeSource { get; set; }
    public bool RunModeLocked { get; set; }
    public List<AgentProblem> Health { get; set; } = new();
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
