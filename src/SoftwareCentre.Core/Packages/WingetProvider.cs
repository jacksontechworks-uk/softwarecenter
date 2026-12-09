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

    /// <summary>Re-registers App Installer and refreshes the winget source (fixes most "0 results" situations).</summary>
    public async Task<string> RepairAsync(CancellationToken ct = default)
    {
        var log = new System.Text.StringBuilder();
        if (!IsAvailable)
        {
            await DependencyBootstrapper.EnsureWingetAsync(ct);
            Refresh();
        }
        if (!IsAvailable) return "winget is still not available.";
        var u = await Run("source update", timeout: TimeSpan.FromMinutes(5), ct: ct);
        log.AppendLine(Tail(u));
        if (!u.Success)
        {
            var reset = await Run("source reset --force", timeout: TimeSpan.FromMinutes(5), ct: ct);
            log.AppendLine(Tail(reset));
            u = await Run("source update", timeout: TimeSpan.FromMinutes(5), ct: ct);
            log.AppendLine(Tail(u));
        }
        var test = await SearchAsync("Notepad++", ct);
        return test.Count > 0 ? $"winget is working ({test.Count} results for a test search)." : (LastError ?? "winget still returns no results.") + " " + log.ToString().Trim();
    }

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

    public string? LastError { get; private set; }

    const int InvalidArguments = unchecked((int)0x8A150002);

    static bool NoMatches(ProcessResult r) =>
        r.ExitCode == NoPackageFound || r.Output.Contains("No package found", StringComparison.OrdinalIgnoreCase);

    static string Tail(ProcessResult r)
    {
        var lines = (r.Output + "\n" + r.Error).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 1 && l != "-" && l != "\\" && l != "|" && l != "/").ToList();
        return string.Join(" ", lines.TakeLast(3));
    }

    public async Task<IReadOnlyList<PackageInfo>> SearchAsync(string query, CancellationToken ct = default)
    {
        LastError = null;
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<PackageInfo>();
        if (!IsAvailable) Refresh(); // winget may have been installed since start-up
        if (!IsAvailable)
        {
            LastError = $"winget isn't available for {SystemInfo.CurrentUser}. It may not be installed, or App Installer isn't registered for this account (common on Windows Server and for the built-in Administrator).";
            return Array.Empty<PackageInfo>();
        }

        var args = $"search --query {ProcessRunner.Quote(query)} --source winget --count 60 {Common}";
        var r = await Run(args, ct: ct);
        var t = WingetTableParser.Parse(r.Output);

        if (t.Headers.Count == 0 && !NoMatches(r))
        {
            // Older winget builds don't know newer switches: retry with the minimum.
            if (r.ExitCode == InvalidArguments || r.Output.Contains("argument", StringComparison.OrdinalIgnoreCase))
            {
                r = await Run($"search {ProcessRunner.Quote(query)} --source winget --accept-source-agreements", ct: ct);
                t = WingetTableParser.Parse(r.Output);
            }
            // Broken or stale source data: refresh the winget source and try again.
            if (t.Headers.Count == 0 && !NoMatches(r))
            {
                AuditLog.Info("Search", "winget search failed; refreshing the winget source and retrying…", Tail(r));
                await Run("source update --name winget", timeout: TimeSpan.FromMinutes(3), ct: ct);
                r = await Run(args, ct: ct);
                t = WingetTableParser.Parse(r.Output);
            }
            if (t.Headers.Count == 0 && !NoMatches(r))
                LastError = $"winget search failed (exit 0x{r.ExitCode:X8}). {Tail(r)}".Trim();
        }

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

    /// <summary>winget arguments for a job (<paramref name="scope"/> null = the package's default scope).</summary>
    static string Args(PackageJob job, string? scope)
    {
        // A search result whose Id winget truncated ("Vendor.LongNa…") is matched by prefix instead of exactly.
        var exact = IsTruncated(job.Id) ? "" : " --exact";
        var id = ProcessRunner.Quote(job.Id.TrimEnd('\u2026', '.'));
        var version = string.IsNullOrWhiteSpace(job.Version) ? "" : $" --version {ProcessRunner.Quote(job.Version)}";
        if (job.AllowDowngrade) version += " --force";
        return job.Action switch
        {
            PackageAction.Install => $"install --id {id}{exact} --source winget{(scope != null ? $" --scope {scope}" : "")} --silent --accept-package-agreements {Common}{version}",
            PackageAction.Upgrade => $"upgrade --id {id}{exact} --silent --accept-package-agreements {Common}{version}",
            PackageAction.Uninstall => $"uninstall --id {id}{exact} --silent {Common}",
            _ => throw new ArgumentOutOfRangeException(),
        };
    }

    public async Task<OperationResult> ExecuteAsync(PackageJob job, Action<string>? onLine, CancellationToken ct = default)
    {
        if (!IsAvailable) return new OperationResult(false, -1, "winget is not installed on this system.");
        var scope = job.Scope == InstallScope.Machine ? "machine" : "user";
        var r = await Run(Args(job, scope), onLine, TimeSpan.FromMinutes(60), ct);

        // Some packages only ship a machine (or only a user) installer. Retry once without forcing scope.
        if (job.Action == PackageAction.Install && r.ExitCode == NoApplicableInstaller)
        {
            onLine?.Invoke($"No {scope}-scope installer is published for {job.Id}; retrying with the package's default scope.");
            r = await Run(Args(job, null), onLine, TimeSpan.FromMinutes(60), ct);
        }

        return Interpret(job, r);
    }

    /// <summary>
    /// Runs the job with winget in the signed-in user's session (agent User session / Hybrid run modes). An administrator's
    /// full token is used, so machine-wide installs still work; for a standard user the package's default scope is used
    /// (often a per-user install). Returns null if nobody is signed in.
    /// </summary>
    public async Task<OperationResult?> ExecuteInUserSessionAsync(PackageJob job, Action<string>? onLine, CancellationToken ct = default)
    {
        var user = UserSession.Current();
        if (user == null) return null;
        var scope = job.Scope == InstallScope.Machine && user.Admin ? "machine" : null;
        onLine?.Invoke($"Running winget in {user.Name}'s session{(user.Admin ? " (administrator)" : " (standard user: the package's default scope, which may be per-user)")}.");
        var run = await UserSession.RunAsync("winget " + Args(job, scope), TimeSpan.FromMinutes(60), ct);
        if (run == null) return null;
        var r = run.Value.Result;
        if (job.Action == PackageAction.Install && r.ExitCode == NoApplicableInstaller && scope != null)
        {
            var again = await UserSession.RunAsync("winget " + Args(job, null), TimeSpan.FromMinutes(60), ct);
            if (again != null) r = again.Value.Result;
        }
        foreach (var line in r.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 1).TakeLast(20)) onLine?.Invoke(line);
        var result = Interpret(job, r);
        return result with { Message = $"{result.Message} (ran in {user.Name}'s session)" };
    }

    /// <summary>Runs "winget --version" and returns the exit code and output (as this process, i.e. SYSTEM in the agent).</summary>
    public async Task<ProcessResult?> SelfTestAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return null;
        try { return await Run("--version", timeout: TimeSpan.FromSeconds(60), ct: ct); }
        catch (Exception ex) { return new ProcessResult(-1, "", ex.Message); }
    }

    /// <summary>Installs from a local manifest file (server repository). Requires the LocalManifestFiles admin setting.</summary>
    public async Task<OperationResult> InstallManifestAsync(PackageJob job, string manifestPath, Action<string>? onLine, CancellationToken ct = default)
    {
        if (!IsAvailable) return new OperationResult(false, -1, "winget is not installed on this system.");
        var r = await Run($"install --manifest {ProcessRunner.Quote(manifestPath)} --silent --accept-package-agreements {Common}{(job.AllowDowngrade ? " --force" : "")}", onLine, TimeSpan.FromMinutes(60), ct);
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
