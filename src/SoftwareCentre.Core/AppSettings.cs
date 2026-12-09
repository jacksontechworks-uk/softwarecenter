using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core;

/// <summary>Per-user UI settings (%LocalAppData%\SoftwareCentre\settings.json).</summary>
public sealed class AppSettings
{
    public InstallScope DefaultScope { get; set; } = InstallScope.User;
    public bool SearchWinget { get; set; } = true;
    public bool SearchChocolatey { get; set; } = true;
    public string? ChocolateySource { get; set; }
    public string? ChocolateyInstallScript { get; set; }
    public bool ShowDebugOutput { get; set; } = true;
    public bool CheckDependenciesOnStart { get; set; } = true;
    public string? LastServerUrl { get; set; }

    /// <summary>Client/server is the default. Standalone must be chosen explicitly in first-run setup.</summary>
    public bool StandaloneMode { get; set; }
    public bool CheckForAppUpdates { get; set; } = true;
    /// <summary>Dark colour scheme for the console and self-service windows.</summary>
    public bool DarkMode { get; set; }
    public bool IncludePreReleases { get; set; }
    /// <summary>The GitHub repository updates come from (renamed to "softwarecentre" in December 2026; the old name is mapped).</summary>
    public string UpdateRepository
    {
        get => _updateRepository;
        set => _updateRepository = string.Equals(value?.Trim(), "jacksontechworks-uk/softwarecenter", StringComparison.OrdinalIgnoreCase) ? "jacksontechworks-uk/softwarecentre" : value?.Trim() ?? "";
    }
    string _updateRepository = "jacksontechworks-uk/softwarecentre";
    public string? SkippedVersion { get; set; }
    /// <summary>Optional NVD API key (raises the CVE lookup rate limit).</summary>
    public string? NvdApiKey { get; set; }
    /// <summary>Policies page: height of the Compliance Policies section (the splitter position).</summary>
    public double PolicyNavComplianceHeight { get; set; } = 240;
    public bool PolicyNavOperatingCollapsed { get; set; }
    public bool PolicyNavComplianceCollapsed { get; set; }

    static string FilePath => Path.Combine(AppPaths.UserData, "settings.json");

    static AppSettings? _current;
    public static AppSettings Current => _current ??= Json.ReadFile<AppSettings>(FilePath) ?? new AppSettings();

    public void Save()
    {
        Json.WriteFile(FilePath, this);
        Apply();
    }

    public void Apply()
    {
        ChocolateyProvider.CustomSource = string.IsNullOrWhiteSpace(ChocolateySource) ? null : ChocolateySource;
    }
}
