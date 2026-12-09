using SoftwareCentre.Core.Packages;

namespace SoftwareCentre.Core.Agent;

/// <summary>Known causes of deployment failures.</summary>
public enum ProblemCode
{
    Unknown,
    VcRuntimeMissing,
    DllInitFailed,
    WingetMissing,
    WingetBroken,
    PackageNotFound,
    NoApplicableInstaller,
    HashMismatch,
    InstallInProgress,
    RestartRequired,
    NetworkUnavailable,
    AccessDenied,
    DiskFull,
    CancelledByUser,
    BlockedByPolicy,
    AppInUse,
    InstallerFailed,
    SourceError,
    TimedOut,
    NotInRepository,
    NoUserSignedIn,
}

/// <summary>What can be done about a problem. Agent fixes need a 1.0.9.1 or later agent.</summary>
public enum FixAction
{
    None,
    Retry,
    InstallVcRuntime,
    RepairWinget,
    ResetWingetSource,
    UseHybridMode,
    UseUserSessionMode,
    RestartComputer,
}

/// <summary>A failure explained: why it happened and what to do.</summary>
public sealed record Diagnosis(ProblemCode Code, string Title, string Why, string WhatToDo, FixAction Fix, bool AutoFix, bool Transient)
{
    /// <summary>One line for notifications and lists.</summary>
    public string Summary => $"{Title}. {Why}";
}

/// <summary>
/// Explains deployment failures from the exit code and output of winget, Chocolatey and the installers they run.
/// Shared by the agent (to decide on automatic fixes) and the server (to explain results from any agent version).
/// </summary>
public static class Troubleshooter
{
    // NTSTATUS / HRESULT values (as the signed exit codes Windows reports).
    public const int StatusDllNotFound = unchecked((int)0xC0000135);
    public const int StatusDllInitFailed = unchecked((int)0xC0000142);
    public const int StatusEntryPointNotFound = unchecked((int)0xC0000139);
    const int WingetNoPackageFound = unchecked((int)0x8A150014);
    const int WingetNoApplicableInstaller = unchecked((int)0x8A150010);
    const int WingetHashMismatch = unchecked((int)0x8A150011);
    const int WingetSourcesInvalid = unchecked((int)0x8A15000B);
    const int WingetSourceDataMissing = unchecked((int)0x8A15000F);
    const int WingetDownloadFailed = unchecked((int)0x8A150008);
    const int AccessDeniedHr = unchecked((int)0x80070005);
    const int DiskFullHr = unchecked((int)0x80070070);
    const int NameNotResolved = unchecked((int)0x80072EE7);
    const int CannotConnect = unchecked((int)0x80072EFD);
    const int ConnectTimeout = unchecked((int)0x80072EE2);

    public static Diagnosis Describe(ProblemCode code) => code switch
    {
        ProblemCode.VcRuntimeMissing => new(code, "Visual C++ runtime missing",
            "winget couldn't start as SYSTEM because the Microsoft Visual C++ runtime isn't installed on this computer. When you run winget yourself it uses App Installer's own copy, which the agent's service can't use, so every winget job from the agent fails on this computer.",
            "Install the Visual C++ 2015–2022 Redistributable. Agents 1.0.9.1 and later do this by themselves and retry; for older agents, update the agent or install vc_redist.x64.exe.",
            FixAction.InstallVcRuntime, true, false),
        ProblemCode.DllInitFailed => new(code, "winget couldn't start in the service session",
            "winget (or the installer) failed to initialise when started by the agent service (0xC0000142). This usually means it needs a user's desktop session.",
            "Switch the computer to Hybrid run mode (tries as SYSTEM, then in the signed-in user's session), or User session mode.",
            FixAction.UseHybridMode, false, false),
        ProblemCode.WingetMissing => new(code, "winget isn't installed",
            "The Windows Package Manager (App Installer) isn't available to the agent.",
            "Repair winget: the agent installs or re-registers App Installer and its dependencies, then retries.",
            FixAction.RepairWinget, true, false),
        ProblemCode.WingetBroken => new(code, "winget isn't working",
            "winget is installed but fails before doing anything (missing dependency or a broken App Installer registration).",
            "Repair winget (re-register App Installer, install the Visual C++ runtime), then retry.",
            FixAction.RepairWinget, true, false),
        ProblemCode.PackageNotFound => new(code, "Package not found",
            "winget couldn't find a package with that Id in its source. The Id may be wrong, the package may have been renamed or removed, or the source data is out of date.",
            "Check the Id in Discover. If it's right, reset the winget source on the computer and retry.",
            FixAction.ResetWingetSource, false, false),
        ProblemCode.NoApplicableInstaller => new(code, "No installer for this computer",
            "The package has no installer for this computer's architecture, Windows version or install scope.",
            "Try a different package or version. Per-user packages may install in User session mode.",
            FixAction.UseHybridMode, false, false),
        ProblemCode.HashMismatch => new(code, "Installer didn't match its expected hash",
            "The downloaded installer is different from the one the package manifest describes. The publisher may have replaced it, or something interfered with the download.",
            "Retry later (manifests are usually fixed within a day). Don't override this check unless you trust the download.",
            FixAction.Retry, false, true),
        ProblemCode.InstallInProgress => new(code, "Another installation is running",
            "Windows Installer is busy with another installation (1618), e.g. Windows Update or another app.",
            "Retry in a few minutes.",
            FixAction.Retry, false, true),
        ProblemCode.RestartRequired => new(code, "Restart needed first",
            "The installer needs the computer to restart before it can install (a previous install or update is waiting).",
            "Restart the computer, then retry.",
            FixAction.RestartComputer, false, true),
        ProblemCode.NetworkUnavailable => new(code, "No connection to the download",
            "The installer couldn't be downloaded: no internet access, a DNS failure, a proxy or firewall, or the publisher's site is down.",
            "Check the computer's internet access (and proxy), or turn on the server repository / update cache so it downloads from the server. Retry afterwards.",
            FixAction.Retry, false, true),
        ProblemCode.AccessDenied => new(code, "Access denied",
            "The installer wasn't allowed to change something (a file, a registry key, or a policy such as AppLocker or antivirus blocked it).",
            "Check antivirus or application control logs on the computer. Per-user installs may work in User session mode.",
            FixAction.UseHybridMode, false, false),
        ProblemCode.DiskFull => new(code, "Disk full",
            "There isn't enough free space on the computer to download or install the package.",
            "Free up disk space, then retry.",
            FixAction.Retry, false, false),
        ProblemCode.CancelledByUser => new(code, "Cancelled",
            "The installation was cancelled (by a user, or the installer showed a prompt that nobody answered).",
            "Retry. If the installer needs to show something to the user, use Hybrid or User session mode.",
            FixAction.UseHybridMode, false, true),
        ProblemCode.BlockedByPolicy => new(code, "Blocked by a Windows policy",
            "A Group Policy or Intune setting blocks this installation (or blocks winget).",
            "Check the computer's Group Policy / Intune settings for App Installer and Windows Installer.",
            FixAction.None, false, false),
        ProblemCode.AppInUse => new(code, "The app was in use",
            "The app (or a file it uses) was open, so the installer couldn't replace it.",
            "Retry when the app is closed, or set the policy to ask users to close apps before updates.",
            FixAction.Retry, false, true),
        ProblemCode.InstallerFailed => new(code, "The installer failed",
            "The package's own installer reported a general failure (for MSI installers, 1603). Common causes: a newer version already installed, a pending restart, or a damaged previous install.",
            "Retry once. If it fails again, look at the installer's log on the computer or install it manually to see the error.",
            FixAction.Retry, false, false),
        ProblemCode.SourceError => new(code, "winget source problem",
            "winget's package source couldn't be read or updated on this computer.",
            "Reset the winget source on the computer, then retry.",
            FixAction.ResetWingetSource, true, false),
        ProblemCode.TimedOut => new(code, "Timed out",
            "The installation didn't finish in time; the installer may be waiting for input that can't be shown.",
            "Retry. If it happens again, the installer may need the user's session (Hybrid or User session mode).",
            FixAction.UseHybridMode, false, true),
        ProblemCode.NotInRepository => new(code, "Not in the server repository",
            "The package isn't in the server's repository and internet installs are turned off for this computer.",
            "Add the package to the repository (or sync it), or allow internet fallback in Agent settings.",
            FixAction.None, false, false),
        ProblemCode.NoUserSignedIn => new(code, "Nobody signed in",
            "The computer is in User session mode, so installs need a signed-in user, and nobody was signed in.",
            "Wait until someone signs in (it retries automatically), or switch to Hybrid or System mode.",
            FixAction.UseHybridMode, false, true),
        _ => new(code, "Unrecognised failure",
            "The installer or package manager failed with an error Software Centre doesn't recognise.",
            "Retry once. If it fails again, check the full message and the Activity log on the computer.",
            FixAction.Retry, false, false),
    };

    /// <summary>Works out why a job failed. Never null: unknown failures get <see cref="ProblemCode.Unknown"/>.</summary>
    public static Diagnosis Diagnose(PackageSource source, int exitCode, string? message)
    {
        var m = message ?? "";
        bool Has(string text) => m.Contains(text, StringComparison.OrdinalIgnoreCase);
        // Codes are reported as signed ints, or appear in the message as 0x… text (e.g. "winget exited with 0xC0000135").
        bool Code(int code) => exitCode == code || Has($"0x{code:X8}");

        if (Code(StatusDllNotFound) || Has("-1073741515") || Has("vcruntime140") || Has("msvcp140")) return Describe(ProblemCode.VcRuntimeMissing);
        if (Code(StatusDllInitFailed) || Has("-1073741502")) return Describe(ProblemCode.DllInitFailed);
        if (Code(StatusEntryPointNotFound)) return Describe(ProblemCode.WingetBroken);
        if (Has("in User session mode") && Has("nobody")) return Describe(ProblemCode.NoUserSignedIn);
        if (Has("winget is not installed") || Has("winget isn't installed")) return Describe(ProblemCode.WingetMissing);
        if (Has("not in the server's repository") && Has("internet installs are disabled")) return Describe(ProblemCode.NotInRepository);
        if (Code(WingetNoPackageFound) || Has("No package found")) return Describe(ProblemCode.PackageNotFound);
        if (Code(WingetNoApplicableInstaller) || Has("No applicable installer") || Has("No installer is available")) return Describe(ProblemCode.NoApplicableInstaller);
        if (Code(WingetHashMismatch) || Has("hash does not match") || Has("hash mismatch")) return Describe(ProblemCode.HashMismatch);
        if (Code(WingetSourcesInvalid) || Code(WingetSourceDataMissing) || Has("Failed when opening source") || Has("source reset")) return Describe(ProblemCode.SourceError);
        if (exitCode == 1618 || Has("another installation is already in progress") || Has("Another installation is in progress")) return Describe(ProblemCode.InstallInProgress);
        if (Has("restart") && (Has("required to install") || Has("before installing") || Has("pending restart") || Has("reboot is required to install"))) return Describe(ProblemCode.RestartRequired);
        if (Code(NameNotResolved) || Code(CannotConnect) || Code(ConnectTimeout) || Code(WingetDownloadFailed) || Has("No network") || Has("download failed") || Has("could not resolve") || Has("No such host"))
            return Describe(ProblemCode.NetworkUnavailable);
        if (Code(DiskFull) || Code(DiskFullHr) || Has("not enough space") || Has("disk is full") || Has("disk full")) return Describe(ProblemCode.DiskFull);
        if (Code(AccessDeniedHr) || Has("Access is denied") || Has("access denied")) return Describe(ProblemCode.AccessDenied);
        if (exitCode is 1602 or 1223 || Has("cancelled by the user") || Has("canceled by the user")) return Describe(ProblemCode.CancelledByUser);
        if (exitCode == 1625 || Has("blocked by policy") || Has("prohibited by system policy")) return Describe(ProblemCode.BlockedByPolicy);
        if (Has("in use") && (Has("application") || Has("file") || Has("package"))) return Describe(ProblemCode.AppInUse);
        if (Has("Timed out")) return Describe(ProblemCode.TimedOut);
        if (exitCode == 1603 || Has("Installer failed") || Has("installer failed")) return Describe(ProblemCode.InstallerFailed);
        return Describe(ProblemCode.Unknown);
    }

    const int DiskFull = 112;

    /// <summary>Problems that stop every winget job on the computer (worth fixing before anything else).</summary>
    public static bool BlocksEverything(ProblemCode c) => c is ProblemCode.VcRuntimeMissing or ProblemCode.WingetMissing or ProblemCode.WingetBroken or ProblemCode.DllInitFailed;

    /// <summary>Problems that may go away when the job runs in the signed-in user's session.</summary>
    public static bool UserSessionMayHelp(ProblemCode c) =>
        c is ProblemCode.DllInitFailed or ProblemCode.VcRuntimeMissing or ProblemCode.NoApplicableInstaller or ProblemCode.AccessDenied or ProblemCode.CancelledByUser or ProblemCode.TimedOut;

    public static string FixText(FixAction f) => f switch
    {
        FixAction.Retry => "Retry",
        FixAction.InstallVcRuntime => "Install the Visual C++ runtime and retry",
        FixAction.RepairWinget => "Repair winget and retry",
        FixAction.ResetWingetSource => "Reset the winget source and retry",
        FixAction.UseHybridMode => "Switch to Hybrid run mode and retry",
        FixAction.UseUserSessionMode => "Switch to User session run mode and retry",
        FixAction.RestartComputer => "Restart the computer",
        _ => "",
    };
}
