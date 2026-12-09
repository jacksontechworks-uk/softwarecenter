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
public sealed partial class AgentService
{
    AgentConfig _cfg = AgentConfig.Load();
    HttpClient? _http;
    string? _httpFor;
    CheckInResponse? _last;
    /// <summary>The deployment restrictions version applied (confirmed to the server at the next check-in).</summary>
    string? _appliedRestrictions;
    bool _authorisationWarned;

    /// <summary>
    /// Compliance-controlled agents need recent authorisation from the server for automatic changes: if they haven't
    /// checked in for AuthorisationMinutes, they don't start new automatic installs, updates or restarts.
    /// </summary>
    bool AuthorisationExpired()
    {
        var minutes = _last?.Restrictions?.AuthorisationMinutes;
        var expired = minutes is int m && _status.LastCheckIn is { } last && DateTimeOffset.Now - last > TimeSpan.FromMinutes(m);
        if (expired && !_authorisationWarned) AuditLog.Warn("Agent", $"No check-in with the server for over {minutes} minutes: automatic installs, updates and restarts are paused until it's back.");
        _authorisationWarned = expired;
        return expired;
    }

    bool HeldByRestrictions(AgentAction action)
    {
        var r = _last?.Restrictions;
        if (r == null || action.Item == null || action.Type is not (AgentActionType.Install or AgentActionType.Upgrade or AgentActionType.Uninstall)) return false;
        return r.ManualChangesBlocked || r.SuspendedApps.Contains(action.Item.Key, StringComparer.OrdinalIgnoreCase)
               || (action.Trigger.StartsWith("Compliance", StringComparison.Ordinal) && AuthorisationExpired());
    }
    readonly AgentStatus _status = new();
    readonly ConcurrentQueue<AgentAction> _queue = new();
    readonly List<DeploymentResult> _unsent = new();
    readonly Dictionary<string, (int Count, DateTimeOffset Last)> _failures = new();
    readonly SemaphoreSlim _workSignal = new(0);
    readonly SemaphoreSlim _checkInSignal = new(0);
    volatile bool _networkChanged;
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
        // When this computer's IP address changes (new network, DHCP), drop old connections and check in soon so the
        // server shows the new address straight away instead of at the next scheduled check-in.
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            _networkChanged = true;
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(8), ct); } catch { return; }
                AuditLog.Info("Agent", $"Network address changed ({string.Join(", ", SystemInfo.IPv4Addresses())}); checking in with the server.");
                try { _checkInSignal.Release(); } catch { }
            });
        };
        _ = Task.Run(() => TrayLauncher.RunAsync(ct), ct);

        while (!ct.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(Math.Clamp(_last?.Policy.CheckInSeconds ?? 60, 15, 3600));
            try
            {
                await CheckInAsync(ct);
                _status.IdentityMismatch = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _status.ServerReachable = false;
                _status.IdentityMismatch = IsIdentityFailure(ex);
                _status.LastError = Describe(ex);
                AuditLog.Warn("Agent", $"Check-in failed: {_status.LastError}");
                delay = TimeSpan.FromSeconds(30);
                // The server may have moved to another port or interface: try its other known addresses. Each one must
                // present the same certificate, so another machine can't take over.
                try
                {
                    if (await TryKnownEndpointsAsync(ct)) { _status.IdentityMismatch = false; delay = TimeSpan.FromSeconds(1); }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch { }
            }
            try { await _checkInSignal.WaitAsync(delay, ct); } catch (OperationCanceledException) { break; }
        }

        try { await Task.WhenAll(pipe, worker); } catch { }
        AuditLog.Info("Agent", "Agent stopped.");
    }

    static bool IsIdentityFailure(Exception ex) =>
        ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException };

    static string Describe(Exception ex) => ex switch
    {
        HttpRequestException h when h.InnerException is System.Security.Authentication.AuthenticationException =>
            "The server's identity could not be verified: it presented a different certificate from the one this computer trusts. " +
            "The agent stays disconnected until an administrator enters the new server details on this computer (Server details → Change server).",
        HttpRequestException h => $"Cannot reach the server ({h.Message})",
        TaskCanceledException => "The server did not respond in time.",
        _ => ex.Message,
    };

    HttpClient Http()
    {
        var key = _cfg.ServerUrl + "|" + _cfg.Thumbprint;
        if (_http == null || _httpFor != key || _networkChanged)
        {
            // After a network change, requests may still be using the old client: let it go rather than disposing it.
            if (!_networkChanged) _http?.Dispose();
            _networkChanged = false;
            _http = ServerCertificate.CreatePinnedClient(_cfg.ServerUrl!, _cfg.Thumbprint);
            _httpFor = key;
        }
        _http.DefaultRequestHeaders.Authorization = _cfg.IsRegistered
            ? new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", $"{_cfg.AgentId}:{_cfg.Token}")
            : null;
        return _http;
    }

    /// <summary>Does this address answer as the same server (same pinned certificate)?</summary>
    async Task<bool> SameServerAsync(string url, CancellationToken ct)
    {
        try
        {
            using var http = ServerCertificate.CreatePinnedClient(url, _cfg.Thumbprint, timeout: TimeSpan.FromSeconds(8));
            using var r = await http.GetAsync("api/info", ct);
            return r.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    async Task<bool> TryKnownEndpointsAsync(CancellationToken ct)
    {
        if (!_cfg.HasServer || string.IsNullOrWhiteSpace(_cfg.Thumbprint)) return false;
        foreach (var url in _cfg.KnownEndpoints.Where(u => !string.Equals(u, _cfg.ServerUrl, StringComparison.OrdinalIgnoreCase)).Take(8))
        {
            if (!await SameServerAsync(url, ct)) continue;
            AuditLog.Warn("Agent", $"The server is not answering at {_cfg.ServerUrl}; it answered with the same identity at {url}. Using that address from now on.");
            _cfg.SwitchServerUrl(url);
            return true;
        }
        return false;
    }

    /// <summary>After a port/interface change on the server, move to the address it now prefers (same identity only).</summary>
    async Task FollowServerAddressAsync(CheckInResponse ci, CancellationToken ct)
    {
        if (ci.Endpoints.Count > 0)
        {
            var known = ci.Endpoints.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!known.SequenceEqual(_cfg.KnownEndpoints)) { _cfg.KnownEndpoints = known; _cfg.Save(); }
        }
        if (string.IsNullOrWhiteSpace(ci.PreferredUrl) || !Uri.TryCreate(ci.PreferredUrl, UriKind.Absolute, out var preferred)) return;
        var current = new Uri(_cfg.ServerUrl!);
        if (current.Port == preferred.Port) return;                     // nothing moved
        // Same host name/IP we use today, on the new port, first; then the server's own suggestions.
        var candidates = new[] { $"https://{current.Host}:{preferred.Port}", ci.PreferredUrl }.Concat(ci.Endpoints).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var url in candidates)
        {
            if (!await SameServerAsync(url, ct)) continue;
            AuditLog.Info("Agent", $"The server moved to port {preferred.Port}. Now using {url} (identity verified).");
            _cfg.SwitchServerUrl(url);
            return;
        }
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
            var reg = await Http().PostAsJsonAsync("api/agent/register", new RegisterRequest { Identity = Identity(), EnrolmentToken = _cfg.EnrolmentToken, ReplaceCode = _cfg.ReplaceCode, JoinKey = _cfg.JoinKey, PreviousCode = _cfg.Code, LastPolicyCode = _cfg.PolicyCode }, Json.Options, ct);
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
            Activity = _status.Busy ? _status.CurrentActivity : null,
            Capabilities = new List<string> { "restrictions-1", "actions-2", "runmode-1", "health-1" },
            RestrictionAck = _appliedRestrictions,
            RunMode = _cfg.EffectiveRunMode().Mode,
            RunModeSource = _cfg.EffectiveRunMode().Source,
            LocalRunModeAt = _cfg.LocalRunModeAt,
            Health = HealthList(),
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
        // Remember the policy identifier (not cleared while the server is still waiting for it to be imported).
        if (ci.PolicyCode != null && ci.PolicyCode != _cfg.PolicyCode) { _cfg.PolicyCode = ci.PolicyCode; _cfg.Save(); }
        _status.PolicyCode = ci.PolicyCode;
        _status.AwaitingPolicyCode = ci.AwaitingPolicyCode;
        _status.LastCheckIn = DateTimeOffset.Now;
        if (ci.Restrictions?.Version != _appliedRestrictions && ci.Restrictions != null && ci.Restrictions.Reasons.Count > 0)
            AuditLog.Warn("Agent", $"Deployment restrictions from the server: {string.Join("; ", ci.Restrictions.Reasons)}.");
        _appliedRestrictions = ci.Restrictions?.Version;
        ApplyServerRunMode(ci);
        _status.ServerReachable = true;
        _status.LastError = null;
        _status.Desired = ci.Desired;
        _status.SelfServiceMode = ci.Policy.SelfServiceMode;
        ChocolateyProvider.CustomSource = string.IsNullOrWhiteSpace(ci.Policy.ChocolateySource) ? null : ci.Policy.ChocolateySource;
        if (previous != ci.Status) AuditLog.Info("Agent", $"Status: {ci.Status}.");

        if (ci.Branding != null) await ApplyBrandingAsync(ci.Branding, ct);
        try { await FollowServerAddressAsync(ci, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { AuditLog.Debug("Agent", $"Address check skipped: {ex.Message}"); }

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

    /// <summary>
    /// Mirrors the server's logo and app icon (the only branding). Images are checked against the SHA-256 the server sent
    /// over the pinned connection before they are used; a server with no custom image resets this computer to the built-in one.
    /// </summary>
    async Task ApplyBrandingAsync(BrandingInfo b, CancellationToken ct)
    {
        try
        {
            if (!b.IconsOnly) return;   // older server: leave branding alone
            var current = Branding.Current;
            var logoNow = Branding.Sha256(current.ResolvedLogoPath);
            var iconNow = Branding.Sha256(current.ResolvedIconPath);
            if (Same(logoNow, b.LogoSha256) && Same(iconNow, b.IconSha256)) return;

            async Task<string?> Fetch(string url, string? sha, string? now, string name)
            {
                if (Same(now, sha)) return null;                     // unchanged: keep
                if (sha == null) return "";                          // server uses the built-in image
                var bytes = await Http().GetByteArrayAsync(url, ct);
                if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), sha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The {name} downloaded from the server failed its checksum.");
                var tmp = Path.Combine(AppPaths.AgentData, $"branding-{name}.png");
                await File.WriteAllBytesAsync(tmp, bytes, ct);
                return tmp;
            }

            var logo = await Fetch("api/branding/logo", b.LogoSha256, logoNow, "logo");
            var icon = await Fetch("api/branding/icon", b.IconSha256, iconNow, "icon");
            Branding.SaveMachine(logo, icon);
            foreach (var f in new[] { logo, icon }) if (!string.IsNullOrEmpty(f)) try { File.Delete(f); } catch { }
            AuditLog.Info("Agent", $"Branding updated from the server ({(b.LogoSha256 == null && b.IconSha256 == null ? "built-in logo and icon" : "custom logo/icon")}).");
        }
        catch (Exception ex)
        {
            AuditLog.Debug("Agent", $"Branding sync skipped: {ex.Message}");
        }

        static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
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
                Cause = r.Success ? null : r.Cause ?? Troubleshooter.Diagnose(job.Source, r.ExitCode, r.Message).Code.ToString(),
                Remediation = r.Remediation, RanAs = r.RanAs,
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

        var updated = new List<(JobResult Result, UpdateSchedule? Schedule)>();

        // Deployed updates that were postponed (the app was open) come back once their time is up.
        lock (_retry)
        {
            foreach (var r in _retry.Where(r => r.NotBefore <= DateTimeOffset.Now).ToList()) { _queue.Enqueue(r.Action); _retry.Remove(r); }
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
                case AgentActionType.Recheck:
                    // An administrator asked to re-apply the policy now: forget failure back-off, check winget, then
                    // install anything missing below (as a manual deployment: emergency suspensions still apply).
                    AuditLog.Info("Agent", $"Recheck requested ({action.Trigger}): re-applying the policy.");
                    _failures.Clear();
                    _recheck = true;
                    _lastHealthCheck = DateTimeOffset.MinValue;
                    _lastInventory = DateTimeOffset.MinValue;
                    break;
                case AgentActionType.Remediate when action.Fix != null:
                    await RemediateAsync(action, ct);
                    break;
                case AgentActionType.SetRunMode when action.RunMode != null:
                    _cfg.ServerRunMode = action.RunMode;
                    _cfg.ServerRunModeAt = DateTimeOffset.Now;
                    _cfg.Save();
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
                    if (HeldByRestrictions(action))
                    {
                        // Revalidated just before starting: a suspension (or lost authorisation) holds it; try again later.
                        AuditLog.Warn("Agent", $"{action.Type} of {action.Item.DisplayName} held: {string.Join("; ", _last?.Restrictions?.Reasons ?? new())}.");
                        lock (_retry) _retry.Add((action, DateTimeOffset.Now.AddMinutes(5)));
                        break;
                    }
                    var job = new PackageJob
                    {
                        Action = action.Type switch { AgentActionType.Uninstall => PackageAction.Uninstall, AgentActionType.Upgrade => PackageAction.Upgrade, _ => PackageAction.Install },
                        Source = action.Item.Source, Id = action.Item.Id, Name = action.Item.DisplayName,
                        Scope = InstallScope.Machine, Version = action.Item.Version, Origin = action.Trigger, AllowDowngrade = action.AllowDowngrade,
                    };
                    if ((job.Action == PackageAction.Upgrade || job.AllowDowngrade) && !await EnsureAppsClosedAsync(job, action.Item.Schedule, ct))
                    {
                        lock (_retry) _retry.Add((action, DateTimeOffset.Now.AddMinutes(Math.Max(5, action.Item.Schedule?.PromptIntervalMinutes ?? 60))));
                        break;
                    }
                    _status.CurrentActivity = job.Describe();
                    var r = await RunJobAsync(job, ct);
                    Record(job, r, action.Trigger, action.Id);
                    if ((job.Action == PackageAction.Upgrade || job.AllowDowngrade) && r.Success) updated.Add((r, action.Item.Schedule));
                    break;
            }
        }

        // Is winget working as SYSTEM? Finds (and where safe fixes) problems that would fail every job.
        await CheckHealthAsync(ct);

        // 2. Reconcile desired state: install anything assigned that is not yet managed here.
        //    A Recheck from the console is an administrator's request: it isn't held by Audit Only / automatic
        //    restrictions, only by emergency suspensions (manual changes blocked).
        var managed = ManagedPackageStore.Machine.Load().Select(m => m.Key).ToHashSet();
        var restrictions = _last.Restrictions;
        var recheck = _recheck;
        _recheck = false;
        var noAutomatic = recheck
            ? restrictions?.ManualChangesBlocked == true
            : AuthorisationExpired() || restrictions?.AutomaticChangesBlocked == true;
        foreach (var item in desired.Where(d => !managed.Contains(d.Key) && !noAutomatic && restrictions?.SuspendedApps.Contains(d.Key, StringComparer.OrdinalIgnoreCase) != true))
        {
            ct.ThrowIfCancellationRequested();
            if (_failures.TryGetValue(item.Key, out var f) && DateTimeOffset.Now - f.Last < TimeSpan.FromHours(Math.Min(24, f.Count)))
                continue;
            var job = new PackageJob { Action = PackageAction.Install, Source = item.Source, Id = item.Id, Name = item.DisplayName, Scope = InstallScope.Machine, Version = item.Version, Origin = recheck ? "Recheck" : "Assignment" };
            _status.CurrentActivity = job.Describe();
            var r = await RunJobAsync(job, ct);
            Record(job, r, recheck ? "Recheck" : "Assignment");
            if (r.Success) _failures.Remove(item.Key);
            else _failures[item.Key] = (f.Count + 1, DateTimeOffset.Now);
            await FlushResultsAsync(ct);
        }

        // 3. Keep managed software up to date (from the server repository first, then the internet).
        //    Each policy decides when: as soon as an update is found, or only in its maintenance window.
        var now = DateTime.Now;
        var windowed = desired.Where(d => !d.ManualUpdates && d.Schedule is { Timing: UpdateTiming.MaintenanceWindow }).ToList();
        var openWindows = windowed.Where(d => d.Schedule!.IsOpen(now)).Select(d => d.Schedule!.WindowKey(now) + "|" + d.Key).ToList();
        var windowPassDue = openWindows.Any(k => !_windowPasses.Contains(k));
        var intervalDue = DateTimeOffset.Now - _lastUpdateCheck > TimeSpan.FromHours(Math.Max(1, policy.UpdateCheckHours));
        if (policy.AutoUpdateManaged && restrictions?.AutomaticUpdatesBlocked != true && !AuthorisationExpired() && (intervalDue || windowPassDue))
        {
            _status.CurrentActivity = "Updating managed software";
            _lastUpdateCheck = DateTimeOffset.Now;
            foreach (var k in openWindows) _windowPasses.Add(k);
            if (_windowPasses.Count > 500) _windowPasses.Clear();
            // Apps on hold, in policies whose updates are deployed from the console, or outside their maintenance window wait.
            var manual = desired.Where(d => d.ManualUpdates).Select(d => d.Key).ToHashSet();
            var closed = windowed.Where(d => !d.Schedule!.IsOpen(now)).Select(d => d.Key).ToHashSet();
            if (manual.Count > 0) AuditLog.Info("Auto-update", $"{manual.Count} app(s) are updated only when the server deploys an update: {string.Join(", ", desired.Where(d => d.ManualUpdates).Select(d => d.DisplayName))}.");
            if (closed.Count > 0) AuditLog.Info("Auto-update", $"{closed.Count} app(s) wait for their maintenance window: {string.Join(", ", windowed.Where(d => closed.Contains(d.Key)).Select(d => $"{d.DisplayName} ({d.Schedule!.Describe()})"))}.");
            var skip = manual.Concat(closed).Concat(restrictions?.SuspendedApps ?? new()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var schedules = desired.Where(d => d.Schedule != null).GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.First().Schedule);
            var excluded = desired.Where(d => d.ExcludedVersions.Count > 0).GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.First().ExcludedVersions.ToHashSet(StringComparer.OrdinalIgnoreCase));
            bool IsExcluded(string key, string? version) => version != null && excluded.TryGetValue(key, out var ex) && ex.Contains(version);
            Task<bool> BeforeEach(PackageJob job) => EnsureAppsClosedAsync(job, schedules.GetValueOrDefault(PackageInfo.MakeKey(job.Source, job.Id)), ct);
            if (policy.UseUpdateCache)
                foreach (var r in await UpdateFromCacheAsync(skip, IsExcluded, BeforeEach, ct))
                {
                    Record(r.Job, r, "Auto-update");
                    if (r.Success) updated.Add((r, schedules.GetValueOrDefault(PackageInfo.MakeKey(r.Job.Source, r.Job.Id))));
                }
            if (policy.UseServerRepository)
                foreach (var r in await UpdateFromRepositoryAsync(skip, ct)) if (r.Success) updated.Add((r, schedules.GetValueOrDefault(PackageInfo.MakeKey(r.Job.Source, r.Job.Id))));
            if (!policy.UseServerRepository || policy.RepositoryInternetFallback)
            {
                var results = await AutoUpdater.UpdateManagedAsync(machine: true, origin: "Auto-update", skip: skip, ct: ct,
                    skipIf: u => IsExcluded(u.Key, u.AvailableVersion), beforeEach: BeforeEach);
                // Updates that failed as SYSTEM go through the same troubleshooting (fixes, Hybrid retry) as installs.
                for (var i = 0; i < results.Count; i++)
                    if (!results[i].Success && results[i].Job.Source == PackageSource.Winget)
                        results[i] = await TroubleshootAsync(results[i].Job, results[i], ct);
                foreach (var r in results)
                {
                    Record(r.Job, r, "Auto-update");
                    if (r.Success) updated.Add((r, schedules.GetValueOrDefault(PackageInfo.MakeKey(r.Job.Source, r.Job.Id))));
                }
            }
            _lastInventory = DateTimeOffset.MinValue;
        }

        // Restart if a policy asks for it after updates.
        await MaybeRestartAsync(updated, ct);

        // 4. Inventory.
        if (DateTimeOffset.Now - _lastInventory > TimeSpan.FromHours(Math.Max(1, policy.InventoryHours)))
        {
            _status.CurrentActivity = "Collecting inventory";
            _lastInventory = DateTimeOffset.Now;
            await SendInventoryAsync(ct);
        }
    }

    readonly HashSet<string> _windowPasses = new();
    bool _restartScheduled;

    /// <summary>
    /// Restarts the computer after updates when the app's policy says so: always, or only if an installer reported that
    /// a restart is needed. Signed-in users get a warning first (the longest warning any of the policies asks for).
    /// </summary>
    async Task MaybeRestartAsync(List<(JobResult Result, UpdateSchedule? Schedule)> updated, CancellationToken ct)
    {
        if (_restartScheduled || updated.Count == 0) return;
        if (_last?.Restrictions?.RestartsBlocked == true || AuthorisationExpired())
        {
            AuditLog.Warn("Agent", "A restart is needed after updates, but restarts are blocked by the server's deployment restrictions; it will be reported as pending.");
            return;
        }
        var why = updated.Where(u => u.Schedule != null && (u.Schedule.Reboot == RebootBehaviour.Always || (u.Schedule.Reboot == RebootBehaviour.IfRequired && u.Result.RebootRequired))).ToList();
        if (why.Count == 0) return;
        var sc = why[0].Schedule!;
        var minutes = Math.Clamp(why.Max(u => u.Schedule!.RebootDelayMinutes), 1, 240);
        var apps = string.Join(", ", why.Select(u => u.Result.Job.Name).Distinct());
        _restartScheduled = true;

        switch (sc.RestartTiming)
        {
            case RestartTiming.AtTime:
            {
                var now = DateTime.Now;
                var at = now.Date.AddHours(Math.Clamp(sc.RestartAtHour, 0, 23));
                if (at <= now.AddMinutes(5)) at = at.AddDays(1);
                await ScheduleRestartAsync((int)(at - now).TotalSeconds,
                    $"Your IT administrator has updated software on this computer ({apps}). It will restart at {at:HH:mm}{(at.Date != now.Date ? " tonight" : "")}. Please save your work before then.",
                    $"Restart scheduled for {at:ddd HH:mm} after updating {apps} (policy restart time).", why[0].Result.Job, ct);
                break;
            }
            case RestartTiming.AskUser:
                _ = Task.Run(() => RestartWithUserAsync(sc, minutes, apps, why[0].Result.Job, ct), ct);
                AuditLog.Info("Agent", $"A restart is needed after updating {apps}; asking the signed-in user.");
                break;
            default:
                await ScheduleRestartAsync(minutes * 60,
                    $"Your IT administrator has updated software on this computer ({apps}). It will restart in {minutes} minute(s). Please save your work.",
                    $"Restart scheduled in {minutes} minute(s) after updating {apps} (policy restart setting).", why[0].Result.Job, ct);
                break;
        }
    }

    async Task ScheduleRestartAsync(int seconds, string message, string record, PackageJob job, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("shutdown.exe", $"/r /t {Math.Clamp(seconds, 0, 315359999)} /d p:2:17 /c {ProcessRunner.Quote(message.Length > 500 ? message[..500] : message)}", ct: ct);
        var ok = r.ExitCode == 0 || r.ExitCode == 1190;      // 1190 = a shutdown is already scheduled
        if (!ok) _restartScheduled = false;
        AuditLog.Warn("Agent", ok ? record : $"Could not schedule a restart (exit code {r.ExitCode}).");
        lock (_unsent)
            _unsent.Add(new DeploymentResult
            {
                Source = job.Source, Id = job.Id, Name = "Restart", Action = PackageAction.Upgrade, Success = ok,
                Message = ok ? record : $"Could not schedule a restart (exit code {r.ExitCode}).", Trigger = "Policy restart",
            });
        try { await FlushResultsAsync(ct); } catch { }
    }

    /// <summary>Asks the signed-in user to restart; they can postpone a set number of times, then get a final countdown.</summary>
    async Task RestartWithUserAsync(UpdateSchedule sc, int warnMinutes, string apps, PackageJob job, CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < Math.Max(0, sc.RestartMaxPostpones); i++)
            {
                if (SystemInfo.ConsoleUser() == null) break;           // nobody signed in: restart after the warning
                var left = sc.RestartMaxPostpones - i;
                var answer = await AskUserAsync(new UserPrompt
                {
                    Kind = "restart",
                    Title = "Restart needed to finish updates",
                    Message = $"Your IT administrator updated {apps}. Restart now to finish, or postpone for {Minutes(sc.RestartPostponeMinutes)} ({left} postpone{(left == 1 ? "" : "s")} left).",
                    NowLabel = "Restart now",
                    LaterLabel = $"Postpone {Minutes(sc.RestartPostponeMinutes)}",
                }, TimeSpan.FromMinutes(10), ct);
                if (answer == "now")
                {
                    await ScheduleRestartAsync(30, "Restarting to finish installing updates.", $"Restarted by the user after updating {apps}.", job, ct);
                    return;
                }
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(5, sc.RestartPostponeMinutes)), ct);
            }
            var deadline = DateTimeOffset.Now.AddMinutes(warnMinutes);
            await ScheduleRestartAsync(warnMinutes * 60, $"This computer will restart at {deadline:HH:mm} to finish installing updates ({apps}). Please save your work.",
                $"Restart scheduled for {deadline:HH:mm} after updating {apps} (postpones used up).", job, ct);
            var final = await AskUserAsync(new UserPrompt
            {
                Kind = "restart", Final = true, Deadline = deadline,
                Title = "This computer will restart soon",
                Message = $"To finish installing updates ({apps}) this computer restarts at {deadline:HH:mm}. Please save your work.",
                NowLabel = "Restart now",
            }, deadline - DateTimeOffset.Now, ct);
            if (final == "now")
            {
                await ProcessRunner.RunAsync("shutdown.exe", "/a", ct: ct);       // replace the pending countdown
                await ProcessRunner.RunAsync("shutdown.exe", "/r /t 15 /d p:2:17", ct: ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _restartScheduled = false; AuditLog.Warn("Agent", $"Restart prompt failed: {ex.Message}"); }
    }

    static string Minutes(int m) => m < 60 ? $"{m} min" : m % 60 == 0 ? $"{m / 60} hour{(m >= 120 ? "s" : "")}" : $"{m / 60} h {m % 60} min";

    // ------------------------------------------------------------------ user prompts (shown by the tray icon)

    readonly Dictionary<string, TaskCompletionSource<string>> _promptWaiters = new();

    /// <summary>Shows a prompt to the signed-in user via the tray and waits for "now" / "later" (null = no answer in time).</summary>
    async Task<string?> AskUserAsync(UserPrompt prompt, TimeSpan wait, CancellationToken ct)
    {
        if (SystemInfo.ConsoleUser() == null) return null;
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_promptWaiters) _promptWaiters[prompt.Id] = tcs;
        _status.Prompt = prompt;
        try
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, ct));
            return done == tcs.Task ? tcs.Task.Result : null;
        }
        finally
        {
            lock (_promptWaiters) _promptWaiters.Remove(prompt.Id);
            if (_status.Prompt?.Id == prompt.Id) _status.Prompt = null;
        }
    }

    // ------------------------------------------------------------------ open apps during updates

    readonly Dictionary<string, (int Count, DateTimeOffset Next)> _closePrompts = new();
    readonly List<(AgentAction Action, DateTimeOffset NotBefore)> _retry = new();

    /// <summary>
    /// Before updating an app that is open: ask the user to close it (postponable a set number of times, then a final
    /// countdown), close it automatically, or wait until it isn't running, as the app's policy says.
    /// Returns false when the update should wait.
    /// </summary>
    async Task<bool> EnsureAppsClosedAsync(PackageJob job, UpdateSchedule? sc, CancellationToken ct)
    {
        List<System.Diagnostics.Process> procs;
        try { procs = AppProcesses.Find(job.Name); } catch { return true; }
        if (procs.Count == 0) return true;
        sc ??= new UpdateSchedule();
        var key = PackageInfo.MakeKey(job.Source, job.Id);
        var names = procs.Select(p => { try { return p.ProcessName + ".exe"; } catch { return "?"; } }).Distinct().ToList();
        var label = string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;

        async Task<bool> Close(string why)
        {
            AuditLog.Info("Agent", $"Closing {string.Join(", ", names)} to update {label} ({why}).");
            await AppProcesses.CloseAsync(procs, ct);
            _closePrompts.Remove(key);
            return true;
        }
        bool Defer(string why)
        {
            foreach (var p in procs) p.Dispose();
            AuditLog.Info("Agent", $"Update of {label} postponed: {why}.");
            return false;
        }

        switch (sc.CloseApps)
        {
            case CloseAppsBehaviour.DoNotClose:
                return Defer("the app is open and the policy doesn't close apps; it updates once it's closed");
            case CloseAppsBehaviour.CloseAutomatically:
                return await Close("the policy closes apps automatically");
        }

        if (SystemInfo.ConsoleUser() == null) return await Close("nobody is signed in to ask");
        var state = _closePrompts.GetValueOrDefault(key);
        if (DateTimeOffset.Now < state.Next) return Defer($"the user asked to be reminded at {state.Next:HH:mm}");

        if (state.Count < Math.Max(0, sc.PromptCount))
        {
            var answer = await AskUserAsync(new UserPrompt
            {
                Kind = "close-apps",
                Title = $"{label} needs to update",
                Message = $"{label} has an update from your IT administrator. It needs to close while it updates; you can open it again straight afterwards. Please save your work first.",
                Apps = names,
                NowLabel = "Close and update now",
                LaterLabel = $"Remind me in {Minutes(sc.PromptIntervalMinutes)}",
            }, TimeSpan.FromMinutes(3), ct);
            if (answer == "now") return await Close("the user chose to update now");
            _closePrompts[key] = (state.Count + 1, DateTimeOffset.Now.AddMinutes(Math.Max(5, sc.PromptIntervalMinutes)));
            return Defer(answer == null ? "no answer from the user" : "the user postponed it");
        }
        if (!sc.ForceAfterPrompts)
        {
            _closePrompts[key] = (state.Count, DateTimeOffset.Now.AddMinutes(Math.Max(5, sc.PromptIntervalMinutes)));
            return Defer("the app is still open (the policy doesn't force updates)");
        }
        var deadline = DateTimeOffset.Now.AddMinutes(Math.Clamp(sc.FinalPromptMinutes, 1, 120));
        await AskUserAsync(new UserPrompt
        {
            Kind = "close-apps", Final = true, Deadline = deadline,
            Title = $"{label} will close to update",
            Message = $"{label} will close at {deadline:HH:mm} to install an update from your IT administrator. Please save your work now.",
            Apps = names,
            NowLabel = "Close and update now",
        }, deadline - DateTimeOffset.Now, ct);
        return await Close("final reminder reached");
    }

    // ------------------------------------------------------------------ server update cache

    List<CacheIndexEntry>? _cacheIndex;
    DateTimeOffset _cacheIndexAt;
    static readonly Comparer<string> VersionOrder = Comparer<string>.Create((a, b) => SemVer.Compare(a, b));

    async Task<List<CacheIndexEntry>> CacheIndexAsync(CancellationToken ct)
    {
        if (_cacheIndex != null && DateTimeOffset.Now - _cacheIndexAt < TimeSpan.FromMinutes(5)) return _cacheIndex;
        try { _cacheIndex = await Http().GetFromJsonAsync<List<CacheIndexEntry>>("api/cache/index", Json.Options, ct) ?? new(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _cacheIndex = new(); }
        _cacheIndexAt = DateTimeOffset.Now;
        return _cacheIndex;
    }

    /// <summary>Installs from the server's update cache when it has the wanted version (newest, or the exact one asked for).</summary>
    async Task<JobResult?> TryCacheInstallAsync(PackageJob job, CancellationToken ct)
    {
        if (_last?.Policy.UseUpdateCache != true || job.Action == PackageAction.Uninstall) return null;
        if (job.Source is not (PackageSource.Winget or PackageSource.Chocolatey)) return null;
        var key = PackageInfo.MakeKey(job.Source, job.Id);
        var entries = (await CacheIndexAsync(ct)).Where(e => PackageInfo.MakeKey(e.Source, e.Id) == key).ToList();
        if (entries.Count == 0) return null;
        var e = string.IsNullOrWhiteSpace(job.Version)
            ? entries.OrderByDescending(x => x.Version, VersionOrder).First()
            : entries.FirstOrDefault(x => x.Version == job.Version);
        if (e == null) return null;
        if (job.Action == PackageAction.Upgrade)
        {
            var installed = ManagedPackageStore.Machine.Load().FirstOrDefault(m => m.Key == key)?.Version;
            if (installed != null && !SemVer.IsNewer(e.Version, installed)) return null;
        }
        var label = string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;
        try
        {
            if (job.Source == PackageSource.Winget)
            {
                RepoManifestResponse? m;
                using (var resp = await Http().GetAsync($"api/cache/manifest/{Uri.EscapeDataString(e.Id)}/{Uri.EscapeDataString(e.Version)}", ct))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    m = await resp.Content.ReadFromJsonAsync<RepoManifestResponse>(Json.Options, ct);
                }
                if (m == null) return null;
                await EnsureServerTrustedAsync(ct);
                if (!_localManifestsEnabled) _localManifestsEnabled = await PackageManager.Winget.EnableLocalManifestsAsync(ct);
                var dir = Path.Combine(AppPaths.AgentData, "manifests");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "cache-" + string.Concat(e.Id.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".yaml");
                await File.WriteAllTextAsync(file, m.Manifest.Replace("{{SERVER}}", _cfg.ServerUrl!.TrimEnd('/')), ct);
                AuditLog.Info(job.Action.ToString(), $"Starting: {job.Describe()} {e.Version} from the server's update cache.");
                var r = await PackageManager.Winget.InstallManifestAsync(job, file, l => AuditLog.Debug(job.Action.ToString(), $"[{label}] {l}"), ct);
                if (r.Success)
                {
                    ManagedPackageStore.Machine.Upsert(new ManagedPackage { Source = job.Source, Id = job.Id, Name = label, Scope = InstallScope.Machine, Version = e.Version, InstalledBy = "SYSTEM", Origin = job.Origin });
                    AuditLog.Success(job.Action.ToString(), $"{label} {e.Version} installed from the server's update cache.");
                }
                else AuditLog.Error(job.Action.ToString(), $"Install from the update cache failed: {label} {e.Version}. {r.Message}");
                return new JobResult { Job = job, Success = r.Success, ExitCode = r.ExitCode, Message = r.Message + " (from the server's update cache)", RebootRequired = r.RebootRequired };
            }

            // Chocolatey: fetch the .nupkg over the pinned connection, check its hash, install from a local folder source.
            var bytes = await Http().GetByteArrayAsync($"api/cache/nupkg/{Uri.EscapeDataString(e.Id)}/{Uri.EscapeDataString(e.Version)}", ct);
            if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), e.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                AuditLog.Warn(job.Action.ToString(), $"{label} {e.Version} from the update cache failed its checksum; using the normal source instead.");
                return null;
            }
            var folder = Path.Combine(AppPaths.AgentData, "cache", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(folder, $"{e.Id}.{e.Version}.nupkg".ToLowerInvariant()), bytes, ct);
                var local = new PackageJob
                {
                    Action = job.Action, Source = job.Source, Id = job.Id, Name = job.Name, Scope = InstallScope.Machine,
                    Version = e.Version, AllowDowngrade = job.AllowDowngrade, Origin = job.Origin, SourceOverride = folder,
                };
                AuditLog.Info(job.Action.ToString(), $"Starting: {job.Describe()} {e.Version} from the server's update cache.");
                var r = await JobRunner.RunOneAsync(local, ct);
                r.Job = job;
                r.Message += " (from the server's update cache)";
                return r;
            }
            finally { try { Directory.Delete(folder, true); } catch { } }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AuditLog.Warn(job.Action.ToString(), $"Update cache unavailable for {label} ({ex.Message}); using the normal source.");
            return null;
        }
    }

    /// <summary>Updates managed apps for which the server's update cache holds a newer version.</summary>
    async Task<List<JobResult>> UpdateFromCacheAsync(HashSet<string> skip, Func<string, string?, bool> excluded, Func<PackageJob, Task<bool>> before, CancellationToken ct)
    {
        var results = new List<JobResult>();
        var index = await CacheIndexAsync(ct);
        if (index.Count == 0) return results;
        foreach (var m in ManagedPackageStore.Machine.Load().Where(m => m.Source is PackageSource.Winget or PackageSource.Chocolatey && !skip.Contains(m.Key)))
        {
            ct.ThrowIfCancellationRequested();
            var newest = index.Where(e => PackageInfo.MakeKey(e.Source, e.Id) == m.Key).Select(e => e.Version).OrderByDescending(v => v, VersionOrder).FirstOrDefault();
            if (newest == null || string.IsNullOrWhiteSpace(m.Version) || !SemVer.IsNewer(newest, m.Version) || excluded(m.Key, newest)) continue;
            var job = new PackageJob { Action = PackageAction.Upgrade, Source = m.Source, Id = m.Id, Name = m.Name, Scope = InstallScope.Machine, Origin = "Auto-update" };
            if (!await before(job)) continue;
            var r = await TryCacheInstallAsync(job, ct);
            if (r != null) results.Add(r);
        }
        return results;
    }

    // ------------------------------------------------------------------ server repository

    /// <summary>Runs a job, installing winget packages from the server's local repository when the policy says so.</summary>
    /// <summary>Runs a job in the computer's run mode; if it fails, works out why, fixes what it safely can and retries.</summary>
    async Task<JobResult> RunJobAsync(PackageJob job, CancellationToken ct)
    {
        var r = await RunJobOnceAsync(job, ct);
        return r.Success ? r : await TroubleshootAsync(job, r, ct);
    }

    async Task<JobResult> RunJobOnceAsync(PackageJob job, CancellationToken ct, bool? userSession = null)
    {
        var inUserSession = job.Source == PackageSource.Winget && (userSession ?? _cfg.EffectiveRunMode().Mode == AgentRunMode.UserSession);
        if (inUserSession)
        {
            // User session mode: winget runs as the signed-in user (cache and repository installs aren't used).
            var u = await JobRunner.RunOneAsync(job, ct, inUserSession: true);
            u.RanAs = "UserSession";
            return u;
        }
        var policy = _last?.Policy ?? new AgentPolicy();
        var viaCache = await TryCacheInstallAsync(job, ct);
        if (viaCache != null) return viaCache;
        if (job.Source == PackageSource.Winget && job.Action != PackageAction.Uninstall && policy.UseServerRepository && !job.AllowDowngrade)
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
        var sys = await JobRunner.RunOneAsync(job, ct);
        sys.RanAs = "System";
        return sys;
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

    async Task<List<JobResult>> UpdateFromRepositoryAsync(HashSet<string> skip, CancellationToken ct)
    {
        var results = new List<JobResult>();
        List<RepoIndexEntry>? index;
        try { index = await Http().GetFromJsonAsync<List<RepoIndexEntry>>("api/repo/index", Json.Options, ct); }
        catch (Exception ex) { AuditLog.Warn("Auto-update", $"Could not read the server repository: {ex.Message}"); return results; }
        if (index == null) return results;
        var latest = index.ToDictionary(i => i.Id, i => i.Version, StringComparer.OrdinalIgnoreCase);
        foreach (var m in ManagedPackageStore.Machine.Load().Where(m => m.Source == PackageSource.Winget && !skip.Contains(m.Key)))
        {
            ct.ThrowIfCancellationRequested();
            if (!latest.TryGetValue(m.Id, out var v) || string.IsNullOrWhiteSpace(m.Version) || v == m.Version || !SemVer.IsNewer(v, m.Version)) continue;
            var job = new PackageJob { Action = PackageAction.Upgrade, Source = m.Source, Id = m.Id, Name = m.Name, Scope = InstallScope.Machine, Origin = "Auto-update" };
            var r = await TryRepositoryInstallAsync(job, ct);
            if (r != null) { Record(job, r, "Auto-update"); results.Add(r); }
        }
        return results;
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

            case "prompt" when req.PromptId != null:
                lock (_promptWaiters)
                    if (_promptWaiters.TryGetValue(req.PromptId, out var waiter)) waiter.TrySetResult(req.Answer ?? "later");
                AuditLog.Info("Agent", $"{pipeUser ?? "A user"} answered an update prompt: {req.Answer}.");
                return new PipeResponse { Status = Snapshot() };

            case "runmode" when req.RunMode != null:
                if (!req.CallerIsAdmin)
                    return new PipeResponse { Ok = false, Error = "Changing the run mode needs an administrator (run Software Centre as administrator).", Status = Snapshot() };
                if (_cfg.RunModeLocked)
                    return new PipeResponse { Ok = false, Error = "The run mode is locked by the management server. Ask your administrator to change it on the Computers page.", Status = Snapshot() };
                _cfg.LocalRunMode = req.RunMode;
                _cfg.LocalRunModeAt = DateTimeOffset.Now;
                _cfg.Save();
                AuditLog.Info("Agent", $"{pipeUser ?? "An administrator"} set the agent run mode to {req.RunMode} on this computer.");
                _failures.Clear();
                _checkInSignal.Release();
                _workSignal.Release();
                return new PipeResponse { Status = Snapshot() };

            default:
                return new PipeResponse { Status = Snapshot() };
        }
    }

    AgentStatus Snapshot()
    {
        lock (_requests) _status.Requests = _requests.OrderByDescending(r => r.RequestedAt).Take(50).ToList();
        _status.ServerUrl = _cfg.ServerUrl;
        _status.Thumbprint = _cfg.Thumbprint;
        _status.KnownEndpoints = _cfg.KnownEndpoints.ToList();
        (_status.RunMode, _status.RunModeSource) = _cfg.EffectiveRunMode();
        _status.RunModeLocked = _cfg.RunModeLocked;
        _status.Health = HealthList();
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
