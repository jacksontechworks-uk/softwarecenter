using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

public sealed class WingetProvider : IPackageProvider
{
    const string Common = "--accept-source-agreements --disable-interactivity";

    // Well-known winget (APPINSTALLER_CLI_ERROR_*) HRESULTs.
    const int NoPackageFound = unchecked((int)0x8A150014);
    const int NoApplicableUpdate = unchecked((int)0x8A15002B);
    const int AlreadyInstalled = unchecked((int)0x8A150061);
    const int NoApplicableInstaller = unchecked((int)0x8A150010);
    const int UpdateNotApplicable = unchecked((int)0x8A15010C);

    string? _path;
    bool _resolved;

    public PackageSource Source => PackageSource.Winget;
    public string DisplayName => "Windows Package Manager (winget)";

    public string? ExecutablePath
    {
        get
        {
            if (!_resolved) { _path = Resolve(); _resolved = true; }
            return _path;
        }
    }

    public bool IsAvailable => ExecutablePath != null;
    public void Refresh() => _resolved = false;

    static string? Resolve()
    {
        // 1. Per-user App Execution Alias (normal interactive sessions).
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
        if (!SystemInfo.IsSystemAccount && File.Exists(alias)) return alias;

        // 2. PATH.
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "winget.exe");
                if (File.Exists(p) && !(SystemInfo.IsSystemAccount && p.Contains(@"\WindowsApps\winget.exe", StringComparison.OrdinalIgnoreCase) && p.Contains("AppData")))
                    return p;
            }
            catch { }
        }

        // 3. The App Installer package folder (needed when running as SYSTEM, e.g. the agent service).
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            var arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
            var best = Directory.GetDirectories(root, $"Microsoft.DesktopAppInstaller_*_{arch}__8wekyb3d8bbwe")
                .Select(d => new { Dir = d, Ver = ParseVersion(Path.GetFileName(d)) })
                .OrderByDescending(x => x.Ver)
                .Select(x => Path.Combine(x.Dir, "winget.exe"))
                .FirstOrDefault(File.Exists);
            if (best != null) return best;
        }
        catch { /* WindowsApps is not listable for standard users */ }

        return File.Exists(alias) ? alias : null;
    }

    static Version ParseVersion(string folder)
    {
        var parts = folder.Split('_');
        return parts.Length > 1 && Version.TryParse(parts[1], out var v) ? v : new Version(0, 0);
    }

    async Task<ProcessResult> Run(string args, Action<string>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var exe = ExecutablePath ?? throw new InvalidOperationException("winget is not installed.");
        return await ProcessRunner.RunAsync(exe, args, onLine, timeout ?? TimeSpan.FromMinutes(5), ct);
    }

    public async Task<string?> GetVersionAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return null;
        var r = await Run("--version", timeout: TimeSpan.FromSeconds(30), ct: ct);
        return r.Success ? r.Output.Trim() : null;
    }

    public async Task<IReadOnlyList<PackageInfo>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(query)) return Array.Empty<PackageInfo>();
        var r = await Run($"search --query {ProcessRunner.Quote(query)} --source winget --count 60 {Common}", ct: ct);
        var t = WingetTableParser.Parse(r.Output);
        int name = t.IndexOf("Name", 0), id = t.IndexOf("Id", 1), ver = t.IndexOf("Version", 2);
        return t.Rows.Where(row => ValidId(Cell(row, id))).Select(row => new PackageInfo
        {
            Source = PackageSource.Winget,
            Name = Cell(row, name),
            Id = Cell(row, id),
            Version = Cell(row, ver),
        }).ToList();
    }

    public async Task<IReadOnlyList<PackageInfo>> ListInstalledAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return Array.Empty<PackageInfo>();
        var r = await Run($"list {Common}", ct: ct);
        var t = WingetTableParser.Parse(r.Output);
        int name = t.IndexOf("Name", 0), id = t.IndexOf("Id", 1), ver = t.IndexOf("Version", 2);
        int avail = t.Headers.FindIndex(h => h.Equals("Available", StringComparison.OrdinalIgnoreCase));
        var full = t.Rows.Any(row => IsTruncated(Cell(row, id))) ? await ExportedIdsAsync(ct) : null;
        return t.Rows.Where(row => Cell(row, id).Length > 0).Select(row => new PackageInfo
        {
            Source = PackageSource.Winget,
            Name = Cell(row, name),
            Id = Resolve(Cell(row, id), full),
            Version = Cell(row, ver),
            AvailableVersion = avail >= 0 ? NullIfEmpty(Cell(row, avail)) : null,
            IsInstalled = true,
        }).ToList();
    }

    public async Task<IReadOnlyList<PackageInfo>> ListUpgradesAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return Array.Empty<PackageInfo>();
        var r = await Run($"upgrade {Common}", ct: ct);
        var t = WingetTableParser.Parse(r.Output);
        int name = t.IndexOf("Name", 0), id = t.IndexOf("Id", 1), ver = t.IndexOf("Version", 2), avail = t.IndexOf("Available", 3);
        var full = t.Rows.Any(row => IsTruncated(Cell(row, id))) ? await ExportedIdsAsync(ct) : null;
        return t.Rows.Where(row => ValidId(Cell(row, id)) && Cell(row, avail).Length > 0).Select(row => new PackageInfo
        {
            Source = PackageSource.Winget,
            Name = Cell(row, name),
            Id = Resolve(Cell(row, id), full),
            Version = Cell(row, ver),
            AvailableVersion = Cell(row, avail),
            IsInstalled = true,
        }).ToList();
    }

    public bool RequiresElevation(PackageJob job) => job.Scope == InstallScope.Machine && !SystemInfo.IsElevated;

    public async Task<OperationResult> ExecuteAsync(PackageJob job, Action<string>? onLine, CancellationToken ct = default)
    {
        if (!IsAvailable) return new OperationResult(false, -1, "winget is not installed on this system.");
        // A search result whose Id winget truncated ("Vendor.LongNa…") is matched by prefix instead of exactly.
        var exact = IsTruncated(job.Id) ? "" : " --exact";
        var id = ProcessRunner.Quote(job.Id.TrimEnd('\u2026', '.'));
        var scope = job.Scope == InstallScope.Machine ? "machine" : "user";
        var version = string.IsNullOrWhiteSpace(job.Version) ? "" : $" --version {ProcessRunner.Quote(job.Version)}";
        string args = job.Action switch
        {
            PackageAction.Install => $"install --id {id}{exact} --source winget --scope {scope} --silent --accept-package-agreements {Common}{version}",
            PackageAction.Upgrade => $"upgrade --id {id}{exact} --silent --accept-package-agreements {Common}{version}",
            PackageAction.Uninstall => $"uninstall --id {id}{exact} --silent {Common}",
            _ => throw new ArgumentOutOfRangeException(),
        };

        var r = await Run(args, onLine, TimeSpan.FromMinutes(60), ct);

        // Some packages only ship a machine (or only a user) installer. Retry once without forcing scope.
        if (job.Action == PackageAction.Install && r.ExitCode == NoApplicableInstaller)
        {
            onLine?.Invoke($"No {scope}-scope installer is published for {job.Id}; retrying with the package's default scope.");
            r = await Run($"install --id {id}{exact} --source winget --silent --accept-package-agreements {Common}{version}", onLine, TimeSpan.FromMinutes(60), ct);
        }

        return Interpret(job, r);
    }

    /// <summary>Installs from a local manifest file (server repository). Requires the LocalManifestFiles admin setting.</summary>
    public async Task<OperationResult> InstallManifestAsync(PackageJob job, string manifestPath, Action<string>? onLine, CancellationToken ct = default)
    {
        if (!IsAvailable) return new OperationResult(false, -1, "winget is not installed on this system.");
        var r = await Run($"install --manifest {ProcessRunner.Quote(manifestPath)} --silent --accept-package-agreements {Common}", onLine, TimeSpan.FromMinutes(60), ct);
        return Interpret(job, r);
    }

    public async Task<bool> EnableLocalManifestsAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return false;
        var r = await Run("settings --enable LocalManifestFiles", timeout: TimeSpan.FromMinutes(1), ct: ct);
        return r.Success;
    }

    static OperationResult Interpret(PackageJob job, ProcessResult r)
    {
        if (r.TimedOut) return new OperationResult(false, -1, "Timed out waiting for winget.");
        switch (r.ExitCode)
        {
            case 0: return new OperationResult(true, 0, "Completed successfully.");
            case 3010:
            case 1641: return new OperationResult(true, r.ExitCode, "Completed. A restart is required to finish.", RebootRequired: true);
            case AlreadyInstalled: return new OperationResult(true, r.ExitCode, "Already installed.", AlreadyInstalled: true);
            case NoApplicableUpdate:
            case UpdateNotApplicable:
                return new OperationResult(job.Action == PackageAction.Upgrade, r.ExitCode, "No applicable update found (already up to date).");
            case NoPackageFound: return new OperationResult(false, r.ExitCode, "No package found matching that Id in the winget source.");
            case NoApplicableInstaller: return new OperationResult(false, r.ExitCode, "No installer is available for this system/scope.");
        }
        var lastLine = r.Output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? r.Error.Trim();
        return new OperationResult(false, r.ExitCode, $"winget exited with 0x{r.ExitCode:X8}. {lastLine}".Trim());
    }

    static bool IsTruncated(string id) => id.EndsWith('\u2026');

    static string Resolve(string id, IReadOnlyList<string>? full)
    {
        if (!IsTruncated(id) || full == null) return id;
        var prefix = id.TrimEnd('\u2026');
        var matches = full.Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : id;
    }

    /// <summary>winget truncates long Ids in its tables when output is redirected; "winget export" has the full Ids.</summary>
    async Task<IReadOnlyList<string>> ExportedIdsAsync(CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"sc-winget-export-{Guid.NewGuid():N}.json");
        try
        {
            await Run($"export -o {ProcessRunner.Quote(file)} --include-versions {Common}", timeout: TimeSpan.FromMinutes(3), ct: ct);
            if (!File.Exists(file)) return Array.Empty<string>();
            using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(file, ct));
            var ids = new List<string>();
            foreach (var src in doc.RootElement.GetProperty("Sources").EnumerateArray())
                foreach (var pkg in src.GetProperty("Packages").EnumerateArray())
                    if (pkg.TryGetProperty("PackageIdentifier", out var pid) && pid.GetString() is { } v) ids.Add(v);
            return ids;
        }
        catch { return Array.Empty<string>(); }
        finally { try { File.Delete(file); } catch { } }
    }

    static string Cell(string[] row, int i) => i >= 0 && i < row.Length ? row[i] : "";
    static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    static bool ValidId(string id) => id.Length > 0 && !id.Contains(' ');
}
