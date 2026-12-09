namespace SoftwareCentre.Core.Packages;

/// <summary>Linux = a distro package (apt/dnf/zypper) managed over SSH by a Linux policy.</summary>
public enum PackageSource { Winget, Chocolatey, Linux }
public enum InstallScope { User, Machine }
public enum PackageAction { Install, Upgrade, Uninstall }

public sealed class PackageInfo
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Version { get; set; }
    public string? AvailableVersion { get; set; }
    public string? Publisher { get; set; }
    public bool IsManaged { get; set; }
    public InstallScope? ManagedScope { get; set; }
    public bool IsInstalled { get; set; }

    public string Key => MakeKey(Source, Id);
    public string SourceLabel => Source == PackageSource.Winget ? "winget" : "choco";
    public bool HasUpdate => !string.IsNullOrWhiteSpace(AvailableVersion);
    public bool IsArpOnly => Id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase) || Id.StartsWith("MSIX\\", StringComparison.OrdinalIgnoreCase);

    public static string MakeKey(PackageSource source, string id) => $"{source}:{id}".ToLowerInvariant();
}

public sealed record OperationResult(bool Success, int ExitCode, string Message, bool RebootRequired = false, bool AlreadyInstalled = false);

/// <summary>A unit of work: install / upgrade / uninstall one package.</summary>
public sealed class PackageJob
{
    public PackageAction Action { get; set; }
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public InstallScope Scope { get; set; } = InstallScope.User;
    public string? Version { get; set; }
    /// <summary>Allow installing an older version over a newer one (rollback).</summary>
    public bool AllowDowngrade { get; set; }
    /// <summary>Chocolatey: install from this source (e.g. a folder holding a cached .nupkg) instead of the configured one.</summary>
    public string? SourceOverride { get; set; }
    public string Origin { get; set; } = "Software Centre";

    public string Describe() => $"{Action} {(string.IsNullOrEmpty(Name) ? Id : Name)} ({Source}, {Scope})";
}

public sealed class JobResult
{
    public PackageJob Job { get; set; } = new();
    public bool Success { get; set; }
    public int ExitCode { get; set; }
    public string Message { get; set; } = "";
    public bool RebootRequired { get; set; }
    /// <summary>Why it failed (a ProblemCode name), what was done about it, and how it ran ("System" / "UserSession").</summary>
    public string? Cause { get; set; }
    public string? Remediation { get; set; }
    public string? RanAs { get; set; }
}

public interface IPackageProvider
{
    PackageSource Source { get; }
    string DisplayName { get; }
    string? ExecutablePath { get; }
    bool IsAvailable { get; }
    void Refresh();
    Task<string?> GetVersionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PackageInfo>> SearchAsync(string query, CancellationToken ct = default);
    Task<IReadOnlyList<PackageInfo>> ListInstalledAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PackageInfo>> ListUpgradesAsync(CancellationToken ct = default);
    Task<OperationResult> ExecuteAsync(PackageJob job, Action<string>? onLine, CancellationToken ct = default);
    bool RequiresElevation(PackageJob job);
    /// <summary>Why the last search returned nothing because of a problem (null when it worked or genuinely found nothing).</summary>
    string? LastError { get; }
}
