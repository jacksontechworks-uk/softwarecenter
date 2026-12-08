using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Repository;

public sealed class UpdateCacheSettings
{
    /// <summary>Keep copies of updates on the server so agents don't each download them from the internet.</summary>
    public bool Enabled { get; set; }
    /// <summary>Versions kept per app (the newest ones); older ones are removed. Kept versions make roll-backs possible.</summary>
    public int KeepVersions { get; set; } = 3;
    /// <summary>Remove cached versions older than this many days (the newest version of an app is always kept). 0 = never.</summary>
    public int MaxAgeDays { get; set; } = 60;
    /// <summary>Size limit for the cache folder; the oldest versions are removed first when it is exceeded.</summary>
    public int QuotaGb { get; set; } = 5;
    /// <summary>Also cache Chocolatey packages (.nupkg), which avoids Chocolatey's download rate limits.</summary>
    public bool IncludeChocolatey { get; set; } = true;
    /// <summary>Check for new versions of policy software on a schedule (and download them when the cache is on).</summary>
    public bool ScanEnabled { get; set; } = true;
    public int ScanEveryHours { get; set; } = 6;
    public string ChocolateyFeed { get; set; } = "https://community.chocolatey.org/api/v2/";
}

public sealed class CachedPackage
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset CachedAt { get; set; }
    public string Key => PackageInfo.MakeKey(Source, Id);
}

/// <summary>Latest version of a policy app found by the scheduled scan.</summary>
public sealed class ScanResult
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Latest { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public string? Error { get; set; }
    public string Key => PackageInfo.MakeKey(Source, Id);
}

public sealed class UpdateCacheStatus
{
    public UpdateCacheSettings Settings { get; set; } = new();
    public string Folder { get; set; } = "";
    public bool Running { get; set; }
    public string? Progress { get; set; }
    public DateTimeOffset? LastScan { get; set; }
    public DateTimeOffset? NextScan { get; set; }
    public string? LastError { get; set; }
    public long TotalBytes { get; set; }
    public long QuotaBytes { get; set; }
    public List<CachedPackage> Packages { get; set; } = new();
    public List<ScanResult> Latest { get; set; } = new();
}

/// <summary>
/// Server-side cache of software updates in %ProgramData%\SoftwareCentre\Updates. A scheduled scan checks the latest
/// versions of the software in policies (winget and Chocolatey). With the cache on, new versions are downloaded once and
/// agents install them from the server. Several versions per app are kept so a bad update can be rolled back from the
/// cache. Old versions are removed by count, age and a size limit.
/// </summary>
public sealed class UpdateCache
{
    readonly Func<UpdateCacheSettings> _settings;
    readonly Func<List<SoftwareItem>> _targets;
    readonly object _gate = new();
    List<CachedPackage> _index;
    List<ScanResult> _latest;
    readonly UpdateCacheStatus _status = new();
    CancellationTokenSource? _job;
    static readonly HttpClient Web = new() { Timeout = TimeSpan.FromMinutes(30) };

    public static string Root => Path.Combine(AppPaths.MachineData, "Updates");
    /// <summary>Called with "App 1.2.3" entries when a scan finds new versions.</summary>
    public Action<List<string>>? OnNewVersions { get; set; }
    static string IndexPath => Path.Combine(Root, "index.json");
    static string ScanPath => Path.Combine(Root, "scan.json");

    sealed class ScanState
    {
        public DateTimeOffset? LastScan { get; set; }
        public string? LastError { get; set; }
        public List<ScanResult> Latest { get; set; } = new();
    }

    public UpdateCache(Func<UpdateCacheSettings> settings, Func<List<SoftwareItem>> targets)
    {
        _settings = settings;
        _targets = targets;
        _index = Json.ReadFile<List<CachedPackage>>(IndexPath) ?? new();
        var st = Json.ReadFile<ScanState>(ScanPath);
        _latest = st?.Latest ?? new();
        _status.LastScan = st?.LastScan;
        _status.LastError = st?.LastError;
        _index.RemoveAll(p => !System.IO.File.Exists(FilePath(p)));
    }

    void Persist()
    {
        try
        {
            Directory.CreateDirectory(Root);
            lock (_gate)
            {
                Json.WriteFile(IndexPath, _index);
                Json.WriteFile(ScanPath, new ScanState { LastScan = _status.LastScan, LastError = _status.LastError, Latest = _latest });
            }
        }
        catch { }
    }

    static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    static string Dir(PackageSource source, string id, string version) =>
        Path.Combine(Root, source == PackageSource.Chocolatey ? "choco" : "winget", Safe(id), Safe(version));
    static string FilePath(CachedPackage p) => Path.Combine(Dir(p.Source, p.Id, p.Version), p.File);

    public static long FolderBytes()
    {
        try { return Directory.Exists(Root) ? new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
        catch { return 0; }
    }

    public UpdateCacheStatus Status()
    {
        var s = _settings();
        lock (_gate)
        {
            _status.Settings = s;
            _status.Folder = Root;
            _status.Packages = _index.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenByDescending(p => p.Version, VersionComparer).ToList();
            _status.Latest = _latest.ToList();
            _status.TotalBytes = FolderBytes();
            _status.QuotaBytes = (long)Math.Max(1, s.QuotaGb) * 1024 * 1024 * 1024;
            _status.NextScan = s.ScanEnabled ? (_status.LastScan ?? DateTimeOffset.Now).AddHours(Math.Max(1, s.ScanEveryHours)) : null;
            return Json.Deserialize<UpdateCacheStatus>(Json.Serialize(_status))!;
        }
    }

    static readonly Comparer<string> VersionComparer = Comparer<string>.Create((a, b) => SemVer.Compare(a, b));

    // ------------------------------------------------------------------ jobs

    public bool StartScan()
    {
        lock (_gate)
        {
            if (_status.Running) return false;
            _status.Running = true;
            _job = new CancellationTokenSource();
        }
        var token = _job.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await ScanAsync(token);
                _status.LastError = null;
            }
            catch (OperationCanceledException) { AuditLog.Warn("Updates", "Update scan stopped."); }
            catch (Exception ex)
            {
                _status.LastError = ex.Message;
                AuditLog.Error("Updates", $"Update scan failed: {ex.Message}");
            }
            finally
            {
                _status.Running = false;
                _status.Progress = null;
                Persist();
            }
        });
        return true;
    }

    public void Stop() => _job?.Cancel();

    public async Task RunPeriodicAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(3), ct);
            while (!ct.IsCancellationRequested)
            {
                var s = _settings();
                if (s.ScanEnabled && (_status.LastScan == null || DateTimeOffset.Now - _status.LastScan > TimeSpan.FromHours(Math.Max(1, s.ScanEveryHours))))
                    StartScan();
                else if (s.Enabled) Cleanup(log: false);
                await Task.Delay(TimeSpan.FromMinutes(15), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Checks the latest version of every policy app; downloads new versions into the cache when it is on; then applies
    /// the retention rules. New versions are reported in the activity log (and appear on the Dashboard / Policies page).
    /// </summary>
    /// <summary>Runs as a Software Centre task (shown in the Tasks bar and the Activity log).</summary>
    async Task ScanAsync(CancellationToken ct)
    {
        using var task = Linux.LinuxOperations.Current?.Begin("Checking for new app versions", "Update cache");
        try { await ScanAsyncCore(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            task?.Fail(ex.Message);
            throw;
        }
    }

    async Task ScanAsyncCore(CancellationToken ct)
    {
        var s = _settings();
        var targets = _targets().Where(t => t.Source == PackageSource.Winget || t.Source == PackageSource.Chocolatey)
            .GroupBy(t => t.Key).Select(g => g.First()).ToList();
        AuditLog.Info("Updates", $"Update scan started: {targets.Count} app(s) in policies{(s.Enabled ? ", downloading new versions into the update cache" : "")}.");
        var found = new List<string>();
        int done = 0, downloaded = 0;
        foreach (var t in targets)
        {
            ct.ThrowIfCancellationRequested();
            _status.Progress = $"{t.DisplayName} ({++done} of {targets.Count})";
            var result = new ScanResult { Source = t.Source, Id = t.Id, Name = t.DisplayName, CheckedAt = DateTimeOffset.Now };
            try
            {
                result.Latest = t.Source == PackageSource.Winget ? await WingetLatestAsync(t.Id, ct) : await ChocoLatestAsync(s, t.Id, ct);
                if (result.Latest == null) result.Error = "No version information found.";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { result.Error = ex.Message; }

            ScanResult? previous;
            lock (_gate)
            {
                previous = _latest.FirstOrDefault(x => x.Key == result.Key);
                _latest.RemoveAll(x => x.Key == result.Key);
                _latest.Add(result);
            }
            if (result.Latest != null && previous?.Latest != null && SemVer.IsNewer(result.Latest, previous.Latest))
                found.Add($"{t.DisplayName} {result.Latest}");

            if (s.Enabled && result.Latest != null && (t.Source == PackageSource.Winget || s.IncludeChocolatey) && !Has(t.Source, t.Id, result.Latest))
            {
                _status.Progress = $"Downloading {t.DisplayName} {result.Latest} ({done} of {targets.Count})";
                if (await DownloadAsync(t.Source, t.Id, t.DisplayName, result.Latest, ct) != null) downloaded++;
            }
        }
        _status.LastScan = DateTimeOffset.Now;
        if (s.Enabled) Cleanup(log: true);
        Persist();
        if (found.Count > 0)
        {
            AuditLog.Warn("Updates", $"New versions available for policy software: {string.Join(", ", found)}.");
            OnNewVersions?.Invoke(found);
        }
        AuditLog.Success("Updates", $"Update scan finished: {targets.Count} app(s) checked{(s.Enabled ? $", {downloaded} new version(s) cached" : "")}.");
    }

    bool Has(PackageSource source, string id, string version)
    {
        lock (_gate) return _index.Any(p => p.Source == source && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && p.Version == version);
    }

    /// <summary>Downloads one version into the cache (used by the scan, and on demand for a roll-back).</summary>
    public async Task<CachedPackage?> DownloadAsync(PackageSource source, string id, string name, string version, CancellationToken ct)
    {
        try
        {
            var p = source == PackageSource.Chocolatey ? await DownloadChocoAsync(id, name, version, ct) : await DownloadWingetAsync(id, name, version, ct);
            if (p == null) return null;
            lock (_gate)
            {
                _index.RemoveAll(x => x.Key == p.Key && x.Version == p.Version);
                _index.Add(p);
            }
            Persist();
            AuditLog.Success("Updates", $"Cached {name} {version} ({p.Size / 1048576.0:N1} MB).");
            return p;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AuditLog.Warn("Updates", $"Could not cache {name} {version}: {ex.Message}");
            return null;
        }
    }

    // ------------------------------------------------------------------ winget

    static string Winget
    {
        get
        {
            if (!PackageManager.Winget.IsAvailable) PackageManager.Winget.Refresh();
            return PackageManager.Winget.ExecutablePath ?? throw new InvalidOperationException("winget is not installed on the server.");
        }
    }
    const string Common = "--source winget --accept-source-agreements --disable-interactivity";

    static async Task<string?> WingetLatestAsync(string id, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(Winget, $"show --id {ProcessRunner.Quote(id)} --exact {Common}", timeout: TimeSpan.FromMinutes(2), ct: ct);
        if (!r.Success) return null;
        foreach (var raw in r.Output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase)) return line[8..].Trim();
        }
        return null;
    }

    async Task<CachedPackage?> DownloadWingetAsync(string id, string name, string version, CancellationToken ct)
    {
        var tmp = Path.Combine(Root, ".tmp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var r = await ProcessRunner.RunAsync(Winget,
                $"download --id {ProcessRunner.Quote(id)} --exact --version {ProcessRunner.Quote(version)} --download-directory {ProcessRunner.Quote(tmp)} --accept-package-agreements {Common}",
                timeout: TimeSpan.FromHours(2), ct: ct);
            var yaml = Directory.GetFiles(tmp, "*.yaml").FirstOrDefault();
            var installer = Directory.GetFiles(tmp).Where(f => !f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
            if (!r.Success || yaml == null || installer == null) throw new InvalidOperationException($"winget download failed (0x{r.ExitCode:X8}).");

            var dir = Dir(PackageSource.Winget, id, version);
            Directory.CreateDirectory(dir);
            var fileName = Path.GetFileName(installer);
            var dest = Path.Combine(dir, fileName);
            System.IO.File.Move(installer, dest, true);
            var manifest = await System.IO.File.ReadAllTextAsync(yaml, ct);
            var url = $"{{{{SERVER}}}}/cache/files/winget/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}/{Uri.EscapeDataString(fileName)}";
            manifest = Regex.Replace(manifest, @"(?m)^(\s*-?\s*InstallerUrl:\s*).*$", m => m.Groups[1].Value + url);
            await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "manifest.yaml"), manifest, ct);
            return new CachedPackage { Source = PackageSource.Winget, Id = id, Name = name, Version = version, File = fileName, Size = new FileInfo(dest).Length, Sha256 = Sha(dest), CachedAt = DateTimeOffset.Now };
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    // ------------------------------------------------------------------ Chocolatey (direct from the feed: no client limits apply to agents)

    static async Task<string?> ChocoLatestAsync(UpdateCacheSettings s, string id, CancellationToken ct)
    {
        var url = $"{s.ChocolateyFeed.TrimEnd('/')}/FindPackagesById()?id='{Uri.EscapeDataString(id)}'";
        var xml = await Web.GetStringAsync(url, ct);
        var doc = XDocument.Parse(xml);
        var versions = doc.Descendants().Where(e => e.Name.LocalName == "properties")
            .Select(p => (Version: p.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value,
                          Pre: p.Elements().FirstOrDefault(e => e.Name.LocalName == "IsPrerelease")?.Value == "true"))
            .Where(v => !string.IsNullOrWhiteSpace(v.Version) && !v.Pre).Select(v => v.Version!).ToList();
        return versions.OrderByDescending(v => v, VersionComparer).FirstOrDefault();
    }

    async Task<CachedPackage?> DownloadChocoAsync(string id, string name, string version, CancellationToken ct)
    {
        var s = _settings();
        var bytes = await Web.GetByteArrayAsync($"{s.ChocolateyFeed.TrimEnd('/')}/package/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}", ct);
        if (bytes.Length < 4 || bytes[0] != 'P' || bytes[1] != 'K') throw new InvalidDataException("The download is not a .nupkg package.");
        var dir = Dir(PackageSource.Chocolatey, id, version);
        Directory.CreateDirectory(dir);
        var file = $"{id}.{version}.nupkg".ToLowerInvariant();
        var dest = Path.Combine(dir, file);
        await System.IO.File.WriteAllBytesAsync(dest, bytes, ct);
        return new CachedPackage { Source = PackageSource.Chocolatey, Id = id, Name = name, Version = version, File = file, Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), CachedAt = DateTimeOffset.Now };
    }

    static string Sha(string path)
    {
        using var fs = System.IO.File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    // ------------------------------------------------------------------ retention

    /// <summary>Keeps the newest N versions per app, removes versions older than the age limit, then enforces the size limit.</summary>
    public void Cleanup(bool log)
    {
        var s = _settings();
        var remove = new List<CachedPackage>();
        lock (_gate)
        {
            foreach (var g in _index.GroupBy(p => p.Key))
            {
                var ordered = g.OrderByDescending(p => p.Version, VersionComparer).ToList();
                remove.AddRange(ordered.Skip(Math.Max(1, s.KeepVersions)));
                if (s.MaxAgeDays > 0)
                    remove.AddRange(ordered.Skip(1).Take(Math.Max(1, s.KeepVersions) - 1).Where(p => DateTimeOffset.Now - p.CachedAt > TimeSpan.FromDays(s.MaxAgeDays)));
            }
            var quota = (long)Math.Max(1, s.QuotaGb) * 1024 * 1024 * 1024;
            var kept = _index.Except(remove).ToList();
            var total = kept.Sum(p => p.Size);
            if (total > quota)
            {
                var newest = kept.GroupBy(p => p.Key).Select(g => g.OrderByDescending(p => p.Version, VersionComparer).First()).ToHashSet();
                // Oldest non-newest versions first, then the oldest newest versions if that still isn't enough.
                foreach (var p in kept.OrderBy(p => newest.Contains(p) ? 1 : 0).ThenBy(p => p.CachedAt))
                {
                    if (total <= quota) break;
                    remove.Add(p);
                    total -= p.Size;
                }
            }
            remove = remove.Distinct().ToList();
            foreach (var p in remove)
            {
                try { Directory.Delete(Dir(p.Source, p.Id, p.Version), true); } catch { }
                _index.Remove(p);
            }
        }
        if (remove.Count > 0)
        {
            Persist();
            if (log) AuditLog.Info("Updates", $"Update cache clean-up removed {remove.Count} old version(s): {string.Join(", ", remove.Take(10).Select(p => $"{p.Name} {p.Version}"))}{(remove.Count > 10 ? "…" : "")}.");
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var sub in new[] { "winget", "choco", "linux", ".tmp" })
                try { Directory.Delete(Path.Combine(Root, sub), true); } catch { }
            _index.Clear();
        }
        Persist();
        AuditLog.Warn("Updates", "Update cache emptied.");
    }

    // ------------------------------------------------------------------ serving

    public List<CacheIndexEntry> Index()
    {
        lock (_gate) return _index.Select(p => new CacheIndexEntry { Source = p.Source, Id = p.Id, Version = p.Version, Sha256 = p.Sha256 }).ToList();
    }

    public List<string> Versions(string key)
    {
        lock (_gate) return _index.Where(p => p.Key == key).Select(p => p.Version).OrderByDescending(v => v, VersionComparer).ToList();
    }

    public string? LatestKnown(string key)
    {
        lock (_gate) return _latest.FirstOrDefault(x => x.Key == key)?.Latest;
    }

    public RepoManifestResponse? Manifest(string id, string version)
    {
        var file = Path.Combine(Dir(PackageSource.Winget, id, version), "manifest.yaml");
        return System.IO.File.Exists(file) ? new RepoManifestResponse { Id = id, Version = version, Manifest = System.IO.File.ReadAllText(file) } : null;
    }

    /// <summary>Resolves a cached file, refusing anything outside the cache.</summary>
    public string? ResolveFile(string source, string id, string version, string file)
    {
        var src = source.Equals("choco", StringComparison.OrdinalIgnoreCase) ? PackageSource.Chocolatey : PackageSource.Winget;
        var path = Path.GetFullPath(Path.Combine(Dir(src, id, version), Safe(file)));
        var root = Path.GetFullPath(Root) + Path.DirectorySeparatorChar;
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(path) ? path : null;
    }

    public string? ChocoPackage(string id, string version)
    {
        CachedPackage? p;
        lock (_gate) p = _index.FirstOrDefault(x => x.Source == PackageSource.Chocolatey && x.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && x.Version == version);
        return p == null ? null : FilePath(p);
    }
}
