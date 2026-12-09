using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

public sealed record DependencyStatus(bool WingetAvailable, string? WingetVersion, bool ChocolateyAvailable, string? ChocolateyVersion);

/// <summary>Checks for winget and Chocolatey and installs them when missing.</summary>
public static class DependencyBootstrapper
{
    public const string DefaultChocolateyInstallScript = "https://community.chocolatey.org/install.ps1";

    public static async Task<DependencyStatus> CheckAsync(CancellationToken ct = default)
    {
        PackageManager.Refresh();
        var wv = await PackageManager.Winget.GetVersionAsync(ct);
        var cv = await PackageManager.Chocolatey.GetVersionAsync(ct);
        return new DependencyStatus(PackageManager.Winget.IsAvailable, wv, PackageManager.Chocolatey.IsAvailable, cv);
    }

    // Registers App Installer if it is present but not registered for this user, otherwise downloads the latest
    // release + dependencies from the official microsoft/winget-cli GitHub releases. When running as SYSTEM
    // (agent) the package is provisioned machine-wide.
    const string WingetScript = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $isSystem = ([Security.Principal.WindowsIdentity]::GetCurrent()).IsSystem
        if (-not $isSystem) {
          try { Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe -ErrorAction Stop; Write-Output 'Registered the existing App Installer package.' } catch { Write-Output "App Installer is not registered yet: $($_.Exception.Message)" }
          Start-Sleep -Seconds 2
          if (Get-Command winget.exe -ErrorAction SilentlyContinue) { Write-Output 'winget is available.'; exit 0 }
        }
        $tmp = Join-Path $env:TEMP ('sc-winget-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $tmp | Out-Null
        $base = 'https://github.com/microsoft/winget-cli/releases/latest/download'
        Write-Output 'Downloading App Installer dependencies…'
        Invoke-WebRequest "$base/DesktopAppInstaller_Dependencies.zip" -OutFile "$tmp\deps.zip" -UseBasicParsing
        Write-Output 'Downloading App Installer (winget)…'
        Invoke-WebRequest "$base/Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle" -OutFile "$tmp\winget.msixbundle" -UseBasicParsing
        Expand-Archive "$tmp\deps.zip" "$tmp\deps" -Force
        $arch = if ([Environment]::Is64BitOperatingSystem) { 'x64' } else { 'x86' }
        $deps = @(Get-ChildItem "$tmp\deps" -Recurse -Include *.appx,*.msix | Where-Object { $_.FullName -match "\\$arch\\" })
        if ($isSystem) {
          Write-Output 'Provisioning App Installer for all users…'
          Add-AppxProvisionedPackage -Online -PackagePath "$tmp\winget.msixbundle" -DependencyPackagePath ($deps | ForEach-Object FullName) -SkipLicense | Out-Null
        } else {
          foreach ($d in $deps) { try { Add-AppxPackage -Path $d.FullName -ErrorAction Stop } catch { Write-Output "Dependency $($d.Name): $($_.Exception.Message)" } }
          Add-AppxPackage -Path "$tmp\winget.msixbundle"
        }
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
        Write-Output 'App Installer (winget) installed.'
        """;

    public static async Task<bool> EnsureWingetAsync(CancellationToken ct = default)
    {
        PackageManager.Winget.Refresh();
        if (PackageManager.Winget.IsAvailable) return true;
        AuditLog.Info("Dependencies", "winget was not found. Installing App Installer (winget)…");
        var r = await ProcessRunner.RunPowerShellAsync(WingetScript, l => AuditLog.Debug("Dependencies", l), TimeSpan.FromMinutes(20), ct);
        PackageManager.Winget.Refresh();
        if (PackageManager.Winget.IsAvailable)
        {
            AuditLog.Success("Dependencies", "winget is installed and ready.");
            return true;
        }
        AuditLog.Error("Dependencies", "winget could not be installed automatically.", r.Error);
        return false;
    }

    /// <summary>Re-installs (as SYSTEM: re-provisions) App Installer and its dependencies even if winget is present.</summary>
    public static async Task<(bool Ok, string Log)> RepairWingetAsync(CancellationToken ct = default)
    {
        AuditLog.Info("Dependencies", "Repairing App Installer (winget)…");
        var log = new System.Text.StringBuilder();
        var r = await ProcessRunner.RunPowerShellAsync(WingetScript, l => { log.AppendLine(l); AuditLog.Debug("Dependencies", l); }, TimeSpan.FromMinutes(20), ct);
        PackageManager.Winget.Refresh();
        return (r.Success && PackageManager.Winget.IsAvailable, (log + r.Error).Trim());
    }

    /// <summary>
    /// Installs the Microsoft Visual C++ 2015–2022 Redistributable (x64/x86/arm64 to match Windows). winget needs it when
    /// it runs as SYSTEM, outside App Installer's package context. Exit codes 0, 1638 (newer present) and 3010 are success.
    /// </summary>
    public static async Task<(bool Ok, string Message)> InstallVcRuntimeAsync(CancellationToken ct = default)
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            _ => "x64",
        };
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            $file = Join-Path $env:TEMP ('vc_redist-' + [guid]::NewGuid().ToString('N') + '.exe')
            Invoke-WebRequest 'https://aka.ms/vs/17/release/vc_redist.{{arch}}.exe' -OutFile $file -UseBasicParsing
            $sig = Get-AuthenticodeSignature $file
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { Remove-Item $file -Force; Write-Output "The download isn't signed by Microsoft ($($sig.Status))."; exit 2 }
            $p = Start-Process $file -ArgumentList '/install','/quiet','/norestart' -Wait -PassThru
            Remove-Item $file -Force -ErrorAction SilentlyContinue
            Write-Output "vc_redist exit code $($p.ExitCode)"
            exit $p.ExitCode
            """;
        AuditLog.Info("Dependencies", $"Installing the Microsoft Visual C++ runtime ({arch})…");
        var r = await ProcessRunner.RunPowerShellAsync(script, l => AuditLog.Debug("Dependencies", l), TimeSpan.FromMinutes(15), ct);
        var ok = r.ExitCode is 0 or 1638 or 3010;
        var msg = ok ? $"Installed the Microsoft Visual C++ runtime ({arch}){(r.ExitCode == 3010 ? "; a restart finishes it" : r.ExitCode == 1638 ? " (a newer version was already there)" : "")}."
                     : $"Couldn't install the Visual C++ runtime: {(r.Output + " " + r.Error).Trim()}";
        if (ok) AuditLog.Success("Dependencies", msg); else AuditLog.Error("Dependencies", msg);
        return (ok, msg);
    }

    /// <summary>Installs Chocolatey. Must run elevated (or as SYSTEM).</summary>
    public static async Task<bool> EnsureChocolateyAsync(string? installScriptUrl = null, CancellationToken ct = default)
    {
        PackageManager.Chocolatey.Refresh();
        if (PackageManager.Chocolatey.IsAvailable) return true;
        if (!SystemInfo.IsElevated)
        {
            AuditLog.Warn("Dependencies", "Installing Chocolatey requires administrator rights.");
            return false;
        }
        var url = string.IsNullOrWhiteSpace(installScriptUrl) ? DefaultChocolateyInstallScript : installScriptUrl!;
        AuditLog.Info("Dependencies", $"Chocolatey was not found. Installing from {url}…");
        var script = $$"""
            Set-ExecutionPolicy Bypass -Scope Process -Force
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
            iex ((New-Object System.Net.WebClient).DownloadString('{{url.Replace("'", "''")}}'))
            """;
        var r = await ProcessRunner.RunPowerShellAsync(script, l => AuditLog.Debug("Dependencies", l), TimeSpan.FromMinutes(20), ct);
        PackageManager.Chocolatey.Refresh();
        if (PackageManager.Chocolatey.IsAvailable)
        {
            AuditLog.Success("Dependencies", "Chocolatey is installed and ready.");
            return true;
        }
        AuditLog.Error("Dependencies", "Chocolatey could not be installed.", r.Error);
        return false;
    }

    /// <summary>Entry point for "--bootstrap" in an elevated helper.</summary>
    public static async Task<int> RunElevatedBootstrapAsync(bool winget, bool choco, string? chocoScript, string? logFile)
    {
        if (logFile != null) AuditLog.AddFileSink(logFile);
        bool ok = true;
        if (winget) ok &= await EnsureWingetAsync();
        if (choco) ok &= await EnsureChocolateyAsync(chocoScript);
        return ok ? 0 : 1;
    }
}
