using System.Text.Json.Serialization;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Compliance;

// The four independent states (never combined into one field):
//   ComplianceStatus      — are the organisation's requirements met?            (assessments)
//   EnforcementMode       — may Software Centre remediate automatically?        (policy setting)
//   RolloutState          — progress of one application/version deployment       (rollouts)
//   SuspensionStatus      — does an emergency suspension block deployment?       (derived from suspensions)

public enum EnforcementMode { AuditOnly = 0, Automatic = 1, Suspended = 2 }

public enum ComplianceStatus { NotEvaluated = 0, Compliant = 1, Pending = 2, NonCompliant = 3, Unknown = 4, Exempt = 5 }

public enum RolloutState
{
    Discovered = 0, AwaitingApproval = 1, Approved = 2, Scheduled = 3, WaitingForRing = 4, Deploying = 5, Observing = 6,
    AwaitingPromotion = 7, Paused = 8, Completed = 9, Failed = 10, Cancelled = 11, Superseded = 12,
}

public enum SuspensionStatus { None = 0, Active = 1, Partial = 2 }

public enum OutcomeState { Pending = 0, Held = 1, Dispatched = 2, Running = 3, Succeeded = 4, Failed = 5, Skipped = 6 }

public enum RingStageState { Waiting = 0, Eligible = 1, Deploying = 2, Observing = 3, Completed = 4, Skipped = 5 }

public enum OrgPolicyAnswer { Yes = 0, No = 1, Unsure = 2 }

/// <summary>Where a deadline is counted from. Publication dates aren't provided by winget, Chocolatey, apt, dnf or zypper, so that basis always uses the fallback.</summary>
public enum DeadlineBasis { PublicationDate = 0, FirstDetected = 1, Approval = 2 }

public enum UpdateCategory { CriticalSecurity = 0, Security = 1, Standard = 2, Major = 3, OperatingSystem = 4 }

public enum AppBehaviour
{
    KeepUpdated = 0, InstallIfMissing = 1, UpdateIfInstalled = 2, MinimumVersion = 3, FixedVersion = 4,
    RequireApproval = 5, AuditOnly = 6, Prohibited = 7, Excluded = 8,
}

public enum ExceptionScope { Endpoint = 0, Application = 1, ApplicationVersion = 2, Folder = 3 }

public enum UnavailableHandling { Unknown = 0, NonCompliant = 1 }

public enum PendingRestartHandling { Pending = 0, Ignore = 1 }

public enum RingTargetKind { OperatingPolicy = 0, Folder = 1, Endpoint = 2 }

public enum SuspensionScope
{
    Estate = 0, Windows = 1, Linux = 2, CompliancePolicy = 3, OperatingPolicy = 4, Folder = 5, Ring = 6, Application = 7, ApplicationVersion = 8,
}

public enum SuspensionState { Active = 0, Resumed = 1 }

public sealed class DeadlineRule
{
    public bool Enabled { get; set; } = true;
    public int Hours { get; set; } = 24 * 14;
    public DeadlineRule Clone() => (DeadlineRule)MemberwiseClone();
    public static string Describe(int hours) => hours % 24 == 0 ? $"{hours / 24} day(s)" : $"{hours} hour(s)";
}

public sealed class ComplianceDeadlines
{
    /// <summary>No provider currently reports update severity, so this is listed as unsupported and not applied.</summary>
    public DeadlineRule Critical { get; set; } = new() { Hours = 48 };
    /// <summary>Linux only: apt (-security pockets), dnf/yum (updateinfo) and zypper (patches) mark security updates.</summary>
    public DeadlineRule Security { get; set; } = new() { Hours = 24 * 7 };
    public DeadlineRule Standard { get; set; } = new() { Hours = 24 * 14 };
    /// <summary>Updates that change the major version number.</summary>
    public DeadlineRule Major { get; set; } = new() { Hours = 24 * 30 };
    /// <summary>Linux kernel and core OS packages.</summary>
    public DeadlineRule OperatingSystem { get; set; } = new() { Hours = 24 * 14 };
    public DeadlineBasis Basis { get; set; } = DeadlineBasis.FirstDetected;
    /// <summary>Used when the chosen basis isn't available (publication dates never are).</summary>
    public DeadlineBasis Fallback { get; set; } = DeadlineBasis.FirstDetected;

    public DeadlineRule For(UpdateCategory c) => c switch
    {
        UpdateCategory.CriticalSecurity => Critical, UpdateCategory.Security => Security, UpdateCategory.Major => Major,
        UpdateCategory.OperatingSystem => OperatingSystem, _ => Standard,
    };

    public ComplianceDeadlines Clone() => new()
    {
        Critical = Critical.Clone(), Security = Security.Clone(), Standard = Standard.Clone(), Major = Major.Clone(),
        OperatingSystem = OperatingSystem.Clone(), Basis = Basis, Fallback = Fallback,
    };
}

/// <summary>A per-application requirement (selected applications, exclusions, minimum or fixed versions, prohibited software).</summary>
public sealed class AppRule
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public AppBehaviour Behaviour { get; set; } = AppBehaviour.KeepUpdated;
    /// <summary>Minimum or fixed version.</summary>
    public string? Version { get; set; }
    public List<string> ExcludedVersions { get; set; } = new();
    [JsonIgnore] public string Key => PackageInfo.MakeKey(Source, Id);
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;
    public AppRule Clone() { var c = (AppRule)MemberwiseClone(); c.ExcludedVersions = ExcludedVersions.ToList(); return c; }
}

public sealed class ComplianceScope
{
    /// <summary>Software assigned by the linked Operating Policies (the Operating Policy stays the owner).</summary>
    public bool AssignedApps { get; set; } = true;
    /// <summary>Everything installed that the provider can update (Windows: winget/Chocolatey inventory; Linux: every package with an update).</summary>
    public bool AllInstalled { get; set; }
    /// <summary>Windows: a built-in list of commonly attacked applications; Linux: updates marked as security updates.</summary>
    public bool SecurityCritical { get; set; } = true;
    /// <summary>Linux: kernel and core operating system packages.</summary>
    public bool OperatingSystem { get; set; }
    public List<AppRule> Rules { get; set; } = new();
    public ComplianceScope Clone() => new() { AssignedApps = AssignedApps, AllInstalled = AllInstalled, SecurityCritical = SecurityCritical, OperatingSystem = OperatingSystem, Rules = Rules.Select(r => r.Clone()).ToList() };
}

public sealed class DeploymentRing
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Hours after the update was discovered (or approved) before this ring may start.</summary>
    public int DelayHours { get; set; }
    /// <summary>Successful installations needed in this ring before the next ring may start.</summary>
    public int MinSuccess { get; set; } = 1;
    /// <summary>Completed attempts (success or failure) needed before this ring counts as done.</summary>
    public int MinSamples { get; set; } = 1;
    /// <summary>Hours to watch this ring after it finishes before the next ring may start.</summary>
    public int ObservationHours { get; set; }
    /// <summary>The next ring only starts when an administrator promotes it.</summary>
    public bool ManualPromotion { get; set; }
    /// <summary>Each update needs approval before this ring starts (normally set on the first ring).</summary>
    public bool RequireApproval { get; set; }
    public DeploymentRing Clone() => (DeploymentRing)MemberwiseClone();
}

public sealed class RingAssignment
{
    public RingTargetKind Kind { get; set; }
    public string TargetId { get; set; } = "";
    public string RingId { get; set; } = "";
}

/// <summary>A recurring window in the policy's time zone.</summary>
public sealed class TimeWindow
{
    public bool AnyTime { get; set; } = true;
    public List<DayOfWeek> Days { get; set; } = Enum.GetValues<DayOfWeek>().ToList();
    public int StartHour { get; set; } = 18;
    public int EndHour { get; set; } = 6;

    public bool IsOpen(DateTime local)
    {
        if (AnyTime) return true;
        if (StartHour == EndHour) return Days.Contains(local.DayOfWeek);
        if (StartHour < EndHour) return Days.Contains(local.DayOfWeek) && local.Hour >= StartHour && local.Hour < EndHour;
        // Overnight: belongs to the day it started.
        if (local.Hour >= StartHour) return Days.Contains(local.DayOfWeek);
        return local.Hour < EndHour && Days.Contains(local.AddDays(-1).DayOfWeek);
    }

    /// <summary>The next time the window is open at or after <paramref name="from"/> (null if it never opens).</summary>
    public DateTime? NextOpen(DateTime from)
    {
        if (AnyTime) return from;
        if (Days.Count == 0) return null;
        var t = new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0, from.Kind);
        if (IsOpen(from)) return from;
        for (var i = 0; i < 24 * 8; i++)
        {
            t = t.AddHours(1);
            if (IsOpen(t)) return t;
        }
        return null;
    }

    public string Describe()
    {
        if (AnyTime) return "any time";
        if (Days.Count == 0) return "never (no days selected)";
        var days = Days.Count == 7 ? "every day" : Days.OrderBy(d => ((int)d + 6) % 7).Select(d => d.ToString()[..3]).Aggregate((a, b) => a + ", " + b);
        return StartHour == EndHour ? $"{days}, all day" : $"{days}, {StartHour:00}:00–{EndHour:00}:00";
    }

    public TimeWindow Clone() { var c = (TimeWindow)MemberwiseClone(); c.Days = Days.ToList(); return c; }
}

public sealed class MaintenanceSettings
{
    /// <summary>Linux only: downloads happen as part of the install on Windows agents (no separate step).</summary>
    public TimeWindow Download { get; set; } = new();
    public TimeWindow Install { get; set; } = new() { AnyTime = false, StartHour = 18, EndHour = 6 };
    public TimeWindow Restart { get; set; } = new() { AnyTime = false, StartHour = 2, EndHour = 5 };
    /// <summary>Windows time zone id; null = the server's time zone. (Endpoint-local time isn't used: windows are checked on the server.)</summary>
    public string? TimeZoneId { get; set; }
    public RebootBehaviour Reboot { get; set; } = RebootBehaviour.IfRequired;
    public int MaxConcurrent { get; set; } = 10;
    public int RetryIntervalMinutes { get; set; } = 60;
    public int MaxRetries { get; set; } = 2;
    /// <summary>Spread starts by up to this many minutes after a ring becomes eligible.</summary>
    public int RandomDelayMinutes { get; set; } = 15;
    public bool RetryOnReconnect { get; set; } = true;
    public bool ReportPendingRestart { get; set; } = true;
    /// <summary>When set, an update due within this many hours may install outside the install window (audited). 0 = never.</summary>
    public int EmergencyOverrideHours { get; set; }

    public DateTime Local(DateTimeOffset now)
    {
        try { return TimeZoneId == null ? now.LocalDateTime : TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId)).DateTime; }
        catch { return now.LocalDateTime; }
    }

    public MaintenanceSettings Clone()
    {
        var c = (MaintenanceSettings)MemberwiseClone();
        c.Download = Download.Clone();
        c.Install = Install.Clone();
        c.Restart = Restart.Clone();
        return c;
    }
}

public sealed class FailureProtection
{
    public bool AutoSuspend { get; set; } = true;
    public double MaxFailurePercent { get; set; } = 10;
    /// <summary>0 = no absolute limit.</summary>
    public int MaxFailures { get; set; } = 3;
    /// <summary>Completed (succeeded or failed) distinct endpoints needed before the percentage is checked.</summary>
    public int MinSample { get; set; } = 5;
    public bool Notify { get; set; } = true;
    public bool ApprovalToResume { get; set; } = true;
    public FailureProtection Clone() => (FailureProtection)MemberwiseClone();
}

public sealed class AvailabilitySettings
{
    public int MaxCheckInHours { get; set; } = 72;
    public int MaxInventoryHours { get; set; } = 48;
    public int MaxAssessmentHours { get; set; } = 24;
    public UnavailableHandling Offline { get; set; } = UnavailableHandling.Unknown;
    public UnavailableHandling Stale { get; set; } = UnavailableHandling.Unknown;
    public PendingRestartHandling PendingRestart { get; set; } = PendingRestartHandling.Pending;
    public AvailabilitySettings Clone() => (AvailabilitySettings)MemberwiseClone();
}

/// <summary>
/// An independent, reusable Compliance Policy: WHEN software must be maintained, HOW deployments are controlled and
/// WHETHER requirements are met. It is assigned to Operating Policies (the existing Windows/Linux policies), which keep
/// membership, software and connection settings.
/// </summary>
public sealed class CompliancePolicy
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IncludeWindows { get; set; } = true;
    public bool IncludeLinux { get; set; }
    public string? Reference { get; set; }
    public string? Owner { get; set; }
    public bool Enabled { get; set; } = true;
    public EnforcementMode Mode { get; set; } = EnforcementMode.AuditOnly;
    public OrgPolicyAnswer OrgPolicy { get; set; } = OrgPolicyAnswer.Unsure;
    public ComplianceDeadlines Deadlines { get; set; } = new();
    public ComplianceScope Scope { get; set; } = new();
    public List<DeploymentRing> Rings { get; set; } = new();
    public string? DefaultRingId { get; set; }
    public List<RingAssignment> RingAssignments { get; set; } = new();
    public MaintenanceSettings Maintenance { get; set; } = new();
    public FailureProtection Failure { get; set; } = new();
    public AvailabilitySettings Availability { get; set; } = new();
    public int Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset ModifiedAt { get; set; } = DateTimeOffset.Now;
    public string ModifiedBy { get; set; } = "";

    public bool Supports(bool linux) => linux ? IncludeLinux : IncludeWindows;
    [JsonIgnore] public string Platforms => IncludeWindows && IncludeLinux ? "Windows and Linux" : IncludeLinux ? "Linux" : "Windows";

    public CompliancePolicy Clone()
    {
        var c = (CompliancePolicy)MemberwiseClone();
        c.Deadlines = Deadlines.Clone();
        c.Scope = Scope.Clone();
        c.Rings = Rings.Select(r => r.Clone()).ToList();
        c.RingAssignments = RingAssignments.Select(r => new RingAssignment { Kind = r.Kind, TargetId = r.TargetId, RingId = r.RingId }).ToList();
        c.Maintenance = Maintenance.Clone();
        c.Failure = Failure.Clone();
        c.Availability = Availability.Clone();
        return c;
    }

    /// <summary>The ring templates offered by the wizard.</summary>
    public static List<DeploymentRing> RingTemplate(int stages) => stages switch
    {
        <= 1 => new() { new DeploymentRing { Name = "All computers", DelayHours = 0 } },
        2 => new()
        {
            new DeploymentRing { Name = "Ring 0 – Pilot", DelayHours = 0, MinSuccess = 1, MinSamples = 1, ObservationHours = 24 },
            new DeploymentRing { Name = "Ring 1 – Everyone else", DelayHours = 48 },
        },
        3 => new()
        {
            new DeploymentRing { Name = "Ring 0 – IT / Test Systems", DelayHours = 0, MinSuccess = 1, MinSamples = 1, ObservationHours = 24 },
            new DeploymentRing { Name = "Ring 1 – Pilot Users", DelayHours = 24, MinSuccess = 2, MinSamples = 2, ObservationHours = 24 },
            new DeploymentRing { Name = "Ring 2 – Everyone else", DelayHours = 72 },
        },
        _ => new()
        {
            new DeploymentRing { Name = "Ring 0 – IT / Test Systems", Description = "IT systems and designated test machines", DelayHours = 0, MinSuccess = 1, MinSamples = 1, ObservationHours = 24 },
            new DeploymentRing { Name = "Ring 1 – Pilot Users", Description = "Selected pilot users", DelayHours = 24, MinSuccess = 2, MinSamples = 2, ObservationHours = 24 },
            new DeploymentRing { Name = "Ring 2 – Standard Workstations", Description = "General production workstations", DelayHours = 72, MinSuccess = 3, MinSamples = 3, ObservationHours = 24 },
            new DeploymentRing { Name = "Ring 3 – Critical Systems", Description = "Business-critical workstations and servers", DelayHours = 24 * 7 },
        },
    };
}

public sealed class ComplianceException
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    /// <summary>null = applies to every Compliance Policy.</summary>
    public string? PolicyId { get; set; }
    public ExceptionScope Scope { get; set; }
    public string? EndpointId { get; set; }
    public string? EndpointName { get; set; }
    public string? AppKey { get; set; }
    public string? AppName { get; set; }
    public string? Version { get; set; }
    public string? FolderId { get; set; }
    public string? FolderName { get; set; }
    public string Reason { get; set; } = "";
    public string By { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool Indefinite { get; set; }
    public string? Ticket { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
    /// <summary>Set once the server has noticed the expiry (and reassessed).</summary>
    public bool ExpiryProcessed { get; set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt == null && (Indefinite || ExpiresAt == null || ExpiresAt > now);

    [JsonIgnore]
    public string Describe => Scope switch
    {
        ExceptionScope.Endpoint => $"Computer {EndpointName}",
        ExceptionScope.Application => $"{AppName ?? AppKey}{(EndpointName != null ? $" on {EndpointName}" : "")}",
        ExceptionScope.ApplicationVersion => $"{AppName ?? AppKey} {Version}{(EndpointName != null ? $" on {EndpointName}" : "")}",
        _ => $"Folder {FolderName}",
    };
}

public sealed class PolicyRevision
{
    public string PolicyId { get; set; } = "";
    public int Revision { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string By { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Json { get; set; } = "";
}

public sealed class EmergencySuspension
{
    public string Id { get; set; } = "SUS-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    public SuspensionScope Scope { get; set; }
    /// <summary>Compliance Policy, Operating Policy or folder id (or the compliance policy of a ring).</summary>
    public string? TargetId { get; set; }
    public string? TargetName { get; set; }
    public string? RingId { get; set; }
    public string? AppKey { get; set; }
    public string? Version { get; set; }
    public string By { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string Reason { get; set; } = "";
    public string? Incident { get; set; }
    public DateTimeOffset? ReviewAt { get; set; }
    public bool ReviewNotified { get; set; }
    public SuspensionState State { get; set; } = SuspensionState.Active;
    public DateTimeOffset? ResumedAt { get; set; }
    public string? ResumedBy { get; set; }
    public string? ResumeNote { get; set; }

    [JsonIgnore] public bool IsActive => State == SuspensionState.Active;

    [JsonIgnore]
    public string Describe => Scope switch
    {
        SuspensionScope.Estate => "Entire managed estate",
        SuspensionScope.Windows => "All Windows computers",
        SuspensionScope.Linux => "All Linux computers",
        SuspensionScope.CompliancePolicy => $"Compliance Policy \"{TargetName}\"",
        SuspensionScope.OperatingPolicy => $"Operating Policy \"{TargetName}\"",
        SuspensionScope.Folder => $"Folder \"{TargetName}\"",
        SuspensionScope.Ring => $"Ring \"{TargetName}\"",
        SuspensionScope.Application => $"Application {TargetName ?? AppKey}",
        _ => $"Application {TargetName ?? AppKey} version {Version}",
    };
}

public sealed class RolloutOutcome
{
    public string EndpointId { get; set; } = "";
    public string EndpointName { get; set; } = "";
    public bool Linux { get; set; }
    public string RingId { get; set; } = "";
    public OutcomeState State { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? ActionId { get; set; }
    public string? Message { get; set; }
    public bool Verified { get; set; }
    public string? VerifiedVersion { get; set; }
    public List<string> Blocked { get; set; } = new();
}

public sealed class RingProgress
{
    public string RingId { get; set; } = "";
    public RingStageState State { get; set; }
    public DateTimeOffset? EligibleAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>When the ring met its success criteria (observation starts here).</summary>
    public DateTimeOffset? CriteriaMetAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? PromotedAt { get; set; }
    public string? PromotedBy { get; set; }
    public string? Note { get; set; }
}

/// <summary>One application version being deployed through a Compliance Policy's rings (tracked separately per app, version and platform).</summary>
public sealed class Rollout
{
    public string Id { get; set; } = "RO-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
    public string PolicyId { get; set; } = "";
    public bool Linux { get; set; }
    /// <summary>winget, Chocolatey, or the Linux distribution (e.g. "Ubuntu 24.04 LTS") the version applies to.</summary>
    public string Provider { get; set; } = "";
    public string AppKey { get; set; } = "";
    public string AppId { get; set; } = "";
    public string AppName { get; set; } = "";
    public PackageSource Source { get; set; }
    public string TargetVersion { get; set; } = "";
    public DateTimeOffset DiscoveredAt { get; set; } = DateTimeOffset.Now;
    public RolloutState State { get; set; } = RolloutState.Discovered;
    public string? StateNote { get; set; }
    public bool ApprovalRequired { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public bool Paused { get; set; }
    public DateTimeOffset? PausedAt { get; set; }
    public string? PauseReason { get; set; }
    public string? PausedBy { get; set; }
    public bool PauseAutomatic { get; set; }
    public bool ResumeNeedsApproval { get; set; }
    public List<RingProgress> Rings { get; set; } = new();
    public List<RolloutOutcome> Outcomes { get; set; } = new();
    public string? SupersededBy { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    [JsonIgnore] public bool IsClosed => State is RolloutState.Completed or RolloutState.Cancelled or RolloutState.Superseded;
    [JsonIgnore] public int Succeeded => Outcomes.Count(o => o.State == OutcomeState.Succeeded);
    [JsonIgnore] public int FailedCount => Outcomes.Count(o => o.State == OutcomeState.Failed);
    [JsonIgnore] public int Completed => Succeeded + FailedCount;
    [JsonIgnore] public double FailurePercent => Completed == 0 ? 0 : FailedCount * 100.0 / Completed;
}

/// <summary>When an outstanding requirement was first seen on an endpoint (kept when newer versions supersede it, so deadlines never reset).</summary>
public sealed class Detection
{
    public string Key { get; set; } = "";
    public string? Version { get; set; }
    public DateTimeOffset FirstDetected { get; set; }
    public DateTimeOffset LastSeen { get; set; }
}

public sealed class AppAssessment
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Requirement { get; set; } = "";
    public string? Installed { get; set; }
    public string? Target { get; set; }
    public UpdateCategory Category { get; set; }
    public DateTimeOffset? DetectedAt { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public ComplianceStatus Status { get; set; }
    public string Explanation { get; set; } = "";
    public string? ExceptionId { get; set; }
    public string? RolloutId { get; set; }
    public RolloutState? Rollout { get; set; }
    public bool Failed { get; set; }
    public string? FailureReason { get; set; }
    public bool AuditOnlyRule { get; set; }
    public bool Remove { get; set; }
}

public sealed class EndpointAssessment
{
    public string EndpointId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Linux { get; set; }
    public string? Os { get; set; }
    public string? OperatingPolicyId { get; set; }
    public string? OperatingPolicyName { get; set; }
    public string? PlacementId { get; set; }
    public string CompliancePolicyId { get; set; } = "";
    public ComplianceStatus Status { get; set; }
    public string Reason { get; set; } = "";
    public List<AppAssessment> Apps { get; set; } = new();
    public string? RingId { get; set; }
    public string? RingName { get; set; }
    public string? RingSource { get; set; }
    public DateTimeOffset? LastCheckIn { get; set; }
    public DateTimeOffset? LastInventory { get; set; }
    public DateTimeOffset AssessedAt { get; set; }
    public bool PendingRestart { get; set; }
    public bool Online { get; set; }
    public bool Updating { get; set; }
    public int Overdue => Apps.Count(a => a.Status == ComplianceStatus.NonCompliant);
    public int Outstanding => Apps.Count(a => a.Status is ComplianceStatus.Pending or ComplianceStatus.NonCompliant);
}

public sealed class PolicyAssessment
{
    public string PolicyId { get; set; } = "";
    public int Revision { get; set; }
    public DateTimeOffset At { get; set; }
    public bool Simulated { get; set; }
    public ComplianceStatus Status { get; set; }
    public List<EndpointAssessment> Endpoints { get; set; } = new();
    public int Total => Endpoints.Count;
    public int Compliant => Endpoints.Count(e => e.Status == ComplianceStatus.Compliant);
    public int NonCompliant => Endpoints.Count(e => e.Status == ComplianceStatus.NonCompliant);
    public int Pending => Endpoints.Count(e => e.Status == ComplianceStatus.Pending);
    public int Unknown => Endpoints.Count(e => e.Status == ComplianceStatus.Unknown);
    public int Exempt => Endpoints.Count(e => e.Status == ComplianceStatus.Exempt);
    public int NotEvaluated => Endpoints.Count(e => e.Status == ComplianceStatus.NotEvaluated);
    /// <summary>Compliant ÷ (all in-scope endpoints except exempt ones). Unknown and not-evaluated endpoints stay in the denominator.</summary>
    public double? Percent => Total - Exempt <= 0 ? null : Compliant * 100.0 / (Total - Exempt);
    /// <summary>Endpoints with current evidence ÷ all in-scope endpoints.</summary>
    public double? Coverage => Total == 0 ? null : (Total - Unknown - NotEvaluated) * 100.0 / Total;
}

public sealed class HistoryPoint
{
    public string PolicyId { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public int Revision { get; set; }
    public ComplianceStatus Status { get; set; }
    public int Total { get; set; }
    public int Compliant { get; set; }
    public int NonCompliant { get; set; }
    public int Pending { get; set; }
    public int Unknown { get; set; }
    public int Exempt { get; set; }
    public int NotEvaluated { get; set; }
    public double? Percent { get; set; }
    public double? Coverage { get; set; }
    public EnforcementMode Mode { get; set; }
}

/// <summary>What the server last told a Windows agent about deployment restrictions, and what the agent confirmed.</summary>
public sealed class RestrictionAck
{
    public string ClientId { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset? SentAt { get; set; }
    public string? AckVersion { get; set; }
    public DateTimeOffset? AckAt { get; set; }
    public bool Capable { get; set; }
}

public sealed class SimulationRecord
{
    public string? PolicyId { get; set; }
    public string PolicyName { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string By { get; set; } = "";
    public string Summary { get; set; } = "";
}

/// <summary>A temporary concurrency cap after resuming deployments.</summary>
public sealed class ResumeThrottle
{
    public int MaxConcurrent { get; set; }
    public DateTimeOffset Until { get; set; }
}

/// <summary>Everything the compliance framework persists (ServerData\compliance.json).</summary>
public sealed class ComplianceState
{
    public int SchemaVersion { get; set; } = 1;
    public List<CompliancePolicy> Policies { get; set; } = new();
    public List<ComplianceException> Exceptions { get; set; } = new();
    public List<EmergencySuspension> Suspensions { get; set; } = new();
    public List<Rollout> Rollouts { get; set; } = new();
    public List<Detection> Detections { get; set; } = new();
    public List<PolicyRevision> Revisions { get; set; } = new();
    public List<HistoryPoint> History { get; set; } = new();
    public List<PolicyAssessment> Assessments { get; set; } = new();
    public List<SimulationRecord> Simulations { get; set; } = new();
    public List<RestrictionAck> Acks { get; set; } = new();
    public ResumeThrottle? Throttle { get; set; }
    /// <summary>Names of deleted Compliance Policies, so history stays readable.</summary>
    public Dictionary<string, string> DeletedPolicyNames { get; set; } = new();
}
