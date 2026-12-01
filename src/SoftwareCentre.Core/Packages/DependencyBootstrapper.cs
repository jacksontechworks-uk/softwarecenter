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
