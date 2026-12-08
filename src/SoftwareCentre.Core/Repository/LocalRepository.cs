using System.Net.Http;
using System.Text.RegularExpressions;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Repository;

public enum RepositoryScope { Policies, Catalogue }

public sealed class RepositorySettings
{
    public bool Enabled { get; set; }
    /// <summary>Policies = software used in policies and on managed computers. Catalogue = the entire winget catalogue (latest versions).</summary>
    public RepositoryScope Scope { get; set; } = RepositoryScope.Policies;
    public string Path { get; set; } = System.IO.Path.Combine(AppPaths.MachineData, "Repository");
    public int RefreshHours { get; set; } = 24;
    /// <summary>Free space always left on the repository drive.</summary>
    public int ReserveGb { get; set; } = 10;
}

public sealed class RepositoryPackage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string InstallerFile { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset MirroredAt { get; set; }
}

public sealed class EstimateItem
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Url { get; set; }
    public long? Size { get; set; }
}

public sealed class RepositoryEstimate
{
    public DateTimeOffset At { get; set; }
    public RepositoryScope Scope { get; set; }
    public int Packages { get; set; }
    public int UnknownSize { get; set; }
    public long TotalBytes { get; set; }
    public long AlreadyMirroredBytes { get; set; }
    public long FreeBytes { get; set; }
    public long RequiredBytes { get; set; }
    public bool Fits { get; set; }
    public string Drive { get; set; } = "";
    public List<EstimateItem> Items { get; set; } = new();
}

public sealed class RepositoryStatus
{
    public RepositorySettings Settings { get; set; } = new();
    public bool Running { get; set; }
    public string? Phase { get; set; }
    public string? Progress { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    public DateTimeOffset? LastSync { get; set; }
    public string? LastError { get; set; }
    public int PackageCount { get; set; }
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public RepositoryEstimate? Estimate { get; set; }
    public List<RepositoryPackage> Packages { get; set; } = new();
}

/// <summary>
/// Server-side mirror of winget packages so agents can install and update without going to the internet.
/// winget itself is used to fetch: "winget search" (whole catalogue), "winget show" (installer URL for sizing) and
/// "winget download" (installer + manifest, SHA-256 verified by winget). Manifests are rewritten so their
/// InstallerUrl points at this server; agents install them with "winget install --manifest".
/// </summary>
public sealed class LocalRepository
{
    readonly Func<RepositorySettings> _settings;
    readonly Func<List<SoftwareItem>> _targets;
    readonly object _gate = new();
    readonly RepositoryStatus _status = new();
    CancellationTokenSource? _cts;
    List<RepositoryPackage> _index;

    static string StatePath => Path.Combine(AppPaths.ServerData, "repository-state.json");

    sealed class PersistedState
    {
        public DateTimeOffset? LastSync { get; set; }
        public string? LastError { get; set; }
        public RepositoryEstimate? Estimate { get; set; }
    }

    public LocalRepository(Func<RepositorySettings> settings, Func<List<SoftwareItem>> targets)
    {
        _settings = settings;
        _targets = targets;
        var st = Json.ReadFile<PersistedState>(StatePath);
        _status.LastSync = st?.LastSync;
        _status.LastError = st?.LastError;
        _status.Estimate = st?.Estimate;
        _index = Json.ReadFile<List<RepositoryPackage>>(IndexPath) ?? new();
    }

    string Root => string.IsNullOrWhiteSpace(_settings().Path) ? Path.Combine(AppPaths.MachineData, "Repository") : _settings().Path;
    string IndexPath => Path.Combine(Root, "index.json");

    void Persist()
    {
        try
        {
            Json.WriteFile(StatePath, new PersistedState { LastSync = _status.LastSync, LastError = _status.LastError, Estimate = _status.Estimate });
            lock (_gate) Json.WriteFile(IndexPath, _index);
        }
        catch { }
    }

    long FreeBytes()
    {
        try
        {
            Directory.CreateDirectory(Root);
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root))!).AvailableFreeSpace;
        }
        catch { return 0; }
    }

    public RepositoryStatus Status()
    {
        lock (_gate)
        {
            _status.Settings = _settings();
            _status.PackageCount = _index.Count;
            _status.TotalBytes = _index.Sum(p => p.Size);
            _status.FreeBytes = FreeBytes();
            _status.Packages = _index.OrderBy(p => p.Id).Take(2000).ToList();
            var copy = Json.Deserialize<RepositoryStatus>(Json.Serialize(_status))!;
            if (copy.Estimate != null && copy.Estimate.Items.Count > 0) copy.Estimate.Items = new(); // keep the payload small
            return copy;
        }
    }

    // ------------------------------------------------------------------ jobs

    public bool StartEstimate() => StartJob("Estimating size", EstimateAsync);
    public bool StartSync() => StartJob("Downloading packages", SyncAsync);

    public void Stop()
    {
        _cts?.Cancel();
        AuditLog.Warn("Repository", "Repository job stopped by the administrator.");
    }

    bool StartJob(string phase, Func<CancellationToken, Task> work)
    {
        lock (_gate)
        {
            if (_status.Running) return false;
            _status.Running = true;
            _status.Phase = phase;
            _status.Progress = "Starting…";
            _status.Done = _status.Total = 0;
            _cts = new CancellationTokenSource();
        }
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await work(ct);
                _status.LastError = null;
            }
            catch (OperationCanceledException) { _status.LastError = "Stopped."; }
            catch (Exception ex)
            {
                _status.LastError = ex.Message;
                AuditLog.Error("Repository", $"{phase} failed: {ex.Message}");
            }
            finally
            {
                lock (_gate) { _status.Running = false; _status.Phase = null; _status.Progress = null; }
                Persist();
            }
        });
        return true;
    }

    /// <summary>Periodic refresh (runs inside the server service).</summary>
    public async Task RunPeriodicAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
            while (!ct.IsCancellationRequested)
            {
                var s = _settings();
                var due = s.Enabled && !_status.Running &&
                          (_status.LastSync == null || DateTimeOffset.Now - _status.LastSync.Value > TimeSpan.FromHours(Math.Max(1, s.RefreshHours)));
                var estimateOk = s.Scope == RepositoryScope.Policies || _status.Estimate is { Fits: true, Scope: RepositoryScope.Catalogue };
                if (due && estimateOk)
                {
                    AuditLog.Info("Repository", "Scheduled repository refresh starting.");
                    StartSync();
                }
                await Task.Delay(TimeSpan.FromMinutes(30), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------------ winget helpers

    static string Winget
    {
        get
        {
            if (!PackageManager.Winget.IsAvailable) PackageManager.Winget.Refresh();
            return PackageManager.Winget.ExecutablePath ?? throw new InvalidOperationException("winget is not installed on the server.");
        }
    }
    const string Common = "--source winget --accept-source-agreements --disable-interactivity";

    sealed record PackageDetails(string Id, string Name, string Version, string? InstallerUrl);

    static async Task<PackageDetails?> ShowAsync(string id, bool exact, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(Winget, $"show --id {ProcessRunner.Quote(id)}{(exact ? " --exact" : "")} {Common}", timeout: TimeSpan.FromMinutes(2), ct: ct);
        if (!r.Success) return null;
        string? fullId = null, name = null, version = null, url = null;
        foreach (var raw in r.Output.Split('\n'))
        {
            var line = raw.Trim();
            var m = Regex.Match(line, @"^Found (.+) \[(.+)\]$");
            if (m.Success) { name = m.Groups[1].Value; fullId = m.Groups[2].Value; continue; }
            if (version == null && line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase)) version = line[8..].Trim();
            if (url == null && line.StartsWith("Installer Url:", StringComparison.OrdinalIgnoreCase)) url = line[14..].Trim();
        }
        return fullId == null || version == null ? null : new PackageDetails(fullId, name ?? fullId, version, url);
    }

    static async Task<long?> SizeAsync(HttpClient http, string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var r = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if (r.IsSuccessStatusCode && r.Content.Headers.ContentLength is > 0 and var len) return len;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        try
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, url);
            get.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var r = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
            return r.Content.Headers.ContentRange?.Length ?? (r.Content.Headers.ContentLength > 1 ? r.Content.Headers.ContentLength : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    async Task<List<string>> TargetIdsAsync(RepositoryScope scope, CancellationToken ct)
    {
        if (scope == RepositoryScope.Policies)
            return _targets().Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _status.Progress = "Reading the winget catalogue…";
        // "winget search" with no query returns every package in the source.
        var r = await ProcessRunner.RunAsync(Winget, $"search {Common}", timeout: TimeSpan.FromMinutes(15), ct: ct);
        var t = WingetTableParser.Parse(r.Output);
        int id = t.IndexOf("Id", 1);
        var ids = t.Rows.Select(row => id >= 0 && id < row.Length ? row[id] : "").Where(x => x.Length > 0 && !x.Contains(' ')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) throw new InvalidOperationException("winget returned no packages. Check the server can reach the winget source.");
        AuditLog.Info("Repository", $"winget catalogue lists {ids.Count:N0} packages.");
        return ids;
    }

    // ------------------------------------------------------------------ estimate

    async Task EstimateAsync(CancellationToken ct)
    {
        var s = _settings();
        AuditLog.Info("Repository", $"Estimating repository size ({s.Scope}).");
        var ids = await TargetIdsAsync(s.Scope, ct);
        var estimate = new RepositoryEstimate { At = DateTimeOffset.Now, Scope = s.Scope, Drive = Path.GetPathRoot(Path.GetFullPath(Root)) ?? Root };
        _status.Total = ids.Count;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"SoftwareCentre/{SystemInfo.AppVersion}");
        using var gate = new SemaphoreSlim(6);
        var items = new System.Collections.Concurrent.ConcurrentBag<EstimateItem>();
        int done = 0;
        await Task.WhenAll(ids.Select(async raw =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var truncated = raw.EndsWith('…');
                var d = await ShowAsync(raw.TrimEnd('…'), exact: !truncated, ct);
                if (d != null) items.Add(new EstimateItem { Id = d.Id, Version = d.Version, Url = d.InstallerUrl, Size = await SizeAsync(http, d.InstallerUrl, ct) });
                else items.Add(new EstimateItem { Id = raw });
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                _status.Done = n;
                _status.Progress = $"Checked {n:N0} of {ids.Count:N0} packages";
            }
        }));

        estimate.Items = items.OrderBy(i => i.Id).ToList();
        estimate.Packages = estimate.Items.Count;
        estimate.UnknownSize = estimate.Items.Count(i => i.Size == null);
        estimate.TotalBytes = estimate.Items.Sum(i => i.Size ?? 0);
        // Packages of unknown size are assumed to be the average of the known ones.
        var known = estimate.Items.Where(i => i.Size != null).ToList();
        var avg = known.Count > 0 ? (long)known.Average(i => i.Size!.Value) : 100L * 1024 * 1024;
        var projected = estimate.TotalBytes + estimate.UnknownSize * avg;
        lock (_gate)
        {
            estimate.AlreadyMirroredBytes = _index.Where(p => estimate.Items.Any(i => i.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase) && i.Version == p.Version)).Sum(p => p.Size);
        }
        estimate.FreeBytes = FreeBytes();
        estimate.RequiredBytes = Math.Max(0, projected - estimate.AlreadyMirroredBytes) + (long)s.ReserveGb * 1024 * 1024 * 1024;
        estimate.Fits = estimate.FreeBytes >= estimate.RequiredBytes;
        _status.Estimate = estimate;
        AuditLog.Write(estimate.Fits ? AuditLevel.Success : AuditLevel.Warning, "Repository",
            $"Estimate: {estimate.Packages:N0} packages, about {Gb(projected)} (≈{Gb(estimate.RequiredBytes)} needed incl. {s.ReserveGb} GB reserve); {Gb(estimate.FreeBytes)} free on {estimate.Drive}. " +
            (estimate.Fits ? "There is enough space." : "NOT enough disk space: choose a larger drive or the Policies scope."));
    }

    public static string Gb(long bytes) => $"{bytes / 1073741824.0:N1} GB";

    // ------------------------------------------------------------------ sync

    /// <summary>Runs as a Software Centre task (shown in the Tasks bar and the Activity log).</summary>
    async Task SyncAsync(CancellationToken ct)
    {
        using var task = Linux.LinuxOperations.Current?.Begin("Refreshing the local winget repository", "Repository");
        try { await SyncAsyncCore(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            task?.Fail(ex.Message);
            throw;
        }
    }

    async Task SyncAsyncCore(CancellationToken ct)
    {
        var s = _settings();
        if (s.Scope == RepositoryScope.Catalogue && _status.Estimate is not { Fits: true, Scope: RepositoryScope.Catalogue })
            throw new InvalidOperationException("Run a size estimate first; the entire catalogue only downloads when the disk check passes.");

        Directory.CreateDirectory(Root);
        var ids = s.Scope == RepositoryScope.Catalogue
            ? _status.Estimate!.Items.Where(i => i.Version.Length > 0).Select(i => i.Id).ToList()
            : await TargetIdsAsync(s.Scope, ct);
        _status.Total = ids.Count;
        AuditLog.Info("Repository", $"Repository sync starting: {ids.Count:N0} package(s) into {Root}.");
        int updated = 0, failed = 0, done = 0;
        var reserve = (long)s.ReserveGb * 1024 * 1024 * 1024;

        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            _status.Done = done++;
            if (FreeBytes() < reserve)
                throw new InvalidOperationException($"Stopped: less than {s.ReserveGb} GB free on the repository drive.");
            _status.Progress = $"{id} ({done:N0} of {ids.Count:N0}) · {updated} updated, {failed} failed";
            try
            {
                var d = await ShowAsync(id, exact: true, ct);
                if (d == null) { failed++; continue; }
                RepositoryPackage? existing;
                lock (_gate) existing = _index.FirstOrDefault(p => p.Id.Equals(d.Id, StringComparison.OrdinalIgnoreCase));
                if (existing != null && existing.Version == d.Version && File.Exists(Path.Combine(PackageDir(existing.Id, existing.Version), existing.InstallerFile)))
                    continue;
                var pkg = await DownloadAsync(d, ct);
                if (pkg == null) { failed++; continue; }
                lock (_gate)
                {
                    _index.RemoveAll(p => p.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase));
                    _index.Add(pkg);
                }
                if (existing != null && existing.Version != pkg.Version)
                {
                    try { Directory.Delete(PackageDir(existing.Id, existing.Version), true); } catch { }
                }
                updated++;
                if (updated % 10 == 0) Persist();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                AuditLog.Warn("Repository", $"{id}: {ex.Message}");
            }
        }
        _status.Done = ids.Count;
        _status.LastSync = DateTimeOffset.Now;
        AuditLog.Success("Repository", $"Repository sync finished: {updated} downloaded/updated, {failed} failed, {_index.Count} packages held ({Gb(_index.Sum(p => p.Size))}).");
    }

    static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    string PackageDir(string id, string version) => Path.Combine(Root, "pkgs", Safe(id), Safe(version));

    async Task<RepositoryPackage?> DownloadAsync(PackageDetails d, CancellationToken ct)
    {
        var tmp = Path.Combine(Root, ".tmp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var r = await ProcessRunner.RunAsync(Winget,
                $"download --id {ProcessRunner.Quote(d.Id)} --exact --download-directory {ProcessRunner.Quote(tmp)} --accept-package-agreements {Common}",
                timeout: TimeSpan.FromHours(2), ct: ct);
            var yaml = Directory.GetFiles(tmp, "*.yaml").FirstOrDefault();
            var installer = Directory.GetFiles(tmp).Where(f => !f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
            if (!r.Success || yaml == null || installer == null)
            {
                AuditLog.Warn("Repository", $"{d.Id}: winget download failed (0x{r.ExitCode:X8}).");
                return null;
            }

            var manifest = await File.ReadAllTextAsync(yaml, ct);
            var version = Regex.Match(manifest, @"(?m)^PackageVersion:\s*['""]?([^'""\r\n]+)").Groups[1].Value.Trim();
            if (version.Length == 0) version = d.Version;
            var dir = PackageDir(d.Id, version);
            Directory.CreateDirectory(dir);
            var fileName = Path.GetFileName(installer);
            var dest = Path.Combine(dir, fileName);
            File.Move(installer, dest, true);

            var url = $"{{{{SERVER}}}}/repo/files/{Uri.EscapeDataString(d.Id)}/{Uri.EscapeDataString(version)}/{Uri.EscapeDataString(fileName)}";
            manifest = Regex.Replace(manifest, @"(?m)^(\s*-?\s*InstallerUrl:\s*).*$", m => m.Groups[1].Value + url);
            await File.WriteAllTextAsync(Path.Combine(dir, "manifest.yaml"), manifest, ct);

            return new RepositoryPackage { Id = d.Id, Name = d.Name, Version = version, InstallerFile = fileName, Size = new FileInfo(dest).Length, MirroredAt = DateTimeOffset.Now };
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    // ------------------------------------------------------------------ serving

    public List<RepoIndexEntry> Index()
    {
        lock (_gate) return _index.Select(p => new RepoIndexEntry { Id = p.Id, Version = p.Version }).ToList();
    }

    public RepoManifestResponse? Manifest(string id)
    {
        RepositoryPackage? p;
        lock (_gate) p = _index.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (p == null) return null;
        var file = Path.Combine(PackageDir(p.Id, p.Version), "manifest.yaml");
        if (!File.Exists(file)) return null;
        return new RepoManifestResponse { Id = p.Id, Version = p.Version, Manifest = File.ReadAllText(file) };
    }

    /// <summary>Resolves a download path, refusing anything outside the repository.</summary>
    public string? ResolveFile(string id, string version, string file)
    {
        var path = Path.GetFullPath(Path.Combine(PackageDir(id, version), Safe(file)));
        var root = Path.GetFullPath(Path.Combine(Root, "pkgs")) + Path.DirectorySeparatorChar;
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }

    public void Clear()
    {
        lock (_gate)
        {
            try { Directory.Delete(Path.Combine(Root, "pkgs"), true); } catch { }
            _index.Clear();
        }
        _status.LastSync = null;
        Persist();
        AuditLog.Warn("Repository", "Repository emptied.");
    }
}
