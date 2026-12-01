using System.Collections.Concurrent;
using System.Net.Http.Json;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Updates;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Agent;

/// <summary>
/// The agent (runs as LocalSystem inside the "SoftwareCentreAgent" Windows service).
///  • registers with the server and waits for approval
///  • checks in on an interval with hostname + MAC addresses; the server answers with the desired software
///    (resolved from its hostname/MAC/domain rules, lists and direct assignments) and any queued actions
///  • installs missing software, keeps managed software up to date, reports results and inventory
///  • serves the local named pipe used by the tray icon and the Software Centre UI for self-service requests
/// </summary>
public sealed class AgentService
{
    AgentConfig _cfg = AgentConfig.Load();
    HttpClient? _http;
    string? _httpFor;
    CheckInResponse? _last;
    readonly AgentStatus _status = new();
    readonly ConcurrentQueue<AgentAction> _queue = new();
    readonly List<DeploymentResult> _unsent = new();
    readonly Dictionary<string, (int Count, DateTimeOffset Last)> _failures = new();
    readonly SemaphoreSlim _workSignal = new(0);
    readonly SemaphoreSlim _checkInSignal = new(0);
    DateTimeOffset _lastInventory = DateTimeOffset.MinValue;
    DateTimeOffset _lastUpdateCheck = DateTimeOffset.MinValue;
    readonly string _requestsPath = Path.Combine(AppPaths.AgentData, "requests.json");
    List<LocalRequest> _requests;

    public AgentService()
    {
        _requests = Json.ReadFile<List<LocalRequest>>(_requestsPath) ?? new List<LocalRequest>();
        _status.AgentVersion = SystemInfo.AppVersion;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        AuditLog.Info("Agent", $"Agent {SystemInfo.AppVersion} starting on {SystemInfo.Hostname}.");
        var pipe = Task.Run(() => AgentPipe.ServeAsync(HandlePipeAsync, ct), ct);
        var worker = Task.Run(() => WorkerLoopAsync(ct), ct);
        _ = Task.Run(() => TrayLauncher.RunAsync(ct), ct);

        while (!ct.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(Math.Clamp(_last?.Policy.CheckInSeconds ?? 60, 15, 3600));
            try
            {
                await CheckInAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _status.ServerReachable = false;
                _status.LastError = Describe(ex);
                AuditLog.Warn("Agent", $"Check-in failed: {_status.LastError}");
                delay = TimeSpan.FromSeconds(30);
            }
            try { await _checkInSignal.WaitAsync(delay, ct); } catch (OperationCanceledException) { break; }
        }

        try { await Task.WhenAll(pipe, worker); } catch { }
        AuditLog.Info("Agent", "Agent stopped.");
    }

    static string Describe(Exception ex) => ex switch
    {
        HttpRequestException h when h.InnerException is System.Security.Authentication.AuthenticationException =>
            "The server's certificate does not match the pinned thumbprint.",
        HttpRequestException h => $"Cannot reach the server ({h.Message})",
        TaskCanceledException => "The server did not respond in time.",
        _ => ex.Message,
    };

    HttpClient Http()
    {
        var key = _cfg.ServerUrl + "|" + _cfg.Thumbprint;
        if (_http == null || _httpFor != key)
        {
            _http?.Dispose();
            _http = ServerCertificate.CreatePinnedClient(_cfg.ServerUrl!, _cfg.Thumbprint);
            _httpFor = key;
        }
        _http.DefaultRequestHeaders.Authorization = _cfg.IsRegistered
            ? new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", $"{_cfg.AgentId}:{_cfg.Token}")
            : null;
        return _http;
    }

    bool _updateRequested;
    DateTimeOffset _refusedUntil = DateTimeOffset.MinValue;
    bool _trustEnsured;
    bool _localManifestsEnabled;
    bool _updating;

    static AgentIdentity Identity()
    {
        var (total, free) = SystemInfo.SystemDrive();
        return new AgentIdentity
        {
            DiskTotalGb = total,
            DiskFreeGb = free,
        Hostname = SystemInfo.Hostname,
        Domain = SystemInfo.Domain,
        Macs = SystemInfo.MacAddresses(),
        IpAddresses = SystemInfo.IPv4Addresses(),
        OsVersion = SystemInfo.OsDescription,
        LoggedOnUser = SystemInfo.ConsoleUser(),
            AgentVersion = SystemInfo.AppVersion,
        };
    }

    async Task CheckInAsync(CancellationToken ct)
    {
        _cfg = AgentConfig.Load();
        _status.ServerUrl = _cfg.ServerUrl;
        _status.LastAttempt = DateTimeOffset.Now;
        if (!_cfg.HasServer)
        {
            _status.LastError = "No management server is configured.";
            return;
        }

        if (!_cfg.IsRegistered && DateTimeOffset.Now < _refusedUntil) return;
        if (!_cfg.IsRegistered)
        {
            var reg = await Http().PostAsJsonAsync("api/agent/register", new RegisterRequest { Identity = Identity(), EnrolmentToken = _cfg.EnrolmentToken, ReplaceCode = _cfg.ReplaceCode, JoinKey = _cfg.JoinKey, PreviousCode = _cfg.Code }, Json.Options, ct);
            if (reg.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
            {
                RegisterResponse? refused = null;
                try { refused = await reg.Content.ReadFromJsonAsync<RegisterResponse>(Json.Options, ct); } catch { }
                _status.ServerReachable = true;
                _status.Status = null;
                _status.LastError = refused?.Message ?? "The server refused to join this computer (join key missing or incorrect).";
                AuditLog.Error("Agent", _status.LastError);
                _refusedUntil = DateTimeOffset.Now.AddMinutes(5);
                return;
            }
            reg.EnsureSuccessStatusCode();
            var rr = (await reg.Content.ReadFromJsonAsync<RegisterResponse>(Json.Options, ct))!;
            _cfg.AgentId = rr.AgentId;
            _cfg.Token = rr.Token;
            _cfg.Code = rr.Code;
            _cfg.EnrolmentToken = null;
            _cfg.ReplaceCode = null;
            _cfg.JoinKey = null;
            _cfg.Save();
            AgentConfig.ClearRegistryEnrolmentToken();
            AuditLog.Success("Agent", $"Registered with {_cfg.ServerUrl} as {rr.Code}. Status: {rr.Status}.");
        }

        var managed = ManagedPackageStore.Machine.Load().Select(m => new SoftwareItem { Source = m.Source, Id = m.Id, Name = m.Name, Scope = m.Scope, Version = m.Version }).ToList();
        var resp = await Http().PostAsJsonAsync("api/agent/checkin", new CheckInRequest
        {
            Identity = Identity(),
            Managed = managed,
            WingetAvailable = PackageManager.Winget.IsAvailable,
            ChocolateyAvailable = PackageManager.Chocolatey.IsAvailable,
            Busy = _status.Busy,
        }, Json.Options, ct);

        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            AuditLog.Warn("Agent", "The server no longer recognises this agent; registering again.");
            _cfg.AgentId = null;
            _cfg.Token = null;
            _cfg.Save();
            _checkInSignal.Release();
            return;
        }
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            _status.Status = ClientStatus.Rejected;
            _status.ServerReachable = true;
            _status.LastError = "This computer was rejected by the administrator.";
            return;
        }
        resp.EnsureSuccessStatusCode();
        var ci = (await resp.Content.ReadFromJsonAsync<CheckInResponse>(Json.Options, ct))!;

        var previous = _status.Status;
        _last = ci;
        _status.Status = ci.Status;
        _status.AgentId = _cfg.AgentId;
        _status.AgentCode = ci.Code ?? _cfg.Code;
        _status.PolicyPath = ci.PolicyPath;
        _status.ServerName = ci.ServerName;
        _status.AllowSelfService = ci.Policy.AllowSelfService;
        if (ci.Code != null && ci.Code != _cfg.Code) { _cfg.Code = ci.Code; _cfg.Save(); }
        _status.LastCheckIn = DateTimeOffset.Now;
        _status.ServerReachable = true;
        _status.LastError = null;
        _status.Desired = ci.Desired;
        _status.SelfServiceMode = ci.Policy.SelfServiceMode;
        ChocolateyProvider.CustomSource = string.IsNullOrWhiteSpace(ci.Policy.ChocolateySource) ? null : ci.Policy.ChocolateySource;
        if (previous != ci.Status) AuditLog.Info("Agent", $"Status: {ci.Status}.");

        if (ci.Branding != null) await ApplyBrandingAsync(ci.Branding, ct);

        if (ci.Status == ClientStatus.Approved)
        {
            foreach (var a in ci.Actions)
            {
                if (a.Type == AgentActionType.UpdateAgent) _updateRequested = true;
                else _queue.Enqueue(a);
            }
            await FlushResultsAsync(ct);
            _workSignal.Release();
            await MaybeSelfUpdateAsync(ci, ct);
        }
    }

    /// <summary>Updates the agent to the server's build according to the update mode (manual / scheduled / automatic).</summary>
    async Task MaybeSelfUpdateAsync(CheckInResponse ci, CancellationToken ct)
    {
        var upd = ci.AgentUpdate;
        if (upd == null || _updating || _status.Busy || !SemVer.IsNewer(upd.Version, SystemInfo.AppVersion)) return;
        if (!AppPaths.IsRunningFromInstallDirectory) return;
        var due = ci.Policy.AgentUpdateMode switch
        {
            AgentUpdateMode.Automatic => true,
            AgentUpdateMode.Scheduled => DateTime.Now.Hour == ci.Policy.AgentUpdateHour || _updateRequested,
            _ => _updateRequested,
        };
        if (!due) return;

        _updating = true;
        try
        {
            AuditLog.Info("Agent update", $"Downloading agent {upd.Version} from the server…");
            var dir = Path.Combine(AppPaths.AgentData, "update");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, AppPaths.ExeName);
            var bytes = await Http().GetByteArrayAsync("api/agent/binary", ct);
            await File.WriteAllBytesAsync(file, bytes, ct);
            if (!string.Equals(AppUpdater.Sha256(file), upd.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
                AuditLog.Error("Agent update", "The downloaded agent failed its checksum and was discarded.");
                return;
            }
            AuditLog.Info("Agent update", $"Installing agent {upd.Version}; the service will restart.");
            AppUpdater.StartDetached(file, "--agent-replace");
            _updateRequested = false;
        }
        catch (Exception ex)
        {
            AuditLog.Error("Agent update", $"Agent update failed: {ex.Message}");
        }
        finally
        {
            _updating = false;
        }
    }

    async Task ApplyBrandingAsync(BrandingInfo b, CancellationToken ct)
    {
        try
        {
            var current = Branding.Current;
            if (current.ProductName == b.ProductName && current.CompanyName == b.CompanyName && current.AccentColor == b.AccentColor
                && current.ShortName == b.ShortName && current.LoadedFrom != null && LogoMatches(current, b.LogoSha256)) return;

            string? logoTmp = null;
            if (b.LogoSha256 != null)
            {
                var bytes = await Http().GetByteArrayAsync("api/branding/logo", ct);
                logoTmp = Path.Combine(Path.GetTempPath(), "sc-logo.png");
                await File.WriteAllBytesAsync(logoTmp, bytes, ct);
            }
            var nb = new Branding
            {
                ProductName = b.ProductName, ShortName = b.ShortName, CompanyName = b.CompanyName, AccentColor = b.AccentColor,
                SupportUrl = b.SupportUrl, SupportEmail = b.SupportEmail, LogoFile = current.LogoFile,
            };
            nb.SaveMachine(logoTmp);
            AuditLog.Info("Agent", $"Branding updated from server: {b.ProductName}.");
        }
        catch (Exception ex)
        {
            AuditLog.Debug("Agent", $"Branding sync skipped: {ex.Message}");
        }
    }

    static bool LogoMatches(Branding b, string? sha)
    {
        if (sha == null) return true;
        if (b.ResolvedLogoPath == null || !File.Exists(b.ResolvedLogoPath)) return false;
        return string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(b.ResolvedLogoPath))), sha, StringComparison.OrdinalIgnoreCase);
    }

    async Task FlushResultsAsync(CancellationToken ct)
    {
        List<DeploymentResult> batch;
        lock (_unsent) { batch = _unsent.ToList(); }
        if (batch.Count == 0) return;
        try
        {
            var r = await Http().PostAsJsonAsync("api/agent/results", new ResultReport { Results = batch }, Json.Options, ct);
            if (r.IsSuccessStatusCode) lock (_unsent) { _unsent.RemoveAll(batch.Contains); }
        }
        catch { /* retried next cycle */ }
    }

    void Record(PackageJob job, JobResult r, string trigger, string? actionId = null)
    {
        lock (_unsent)
        {
            _unsent.Add(new DeploymentResult
            {
                ActionId = actionId, Source = job.Source, Id = job.Id, Name = job.Name, Action = job.Action,
                Success = r.Success, ExitCode = r.ExitCode, Message = r.Message, Trigger = trigger,
            });
        }
    }

    // ------------------------------------------------------------------ work

    async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _workSignal.WaitAsync(TimeSpan.FromMinutes(15), ct); }
            catch (OperationCanceledException) { break; }
            while (_workSignal.CurrentCount > 0) _workSignal.Wait(0);
            if (_last?.Status != ClientStatus.Approved) continue;

            try
            {
                _status.Busy = true;
                await DoWorkAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                AuditLog.Error("Agent", $"Deployment cycle failed: {ex.Message}");
            }
            finally
            {
                _status.Busy = false;
                _status.CurrentActivity = null;
            }
            await FlushResultsAsync(ct);
        }
    }

    async Task DoWorkAsync(CancellationToken ct)
    {
        var policy = _last!.Policy;
        var desired = _last.Desired;

        var needWinget = desired.Any(d => d.Source == PackageSource.Winget) || _queue.Any(a => a.Item?.Source == PackageSource.Winget);
        var needChoco = desired.Any(d => d.Source == PackageSource.Chocolatey) || _queue.Any(a => a.Item?.Source == PackageSource.Chocolatey);
        if (needWinget && !PackageManager.Winget.IsAvailable && policy.InstallWingetIfMissing)
        {
            _status.CurrentActivity = "Installing winget";
            await DependencyBootstrapper.EnsureWingetAsync(ct);
        }
        if (needChoco && !PackageManager.Chocolatey.IsAvailable && policy.InstallChocolateyIfMissing)
        {
            _status.CurrentActivity = "Installing Chocolatey";
            await DependencyBootstrapper.EnsureChocolateyAsync(null, ct);
        }

        // 1. Explicit actions (admin, approved reviews, self-service).
        while (_queue.TryDequeue(out var action))
        {
            ct.ThrowIfCancellationRequested();
            switch (action.Type)
            {
                case AgentActionType.Inventory:
                    _lastInventory = DateTimeOffset.MinValue;
                    break;
                case AgentActionType.UpdateAll:
                    _lastUpdateCheck = DateTimeOffset.MinValue;
                    break;
                case AgentActionType.CheckIn:
                    _checkInSignal.Release();
                    break;
                case AgentActionType.VerifyPolicy:
                    await VerifyPolicyAsync(ct);
                    break;
                case AgentActionType.AdoptManaged when action.Item != null:
                    // The administrator ticked "managed" in this computer's inventory: raise a request so it goes through Review.
                    await SelfServiceAsync(new SelfServiceRequest
                    {
                        Item = action.Item,
                        Action = PackageAction.Install,
                        RequestedBy = action.Trigger,
                        Reason = "Already installed; manage it and keep it updated through policy",
                    }, null);
                    break;
                default:
                    if (action.Item == null) break;
                    var job = new PackageJob
                    {
                        Action = action.Type switch { AgentActionType.Uninstall => PackageAction.Uninstall, AgentActionType.Upgrade => PackageAction.Upgrade, _ => PackageAction.Install },
                        Source = action.Item.Source, Id = action.Item.Id, Name = action.Item.DisplayName,
                        Scope = InstallScope.Machine, Version = action.Item.Version, Origin = action.Trigger,
                    };
                    _status.CurrentActivity = job.Describe();
                    var r = await RunJobAsync(job, ct);
                    Record(job, r, action.Trigger, action.Id);
                    break;
            }
        }

        // 2. Reconcile desired state: install anything assigned that is not yet managed here.
        var managed = ManagedPackageStore.Machine.Load().Select(m => m.Key).ToHashSet();
        foreach (var item in desired.Where(d => !managed.Contains(d.Key)))
        {
            ct.ThrowIfCancellationRequested();
            if (_failures.TryGetValue(item.Key, out var f) && DateTimeOffset.Now - f.Last < TimeSpan.FromHours(Math.Min(24, f.Count)))
                continue;
            var job = new PackageJob { Action = PackageAction.Install, Source = item.Source, Id = item.Id, Name = item.DisplayName, Scope = InstallScope.Machine, Version = item.Version, Origin = "Assignment" };
            _status.CurrentActivity = job.Describe();
            var r = await RunJobAsync(job, ct);
            Record(job, r, "Assignment");
            if (r.Success) _failures.Remove(item.Key);
            else _failures[item.Key] = (f.Count + 1, DateTimeOffset.Now);
            await FlushResultsAsync(ct);
        }

        // 3. Keep managed software up to date (from the server repository first, then the internet).
        if (policy.AutoUpdateManaged && DateTimeOffset.Now - _lastUpdateCheck > TimeSpan.FromHours(Math.Max(1, policy.UpdateCheckHours)))
        {
            _status.CurrentActivity = "Updating managed software";
            _lastUpdateCheck = DateTimeOffset.Now;
            // Apps on hold, or in policies whose updates are deployed from the console, are left alone here.
            var manual = desired.Where(d => d.ManualUpdates).Select(d => d.Key).ToHashSet();
            if (manual.Count > 0) AuditLog.Info("Auto-update", $"{manual.Count} app(s) are updated only when the server deploys an update: {string.Join(", ", desired.Where(d => d.ManualUpdates).Select(d => d.DisplayName))}.");
            if (policy.UseServerRepository) await UpdateFromRepositoryAsync(manual, ct);
            if (!policy.UseServerRepository || policy.RepositoryInternetFallback)
            {
                var results = await AutoUpdater.UpdateManagedAsync(machine: true, origin: "Auto-update", skip: manual, ct: ct);
                foreach (var r in results) Record(r.Job, r, "Auto-update");
            }
            _lastInventory = DateTimeOffset.MinValue;
        }

        // 4. Inventory.
        if (DateTimeOffset.Now - _lastInventory > TimeSpan.FromHours(Math.Max(1, policy.InventoryHours)))
        {
            _status.CurrentActivity = "Collecting inventory";
            _lastInventory = DateTimeOffset.Now;
            await SendInventoryAsync(ct);
        }
    }

    // ------------------------------------------------------------------ server repository

    /// <summary>Runs a job, installing winget packages from the server's local repository when the policy says so.</summary>
    async Task<JobResult> RunJobAsync(PackageJob job, CancellationToken ct)
    {
        var policy = _last?.Policy ?? new AgentPolicy();
        if (job.Source == PackageSource.Winget && job.Action != PackageAction.Uninstall && policy.UseServerRepository)
        {
            var viaRepo = await TryRepositoryInstallAsync(job, ct);
            if (viaRepo != null) return viaRepo;
            if (!policy.RepositoryInternetFallback)
            {
                var msg = $"{job.Name} is not in the server's repository and internet installs are disabled.";
                AuditLog.Error(job.Action.ToString(), msg);
                return new JobResult { Job = job, Success = false, ExitCode = -1, Message = msg };
            }
            AuditLog.Info(job.Action.ToString(), $"{job.Name} is not in the server repository; installing from the internet.");
        }
        return await JobRunner.RunOneAsync(job, ct);
    }

    async Task<JobResult?> TryRepositoryInstallAsync(PackageJob job, CancellationToken ct)
    {
        RepoManifestResponse? m;
        try
        {
            using var resp = await Http().GetAsync($"api/repo/manifest/{Uri.EscapeDataString(job.Id)}", ct);
            if (!resp.IsSuccessStatusCode) return null;
            m = await resp.Content.ReadFromJsonAsync<RepoManifestResponse>(Json.Options, ct);
        }
        catch { return null; }
        if (m == null) return null;

        await EnsureServerTrustedAsync(ct);
        if (!_localManifestsEnabled) _localManifestsEnabled = await PackageManager.Winget.EnableLocalManifestsAsync(ct);

        var dir = Path.Combine(AppPaths.AgentData, "manifests");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, string.Concat(m.Id.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".yaml");
        await File.WriteAllTextAsync(file, m.Manifest.Replace("{{SERVER}}", _cfg.ServerUrl!.TrimEnd('/')), ct);

        var label = string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;
        AuditLog.Info(job.Action.ToString(), $"Starting: {job.Describe()} from the server repository ({m.Version}).");
        var r = await PackageManager.Winget.InstallManifestAsync(job, file, l => AuditLog.Debug(job.Action.ToString(), $"[{label}] {l}"), ct);
        if (r.Success)
        {
            ManagedPackageStore.Machine.Upsert(new ManagedPackage { Source = job.Source, Id = job.Id, Name = label, Scope = InstallScope.Machine, Version = m.Version, InstalledBy = "SYSTEM", Origin = job.Origin });
            AuditLog.Success(job.Action.ToString(), $"{job.Action} succeeded from the server repository: {label} {m.Version}.");
        }
        else AuditLog.Error(job.Action.ToString(), $"{job.Action} from the server repository failed: {label}. {r.Message}");
        return new JobResult { Job = job, Success = r.Success, ExitCode = r.ExitCode, Message = r.Message, RebootRequired = r.RebootRequired };
    }

    async Task UpdateFromRepositoryAsync(HashSet<string> skip, CancellationToken ct)
    {
        List<RepoIndexEntry>? index;
        try { index = await Http().GetFromJsonAsync<List<RepoIndexEntry>>("api/repo/index", Json.Options, ct); }
        catch (Exception ex) { AuditLog.Warn("Auto-update", $"Could not read the server repository: {ex.Message}"); return; }
        if (index == null) return;
        var latest = index.ToDictionary(i => i.Id, i => i.Version, StringComparer.OrdinalIgnoreCase);
        foreach (var m in ManagedPackageStore.Machine.Load().Where(m => m.Source == PackageSource.Winget && !skip.Contains(m.Key)))
        {
            ct.ThrowIfCancellationRequested();
            if (!latest.TryGetValue(m.Id, out var v) || string.IsNullOrWhiteSpace(m.Version) || v == m.Version || !SemVer.IsNewer(v, m.Version)) continue;
            var job = new PackageJob { Action = PackageAction.Upgrade, Source = m.Source, Id = m.Id, Name = m.Name, Scope = InstallScope.Machine, Origin = "Auto-update" };
            var r = await TryRepositoryInstallAsync(job, ct);
            if (r != null) Record(job, r, "Auto-update");
        }
    }

    /// <summary>
    /// winget downloads installers from the server over HTTPS, so the server's (pinned) certificate is added to this
    /// computer's Trusted Root store. Only the exact certificate whose fingerprint the agent already trusts is added.
    /// </summary>
    async Task EnsureServerTrustedAsync(CancellationToken ct)
    {
        if (_trustEnsured) return;
        try
        {
            System.Security.Cryptography.X509Certificates.X509Certificate2? seen = null;
            var pin = ServerCertificate.Normalise(_cfg.Thumbprint);
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        if (cert == null || !string.Equals(ServerCertificate.Thumbprint(cert), pin, StringComparison.OrdinalIgnoreCase)) return false;
                        seen = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                        return true;
                    },
                },
            };
            using var http = new HttpClient(handler) { BaseAddress = new Uri(_cfg.ServerUrl!.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
            await http.GetAsync("api/info", ct);
            if (seen == null) return;
            using var store = new System.Security.Cryptography.X509Certificates.X509Store(System.Security.Cryptography.X509Certificates.StoreName.Root, System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);
            store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadWrite);
            if (store.Certificates.Find(System.Security.Cryptography.X509Certificates.X509FindType.FindByThumbprint, seen.Thumbprint, false).Count == 0)
            {
                store.Add(seen);
                AuditLog.Info("Agent", $"Trusted the management server's certificate ({ServerCertificate.Format(pin)}) so winget can download from the server repository.");
            }
            _trustEnsured = true;
        }
        catch (Exception ex)
        {
            AuditLog.Warn("Agent", $"Could not trust the server certificate for repository downloads: {ex.Message}");
        }
    }

    async Task VerifyPolicyAsync(CancellationToken ct)
    {
        var report = new PolicyVerifyReport
        {
            PolicyPath = _status.PolicyPath ?? "Unassigned",
            DesiredKeys = (_last?.Desired ?? new()).Select(d => d.Key).ToList(),
            ManagedKeys = ManagedPackageStore.Machine.Load().Select(m => m.Key).ToList(),
        };
        try
        {
            var r = await Http().PostAsJsonAsync("api/agent/verify", report, Json.Options, ct);
            if (r.IsSuccessStatusCode) AuditLog.Info("Agent", $"Policy verification sent: {report.PolicyPath}, {report.DesiredKeys.Count} app(s).");
        }
        catch (Exception ex) { AuditLog.Warn("Agent", $"Policy verification failed: {ex.Message}"); }
    }

    async Task SendInventoryAsync(CancellationToken ct)
    {
        var installed = await PackageManager.ListInstalledAsync(ct);
        var upgrades = (await PackageManager.ListUpgradesAsync(ct)).ToDictionary(u => u.Key, u => u.AvailableVersion);
        var report = new InventoryReport
        {
            Packages = installed.Select(p => new InstalledPackage
            {
                Source = p.Source, Id = p.Id, Name = p.Name, Version = p.Version,
                Available = upgrades.TryGetValue(p.Key, out var a) ? a : p.AvailableVersion,
                Managed = p.IsManaged,
            }).ToList(),
        };
        try
        {
            var r = await Http().PostAsJsonAsync("api/agent/inventory", report, Json.Options, ct);
            if (r.IsSuccessStatusCode) AuditLog.Info("Agent", $"Inventory sent ({report.Packages.Count} packages).");
        }
        catch (Exception ex) { AuditLog.Warn("Agent", $"Inventory upload failed: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ local pipe (tray / UI)

    async Task<PipeResponse> HandlePipeAsync(PipeRequest req, string? pipeUser)
    {
        switch (req.Type)
        {
            case "checkin":
                _checkInSignal.Release();
                return new PipeResponse { Status = Snapshot() };

            case "request" when req.Request != null:
                return new PipeResponse { SelfService = await SelfServiceAsync(req.Request, pipeUser), Status = Snapshot() };

            default:
                return new PipeResponse { Status = Snapshot() };
        }
    }

    AgentStatus Snapshot()
    {
        lock (_requests) _status.Requests = _requests.OrderByDescending(r => r.RequestedAt).Take(50).ToList();
        _status.ServerUrl = _cfg.ServerUrl;
        return _status;
    }

    async Task<SelfServiceResponse> SelfServiceAsync(SelfServiceRequest req, string? pipeUser)
    {
        req.RequestedBy = string.IsNullOrWhiteSpace(pipeUser) ? req.RequestedBy : pipeUser;
        req.Item.Scope = InstallScope.Machine;

        SelfServiceResponse resp;
        if (_status.Status != ClientStatus.Approved)
        {
            resp = new SelfServiceResponse { Decision = SelfServiceDecision.NotApproved, Message = "This computer is waiting for administrator approval on the management server." };
        }
        else
        {
            try
            {
                var r = await Http().PostAsJsonAsync("api/agent/request", req, Json.Options);
                r.EnsureSuccessStatusCode();
                resp = (await r.Content.ReadFromJsonAsync<SelfServiceResponse>(Json.Options))!;
            }
            catch (Exception ex)
            {
                resp = new SelfServiceResponse { Decision = SelfServiceDecision.Rejected, Message = $"The management server could not be reached: {Describe(ex)}" };
            }
        }

        AuditLog.Info("Self-service", $"{req.RequestedBy}: {req.Action} {req.Item.DisplayName} → {resp.Decision}. {resp.Message}");
        lock (_requests)
        {
            _requests.Insert(0, new LocalRequest { Item = req.Item, Action = req.Action, RequestedBy = req.RequestedBy, RequestedAt = DateTimeOffset.Now, Decision = resp.Decision, Message = resp.Message });
            if (_requests.Count > 100) _requests.RemoveRange(100, _requests.Count - 100);
            try { Json.WriteFile(_requestsPath, _requests); } catch { }
        }

        if (resp.Decision is SelfServiceDecision.InstallNow or SelfServiceDecision.AlreadyAssigned)
        {
            _queue.Enqueue(new AgentAction
            {
                Type = req.Action == PackageAction.Upgrade ? AgentActionType.Upgrade : req.Action == PackageAction.Uninstall ? AgentActionType.Uninstall : AgentActionType.Install,
                Item = req.Item,
                Trigger = "Self-service",
            });
            _workSignal.Release();
        }
        return resp;
    }
}
