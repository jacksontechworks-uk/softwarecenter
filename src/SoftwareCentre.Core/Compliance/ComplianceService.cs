using System.Security.Cryptography;
using System.Text;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Compliance;

/// <summary>
/// The compliance framework on the server: Compliance Policies and their assignments, continuous assessment, deployment
/// rings and rollouts, failure protection, exceptions, emergency suspensions and history. Runs in the server service
/// (the console doesn't need to be open). State is kept in ServerData\compliance.json.
///
/// Lock order: the server store's lock may be held when calling in here (check-in gating), so code in here never calls
/// the store while holding its own lock.
/// </summary>
public sealed class ComplianceService : IDeploymentAuthority
{
    readonly object _gate = new();
    readonly string _path;
    readonly ServerStore _store;
    readonly Func<LinuxManager?> _linux;
    readonly NotificationHub? _hub;
    ComplianceState _state;
    volatile bool _evaluate = true;
    string _evaluateReason = "start-up";
    DateTimeOffset _lastEvaluation = DateTimeOffset.MinValue;
    DateTimeOffset _lastSave = DateTimeOffset.MinValue;
    string _lastAssessmentHash = "";
    public string EngineStatus { get; private set; } = "Starting";
    public DateTimeOffset? LastRun { get; private set; }
    public string? LastError { get; private set; }

    public static string StatePath => Path.Combine(AppPaths.ServerData, "compliance.json");

    public ComplianceService(ServerStore store, Func<LinuxManager?> linux, NotificationHub? hub, string? path = null)
    {
        _store = store;
        _linux = linux;
        _hub = hub;
        _path = path ?? StatePath;
        _state = Json.ReadFile<ComplianceState>(_path) ?? new ComplianceState();
        _state.Policies.ForEach(EnsureCode);
    }

    void Save() { Json.WriteFile(_path, _state); _lastSave = DateTimeOffset.Now; }
    T Locked<T>(Func<T> f) { lock (_gate) return f(); }
    static T Clone<T>(T v) => Json.Deserialize<T>(Json.Serialize(v))!;

    void EnsureCode(CompliancePolicy p)
    {
        if (!string.IsNullOrEmpty(p.Code)) return;
        const string chars = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        string code;
        do code = "CMP-" + new string(Enumerable.Range(0, 6).Select(_ => chars[RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
        while (_state.Policies.Any(x => x.Code == code));
        p.Code = code;
    }

    public void RequestEvaluation(string reason)
    {
        _evaluateReason = reason;
        _evaluate = true;
    }

    // ================================================================== reads

    public List<CompliancePolicy> PoliciesSnapshot() => Locked(() => Clone(_state.Policies));
    public List<EmergencySuspension> ActiveSuspensions() => Locked(() => _state.Suspensions.Where(s => s.IsActive).Select(Clone).ToList());

    public ComplianceInput Input(DateTimeOffset? now = null)
    {
        // Store snapshots first (outside our lock), then our own data.
        var nodes = _store.PoliciesSnapshot();
        var clients = _store.ClientsSnapshot();
        var hosts = _store.LinuxHostsSnapshot();
        var busy = (_linux()?.Ops.List() ?? new()).Where(o => o.IsRunning).Select(o => o.HostId).ToHashSet();
        lock (_gate)
        {
            return new ComplianceInput
            {
                Nodes = nodes, Clients = clients, Hosts = hosts, Policies = Clone(_state.Policies), Exceptions = Clone(_state.Exceptions),
                Rollouts = Clone(_state.Rollouts), Detections = _state.Detections.GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.First()),
                BusyEndpoints = busy, Now = now ?? DateTimeOffset.Now,
            };
        }
    }

    public ComplianceSnapshot Snapshot()
    {
        var acks = AckStatuses();
        lock (_gate)
        {
            var cutoff = DateTimeOffset.Now.AddDays(-30);
            return new ComplianceSnapshot
            {
                Policies = Clone(_state.Policies),
                Assessments = Clone(_state.Assessments),
                Rollouts = Clone(_state.Rollouts.Where(r => !r.IsClosed || (r.CompletedAt ?? r.DiscoveredAt) > cutoff).ToList()),
                Exceptions = Clone(_state.Exceptions),
                Suspensions = Clone(_state.Suspensions),
                History = Clone(_state.History.Where(h => h.At > DateTimeOffset.Now.AddDays(-90)).ToList()),
                Revisions = _state.Revisions.Select(r => new PolicyRevision { PolicyId = r.PolicyId, Revision = r.Revision, At = r.At, By = r.By, Summary = r.Summary }).ToList(),
                Simulations = Clone(_state.Simulations.TakeLast(100).ToList()),
                Acks = acks,
                EngineStatus = EngineStatus,
                LastRun = LastRun,
                LastError = LastError,
                Throttle = _state.Throttle is { } t && t.Until > DateTimeOffset.Now ? Clone(t) : null,
                DeletedPolicyNames = new(_state.DeletedPolicyNames),
            };
        }
    }

    // ================================================================== IDeploymentAuthority (called by the store and the Linux manager)

    public GateResult Check(GateRequest r, IReadOnlyList<PolicyNode> nodes)
    {
        List<CompliancePolicy> policies;
        List<EmergencySuspension> suspensions;
        lock (_gate)
        {
            policies = _state.Policies.ToList();
            suspensions = _state.Suspensions.Where(s => s.IsActive).ToList();
        }
        return DeploymentGate.Check(r, nodes, policies, suspensions);
    }

    public HashSet<string> SuspendedApps() => Locked(() => DeploymentGate.SuspendedApps(_state.Suspensions));

    public CompliancePolicy? ActiveFor(IReadOnlyList<PolicyNode> nodes, string? placementId, bool linux)
    {
        var id = ComplianceEngine.Resolve(nodes, placementId, linux).CompliancePolicyId;
        return Locked(() => _state.Policies.FirstOrDefault(p => p.Id == id && p.Enabled));
    }

    /// <summary>Name of the enabled Compliance Policy with this id (the Operating Policy's update settings are locked), or null.</summary>
    public string? LockingPolicyName(string? compliancePolicyId) =>
        compliancePolicyId == null ? null : Locked(() => _state.Policies.FirstOrDefault(p => p.Id == compliancePolicyId && p.Enabled)?.Name);

    public string? PolicyName(string? id) => id == null ? null : Locked(() => _state.Policies.FirstOrDefault(p => p.Id == id)?.Name);

    /// <summary>Linux check frequency under compliance: often enough to keep inventory within the policy's maximum age.</summary>
    public int? LinuxCheckHours(IReadOnlyList<PolicyNode> nodes, string? placementId)
    {
        var cp = ActiveFor(nodes, placementId, linux: true);
        return cp == null ? null : Math.Clamp(cp.Availability.MaxInventoryHours / 4, 1, 24);
    }

    public void RecordRestriction(string clientId, string version, bool capable, string? ackVersion)
    {
        lock (_gate)
        {
            var a = _state.Acks.FirstOrDefault(x => x.ClientId == clientId);
            if (a == null) _state.Acks.Add(a = new RestrictionAck { ClientId = clientId });
            if (capable && ackVersion != null && ackVersion == a.Version) { a.AckVersion = ackVersion; a.AckAt = DateTimeOffset.Now; }
            if (a.Version != version) { a.Version = version; a.SentAt = DateTimeOffset.Now; }
            a.Capable = capable;
        }
    }

    public void OnResults(string clientId, IReadOnlyList<DeploymentResult> results)
    {
        var changed = false;
        lock (_gate)
        {
            foreach (var r in results.Where(r => r.ActionId != null))
                foreach (var ro in _state.Rollouts.Where(x => !x.IsClosed))
                    foreach (var o in ro.Outcomes.Where(o => o.EndpointId == clientId && o.ActionId == r.ActionId))
                    {
                        o.State = r.Success ? OutcomeState.Succeeded : OutcomeState.Failed;
                        o.FinishedAt = DateTimeOffset.Now;
                        o.Message = r.Success ? "Installed; waiting for inventory to verify the version" : r.Message;
                        o.Verified = false;
                        changed = true;
                    }
            if (changed) Save();
        }
        RequestEvaluation("deployment results");
    }

    public void OnInventory(string clientId) => RequestEvaluation("inventory");

    // ================================================================== background loop

    public async Task RunAsync(CancellationToken ct)
    {
        EngineStatus = "Running";
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                var due = DateTimeOffset.Now - _lastEvaluation > TimeSpan.FromMinutes(10);
                if ((_evaluate && DateTimeOffset.Now - _lastEvaluation > TimeSpan.FromSeconds(45)) || due)
                {
                    _evaluate = false;
                    await EvaluateAllAsync(_evaluateReason, ct);
                }
                ProcessExpiries();
                await ProcessRolloutsAsync(ct);
                EngineStatus = "Running";
                LastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                LastError = ex.Message;
                EngineStatus = "Error";
                AuditLog.Error("Compliance", $"Compliance engine error: {ex.Message}");
            }
        }
        EngineStatus = "Stopped";
    }

    /// <summary>Assesses every Compliance Policy against current data and records detections, results and history.</summary>
    public Task EvaluateAllAsync(string reason, CancellationToken ct = default, TaskHandle? task = null)
    {
        var input = Input();
        var observed = new List<Detection>();
        var results = input.Policies.Select(p => ComplianceEngine.Assess(p, input, observed)).ToList();
        lock (_gate)
        {
            // Detections: keep first-seen dates for outstanding requirements; forget satisfied ones.
            var keep = observed.GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.First());
            var existing = _state.Detections.ToDictionary(d => d.Key);
            _state.Detections = keep.Values.Select(o => existing.TryGetValue(o.Key, out var e) ? new Detection { Key = e.Key, FirstDetected = e.FirstDetected, Version = o.Version, LastSeen = o.LastSeen } : o).ToList();
            _state.Assessments = results;
            foreach (var a in results)
            {
                var policy = _state.Policies.FirstOrDefault(p => p.Id == a.PolicyId);
                var last = _state.History.LastOrDefault(h => h.PolicyId == a.PolicyId);
                var point = new HistoryPoint
                {
                    PolicyId = a.PolicyId, At = a.At, Revision = a.Revision, Status = a.Status, Total = a.Total, Compliant = a.Compliant, NonCompliant = a.NonCompliant,
                    Pending = a.Pending, Unknown = a.Unknown, Exempt = a.Exempt, NotEvaluated = a.NotEvaluated, Percent = a.Percent, Coverage = a.Coverage, Mode = policy?.Mode ?? EnforcementMode.AuditOnly,
                };
                if (last == null || a.At - last.At > TimeSpan.FromHours(1) || last.Status != point.Status || last.NonCompliant != point.NonCompliant || last.Compliant != point.Compliant || last.Total != point.Total)
                    _state.History.Add(point);
            }
            if (_state.History.Count > 20000) _state.History.RemoveRange(0, _state.History.Count - 20000);
            CreateRollouts(input, results);
            var hash = Json.Serialize(results.Select(r => new { r.PolicyId, r.Status, e = r.Endpoints.Select(e => new { e.EndpointId, e.Status, a = e.Apps.Count(x => x.Status != ComplianceStatus.Compliant) }) }));
            if (hash != _lastAssessmentHash || DateTimeOffset.Now - _lastSave > TimeSpan.FromMinutes(10))
            {
                _lastAssessmentHash = hash;
                Save();
            }
        }
        _lastEvaluation = DateTimeOffset.Now;
        LastRun = _lastEvaluation;
        task?.Info($"Assessed {results.Count} Compliance Policies ({results.Sum(r => r.Total)} endpoint assessments) — {reason}.");
        task?.Result($"{results.Count} policies assessed: {results.Sum(r => r.NonCompliant)} non-compliant, {results.Sum(r => r.Pending)} pending, {results.Sum(r => r.Unknown + r.NotEvaluated)} unknown.");
        return Task.CompletedTask;
    }

    void ProcessExpiries()
    {
        var reassess = false;
        lock (_gate)
        {
            foreach (var x in _state.Exceptions.Where(x => !x.ExpiryProcessed && x.RevokedAt == null && !x.Indefinite && x.ExpiresAt <= DateTimeOffset.Now))
            {
                x.ExpiryProcessed = true;
                reassess = true;
                AuditLog.Warn("Compliance", $"Exception {x.Id} ({x.Describe}) expired; reassessing.");
            }
            foreach (var s in _state.Suspensions.Where(s => s.IsActive && s.ReviewAt <= DateTimeOffset.Now && !s.ReviewNotified))
            {
                s.ReviewNotified = true;
                _hub?.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Warning, $"Emergency suspension {s.Id} is due for review", $"{s.Describe}: {s.Reason}. Deployments stay suspended until an administrator resumes them.");
                AuditLog.Warn("Compliance", $"Emergency suspension {s.Id} reached its review date; it stays active until resumed.");
                reassess = true;
            }
            if (reassess) Save();
        }
        if (reassess) RequestEvaluation("exception expiry or suspension review");
    }

    // ================================================================== rollouts

    static string Provider(EndpointAssessment e, AppAssessment a) =>
        e.Linux ? (e.Os ?? "Linux") : a.Key.StartsWith("chocolatey:", StringComparison.OrdinalIgnoreCase) ? "Chocolatey" : "winget";

    /// <summary>Creates a rollout per application/version/provider needing an update (all modes, so Audit Only shows what would be deployed).</summary>
    void CreateRollouts(ComplianceInput input, List<PolicyAssessment> results)
    {
        foreach (var a in results)
        {
            var policy = _state.Policies.FirstOrDefault(p => p.Id == a.PolicyId);
            if (policy == null) continue;
            var needs = a.Endpoints.SelectMany(e => e.Apps.Where(x => x.Target != null && x.Installed != null && !x.AuditOnlyRule && x.Status is ComplianceStatus.Pending or ComplianceStatus.NonCompliant)
                .Select(x => (e, x))).GroupBy(t => (t.x.Key, t.x.Target!, Provider(t.e, t.x), t.e.Linux));
            foreach (var g in needs)
            {
                var (key, target, provider, linux) = g.Key;
                var existing = _state.Rollouts.FirstOrDefault(r => r.PolicyId == policy.Id && r.AppKey == key && r.TargetVersion == target && r.Provider == provider && !r.IsClosed);
                if (existing == null)
                {
                    var first = g.First();
                    var rule = policy.Scope.Rules.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
                    var (source, id) = SplitKey(key);
                    // Keys are lower-case: use the package id as the provider reports it.
                    if (!linux)
                        id = input.Clients.Where(c => g.Any(t => t.e.EndpointId == c.Id)).SelectMany(c => c.Inventory)
                                 .FirstOrDefault(p => PackageInfo.MakeKey(p.Source, p.Id) == key)?.Id ?? id;
                    existing = new Rollout
                    {
                        PolicyId = policy.Id, Linux = linux, Provider = provider, AppKey = key, AppId = id, Source = source, AppName = first.x.Name, TargetVersion = target,
                        ApprovalRequired = rule?.Behaviour == AppBehaviour.RequireApproval || policy.Rings.FirstOrDefault()?.RequireApproval == true,
                        Rings = policy.Rings.Select(r => new RingProgress { RingId = r.Id }).ToList(),
                    };
                    existing.State = existing.ApprovalRequired ? RolloutState.AwaitingApproval : RolloutState.Discovered;
                    _state.Rollouts.Add(existing);
                    // Older versions of the same app still in progress are superseded for endpoints not yet started.
                    foreach (var old in _state.Rollouts.Where(r => r != existing && r.PolicyId == policy.Id && r.AppKey == key && r.Provider == provider && !r.IsClosed
                                                                   && VersionComparer.Compare(r.TargetVersion, target, linux ? FamilyOf(input, g.First().e.EndpointId) : null) < 0))
                    {
                        if (old.Outcomes.Any(o => o.State is OutcomeState.Dispatched or OutcomeState.Running)) { old.StateNote = $"Newer version {target} found; finishing what's already running"; continue; }
                        old.State = RolloutState.Superseded;
                        old.SupersededBy = existing.Id;
                        old.CompletedAt = DateTimeOffset.Now;
                        AuditLog.Info("Compliance", $"Rollout {old.Id} ({old.AppName} {old.TargetVersion}) superseded by {existing.Id} ({target}). Compliance deadlines keep their original detection dates.");
                    }
                    AuditLog.Info("Compliance", $"Rollout {existing.Id}: {existing.AppName} {target} ({provider}) discovered for \"{policy.Name}\"{(existing.ApprovalRequired ? ", awaiting approval" : "")}.");
                }
                foreach (var (e, x) in g)
                {
                    if (existing.Outcomes.Any(o => o.EndpointId == e.EndpointId)) continue;
                    existing.Outcomes.Add(new RolloutOutcome { EndpointId = e.EndpointId, EndpointName = e.Name, Linux = e.Linux, RingId = e.RingId ?? "" });
                }
            }
            // Endpoints whose requirement disappeared (updated elsewhere, excluded, moved) are skipped.
            foreach (var r in _state.Rollouts.Where(r => r.PolicyId == policy.Id && !r.IsClosed))
                foreach (var o in r.Outcomes.Where(o => o.State is OutcomeState.Pending or OutcomeState.Held))
                {
                    var ep = a.Endpoints.FirstOrDefault(e => e.EndpointId == o.EndpointId);
                    var app = ep?.Apps.FirstOrDefault(x => string.Equals(x.Key, r.AppKey, StringComparison.OrdinalIgnoreCase));
                    if (ep == null) { o.State = OutcomeState.Skipped; o.Message = "No longer in this Compliance Policy's scope"; }
                    else if (app == null || app.Status == ComplianceStatus.Compliant) { o.State = OutcomeState.Skipped; o.Message = "Already up to date"; }
                    else if (app.Status == ComplianceStatus.Exempt) { o.State = OutcomeState.Skipped; o.Message = "Exempt (approved exception)"; }
                    else if (ep.RingId != null && ep.RingId != o.RingId) o.RingId = ep.RingId;
                }
        }
    }

    static PackageFamily? FamilyOf(ComplianceInput input, string hostId) => input.Hosts.FirstOrDefault(h => h.Id == hostId)?.Os.Family;

    static (PackageSource, string) SplitKey(string key)
    {
        var i = key.IndexOf(':');
        var src = i > 0 && Enum.TryParse<PackageSource>(key[..i], true, out var s) ? s : PackageSource.Winget;
        return (src, i > 0 ? key[(i + 1)..] : key);
    }

    /// <summary>One pass of the rollout scheduler (also used by the automated tests).</summary>
    public async Task ProcessRolloutsAsync(CancellationToken ct)
    {
        var nodes = _store.PoliciesSnapshot();
        var clients = _store.ClientsSnapshot().ToDictionary(c => c.Id);
        var hosts = _store.LinuxHostsSnapshot().ToDictionary(h => h.Id);
        var linux = _linux();
        var running = (linux?.Ops.List() ?? new()).Where(o => o.IsRunning).Select(o => o.HostId).ToHashSet();
        var now = DateTimeOffset.Now;
        var windowsDispatch = new List<(string ClientId, AgentAction Action)>();
        var linuxDispatch = new List<(string HostId, string Package, string RolloutId, string Trigger)>();
        var notify = new List<(string Title, string Body)>();
        lock (_gate)
        {
            var suspensions = _state.Suspensions.Where(s => s.IsActive).ToList();
            foreach (var r in _state.Rollouts.Where(r => !r.IsClosed))
            {
                var policy = _state.Policies.FirstOrDefault(p => p.Id == r.PolicyId);
                if (policy == null) { r.State = RolloutState.Cancelled; r.StateNote = "Compliance Policy deleted"; r.CompletedAt = now; continue; }

                // Windows outcomes: dispatched actions the agent has collected are running; stalled ones go back to pending.
                foreach (var o in r.Outcomes.Where(o => !o.Linux && o.State == OutcomeState.Dispatched && o.ActionId != null))
                {
                    if (clients.TryGetValue(o.EndpointId, out var c) && c.PendingActions.All(a => a.Id != o.ActionId)) { o.State = OutcomeState.Running; o.Message = "Sent to the agent"; }
                    else if (!clients.ContainsKey(o.EndpointId)) { o.State = OutcomeState.Skipped; o.Message = "Computer removed"; }
                }
                foreach (var o in r.Outcomes.Where(o => o.State == OutcomeState.Running && !o.Linux && o.LastAttemptAt < now.AddHours(-8)))
                {
                    o.State = OutcomeState.Pending;
                    o.Message = "No result from the agent after 8 hours; will be sent again (not counted as a failure)";
                }
                // Verify Windows successes against inventory.
                foreach (var o in r.Outcomes.Where(o => !o.Linux && o.State == OutcomeState.Succeeded && !o.Verified))
                {
                    if (!clients.TryGetValue(o.EndpointId, out var c) || c.InventoryAt == null || c.InventoryAt < o.FinishedAt) continue;
                    var inv = c.Inventory.FirstOrDefault(p => string.Equals(PackageInfo.MakeKey(p.Source, p.Id), r.AppKey, StringComparison.OrdinalIgnoreCase));
                    if (inv?.Version != null && VersionComparer.Compare(inv.Version, r.TargetVersion, null) >= 0) { o.Verified = true; o.VerifiedVersion = inv.Version; o.Message = $"Verified: {inv.Version} installed"; }
                    else { o.State = OutcomeState.Failed; o.Message = $"The installer reported success but the inventory shows {inv?.Version ?? "not installed"}"; }
                }

                // Mode, enablement, approval, pause.
                if (!policy.Enabled) { r.StateNote = "Compliance Policy disabled"; SetState(r, RolloutState.Paused, false); continue; }
                if (policy.Mode != EnforcementMode.Automatic)
                {
                    r.StateNote = policy.Mode == EnforcementMode.AuditOnly ? "Audit Only: identified, not deployed" : "Enforcement temporarily suspended";
                    if (r.State is not (RolloutState.AwaitingApproval)) r.State = RolloutState.Discovered;
                    continue;
                }
                if (r.ApprovalRequired && r.ApprovedAt == null) { r.State = RolloutState.AwaitingApproval; r.StateNote = "Waiting for administrator approval"; continue; }
                if (r.Paused) { r.State = RolloutState.Paused; continue; }

                // Ring progression.
                var basis = r.ApprovedAt ?? r.DiscoveredAt;
                RingProgress? current = null;
                for (var i = 0; i < r.Rings.Count; i++)
                {
                    var rp = r.Rings[i];
                    var ring = policy.Rings.FirstOrDefault(x => x.Id == rp.RingId);
                    if (ring == null) { rp.State = RingStageState.Skipped; continue; }
                    if (rp.State is RingStageState.Completed or RingStageState.Skipped) continue;
                    var members = r.Outcomes.Where(o => o.RingId == ring.Id).ToList();
                    var prev = i == 0 ? null : r.Rings[i - 1];
                    var prevRing = prev == null ? null : policy.Rings.FirstOrDefault(x => x.Id == prev.RingId);
                    // Eligibility: the delay, and the previous ring done (criteria, observation, manual promotion).
                    var eligibleAt = basis.AddHours(ring.DelayHours);
                    if (prev != null && prev.State != RingStageState.Completed && prev.State != RingStageState.Skipped) { rp.State = RingStageState.Waiting; rp.Note = $"Waiting for {prevRing?.Name ?? "the previous ring"}"; current ??= rp; break; }
                    if (prev != null && prevRing?.ManualPromotion == true && rp.PromotedAt == null) { rp.State = RingStageState.Waiting; rp.Note = "Waiting for manual promotion"; SetState(r, RolloutState.AwaitingPromotion); current = rp; break; }
                    if (now < eligibleAt) { rp.State = RingStageState.Waiting; rp.EligibleAt = eligibleAt; rp.Note = $"Eligible {eligibleAt:ddd dd MMM HH:mm}"; SetState(r, RolloutState.WaitingForRing); current = rp; break; }
                    rp.EligibleAt ??= eligibleAt;
                    if (members.Count == 0) { rp.State = RingStageState.Skipped; rp.Note = "No computers in this ring"; rp.CompletedAt = now; continue; }
                    rp.StartedAt ??= now;
                    var done = members.Count(o => o.State is OutcomeState.Succeeded or OutcomeState.Failed or OutcomeState.Skipped);
                    var ok = members.Count(o => o.State == OutcomeState.Succeeded);
                    var completed = members.Count(o => o.State is OutcomeState.Succeeded or OutcomeState.Failed);
                    var criteria = ok >= Math.Min(ring.MinSuccess, members.Count(o => o.State != OutcomeState.Skipped)) && completed >= Math.Min(ring.MinSamples, members.Count(o => o.State != OutcomeState.Skipped)) && done == members.Count;
                    if (criteria)
                    {
                        rp.CriteriaMetAt ??= now;
                        if (now < rp.CriteriaMetAt.Value.AddHours(ring.ObservationHours)) { rp.State = RingStageState.Observing; rp.Note = $"Observing until {rp.CriteriaMetAt.Value.AddHours(ring.ObservationHours):ddd HH:mm}"; SetState(r, RolloutState.Observing); current = rp; break; }
                        rp.State = RingStageState.Completed;
                        rp.CompletedAt = now;
                        rp.Note = $"{ok} succeeded, {members.Count(o => o.State == OutcomeState.Failed)} failed";
                        continue;
                    }
                    if (ok < ring.MinSuccess && done == members.Count && members.Count(o => o.State != OutcomeState.Skipped) < ring.MinSuccess)
                        rp.Note = $"Needs {ring.MinSuccess} successful installs; only {members.Count(o => o.State != OutcomeState.Skipped)} computer(s) in the ring — promote manually";
                    rp.State = RingStageState.Deploying;
                    current = rp;
                    SetState(r, RolloutState.Deploying);
                    DispatchRing(r, policy, ring, members, nodes, clients, hosts, running, suspensions, now, windowsDispatch, linuxDispatch);
                    break;
                }
                if (current == null && r.Rings.All(x => x.State is RingStageState.Completed or RingStageState.Skipped))
                {
                    var outstanding = r.Outcomes.Where(o => o.State is OutcomeState.Pending or OutcomeState.Held).ToList();
                    if (outstanding.Count == 0)
                    {
                        r.State = RolloutState.Completed;
                        r.CompletedAt = now;
                        r.StateNote = $"{r.Succeeded} succeeded, {r.FailedCount} failed";
                        AuditLog.Success("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}) completed: {r.StateNote}.");
                    }
                    else
                    {
                        // Late joiners (computers added after their ring finished) still get the update.
                        var ringOf = outstanding.GroupBy(o => o.RingId);
                        foreach (var grp in ringOf)
                            if (policy.Rings.FirstOrDefault(x => x.Id == grp.Key) is { } ring)
                                DispatchRing(r, policy, ring, grp.ToList(), nodes, clients, hosts, running, suspensions, now, windowsDispatch, linuxDispatch);
                        SetState(r, RolloutState.Deploying);
                    }
                }

                // Failure protection: completed distinct endpoints only (offline, pending and unstarted never count).
                var f = policy.Failure;
                if (f.AutoSuspend && !r.Paused && r.Completed >= Math.Max(1, f.MinSample) &&
                    (r.FailurePercent > f.MaxFailurePercent || (f.MaxFailures > 0 && r.FailedCount >= f.MaxFailures)))
                {
                    r.Paused = true;
                    r.PauseAutomatic = true;
                    r.PausedAt = now;
                    r.PausedBy = "Failure protection";
                    r.ResumeNeedsApproval = f.ApprovalToResume;
                    r.PauseReason = $"{r.FailedCount} of {r.Completed} completed installations failed ({r.FailurePercent:0.#}%; limit {f.MaxFailurePercent:0.#}%{(f.MaxFailures > 0 ? $" or {f.MaxFailures} failures" : "")}).";
                    SetState(r, RolloutState.Paused);
                    foreach (var o in r.Outcomes.Where(o => o.State == OutcomeState.Held || o.State == OutcomeState.Pending)) o.Blocked = new() { "Rollout paused by failure protection" };
                    AuditLog.Error("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}, \"{policy.Name}\") paused automatically: {r.PauseReason} Later rings won't receive it until it's resumed.");
                    if (f.Notify) notify.Add(($"Rollout paused: {r.AppName} {r.TargetVersion}", $"{policy.Name}: {r.PauseReason}\nFailed on: {string.Join(", ", r.Outcomes.Where(o => o.State == OutcomeState.Failed).Select(o => $"{o.EndpointName} ({o.Message})").Take(10))}"));
                }
            }
            if (windowsDispatch.Count + linuxDispatch.Count > 0 || DateTimeOffset.Now - _lastSave > TimeSpan.FromMinutes(5)) Save();
        }

        foreach (var (title, body) in notify) _hub?.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, title, body);
        foreach (var (clientId, action) in windowsDispatch) _store.QueueAction(clientId, action, "Compliance");
        if (linux != null)
            foreach (var (hostId, package, rolloutId, trigger) in linuxDispatch)
            {
                var id = hostId;
                _ = Task.Run(async () =>
                {
                    var ok = await linux.UpdateAsync(id, new List<string> { package }, trigger, ct, DeploymentKind.Rollout);
                    var host = _store.LinuxHostsSnapshot().FirstOrDefault(h => h.Id == id);
                    lock (_gate)
                    {
                        var r = _state.Rollouts.FirstOrDefault(x => x.Id == rolloutId);
                        var o = r?.Outcomes.FirstOrDefault(x => x.EndpointId == id);
                        if (o == null) return;
                        var stillListed = host?.Updates.FirstOrDefault(u => u.Name == package);
                        o.FinishedAt = DateTimeOffset.Now;
                        if (ok && stillListed == null)
                        {
                            o.State = OutcomeState.Succeeded;
                            o.Verified = true;
                            o.VerifiedVersion = host?.Packages.FirstOrDefault(p => p.Name == package)?.Version;
                            o.Message = "Installed and verified (no longer listed as upgradable)";
                        }
                        else if (ok)
                        {
                            o.State = OutcomeState.Failed;
                            o.Message = $"The update ran but {package} is still upgradable ({stillListed!.Installed} → {stillListed.Available})";
                        }
                        else
                        {
                            var last = host?.History.FirstOrDefault();
                            var blocked = last?.Message?.StartsWith("Deployment blocked", StringComparison.Ordinal) == true;
                            o.State = blocked ? OutcomeState.Held : OutcomeState.Failed;
                            o.Message = last?.Message ?? "The update failed";
                        }
                        Save();
                    }
                    RequestEvaluation("Linux rollout result");
                }, ct);
            }
    }

    static void SetState(Rollout r, RolloutState s, bool clearNote = true)
    {
        r.State = s;
    }

    void DispatchRing(Rollout r, CompliancePolicy policy, DeploymentRing ring, List<RolloutOutcome> members, List<PolicyNode> nodes,
        Dictionary<string, ClientRecord> clients, Dictionary<string, LinuxHost> hosts, HashSet<string> running, List<EmergencySuspension> suspensions,
        DateTimeOffset now, List<(string, AgentAction)> windows, List<(string, string, string, string)> linux)
    {
        var m = policy.Maintenance;
        var limit = _state.Throttle is { } t && t.Until > now ? Math.Min(t.MaxConcurrent, m.MaxConcurrent) : m.MaxConcurrent;
        var inFlight = _state.Rollouts.Where(x => x.PolicyId == policy.Id).Sum(x => x.Outcomes.Count(o => o.State is OutcomeState.Dispatched or OutcomeState.Running)) + windows.Count + linux.Count;
        var random = new Random(r.Id.GetHashCode());
        foreach (var o in members.Where(o => o.State is OutcomeState.Pending or OutcomeState.Held || (o.State == OutcomeState.Failed && o.Attempts <= m.MaxRetries)))
        {
            if (o.State == OutcomeState.Failed)
            {
                if (o.LastAttemptAt > now.AddMinutes(-Math.Max(5, m.RetryIntervalMinutes))) continue;
                if (!o.Linux && !m.RetryOnReconnect && clients.TryGetValue(o.EndpointId, out var cc) && cc.LastSeen < o.LastAttemptAt) continue;
            }
            o.NotBefore ??= (r.Rings.FirstOrDefault(x => x.RingId == ring.Id)?.EligibleAt ?? now).AddMinutes(m.RandomDelayMinutes <= 0 ? 0 : random.Next(0, m.RandomDelayMinutes + 1));
            var reasons = new List<string>();
            if (o.NotBefore > now) reasons.Add($"Randomised start at {o.NotBefore:HH:mm}");
            if (inFlight >= limit) reasons.Add($"Concurrency limit ({limit}) reached");
            string? placement;
            if (o.Linux)
            {
                if (!hosts.TryGetValue(o.EndpointId, out var h)) { o.State = OutcomeState.Skipped; o.Message = "Computer removed"; continue; }
                placement = h.PolicyNodeId;
                if (running.Contains(h.Id)) reasons.Add("Another task is running on this computer");
                if (h.LastError != null) reasons.Add("Computer unreachable");
            }
            else
            {
                if (!clients.TryGetValue(o.EndpointId, out var c)) { o.State = OutcomeState.Skipped; o.Message = "Computer removed"; continue; }
                placement = c.PolicyNodeId;
                if (c.LastSeen < now.AddMinutes(-15)) reasons.Add("Agent offline");
                if (c.PendingActions.Any(a => a.Item != null && string.Equals(a.Item.Key, r.AppKey, StringComparison.OrdinalIgnoreCase))) reasons.Add("A deployment of this app is already queued");
            }
            var gate = DeploymentGate.Check(new GateRequest { Linux = o.Linux, EndpointId = o.EndpointId, PlacementId = placement, Kind = DeploymentKind.Rollout, AppKey = r.AppKey, Version = r.TargetVersion, Now = now },
                nodes, _state.Policies, suspensions);
            reasons.AddRange(gate.Reasons);
            if (reasons.Count > 0) { o.State = o.State == OutcomeState.Failed ? o.State : OutcomeState.Held; o.Blocked = reasons; continue; }

            o.Blocked = new();
            o.Attempts++;
            o.LastAttemptAt = now;
            o.State = OutcomeState.Dispatched;
            inFlight++;
            var trigger = $"Compliance: {policy.Name} · {ring.Name}";
            if (o.Linux)
            {
                o.State = OutcomeState.Running;
                o.Message = "Updating over SSH";
                linux.Add((o.EndpointId, r.AppId, r.Id, trigger));
            }
            else
            {
                var schedule = EffectiveSchedule(policy, clients[o.EndpointId]);
                var action = new AgentAction
                {
                    Type = AgentActionType.Upgrade, Trigger = trigger,
                    Item = new SoftwareItem { Source = r.Source, Id = r.AppId, Name = r.AppName, Version = r.TargetVersion, Schedule = schedule },
                };
                o.ActionId = action.Id;
                o.Message = "Queued for the agent's next check-in";
                windows.Add((o.EndpointId, action));
            }
            AuditLog.Info("Compliance", $"Rollout {r.Id}: {r.AppName} {r.TargetVersion} dispatched to {o.EndpointName} ({ring.Name}, attempt {o.Attempts}).");
        }
    }

    /// <summary>The update schedule agents use for compliance deployments (app-closing prompts kept from the Operating Policy; restart from the Compliance Policy).</summary>
    public static UpdateSchedule EffectiveSchedule(CompliancePolicy policy, ClientRecord? client, UpdateSchedule? local = null)
    {
        var s = (local ?? new UpdateSchedule()).Clone();
        var m = policy.Maintenance;
        s.Timing = m.Install.AnyTime ? UpdateTiming.Immediately : UpdateTiming.MaintenanceWindow;
        s.Days = m.Install.Days.ToList();
        s.StartHour = m.Install.StartHour;
        s.EndHour = m.Install.EndHour;
        s.Reboot = m.Reboot;
        if (!m.Restart.AnyTime) { s.RestartTiming = RestartTiming.AtTime; s.RestartAtHour = m.Restart.StartHour; }
        return s;
    }

    // ================================================================== policy management

    static string Diff(CompliancePolicy? before, CompliancePolicy after)
    {
        if (before == null) return "Created";
        var changes = new List<string>();
        void C(string what, object? a, object? b) { if (!Equals(Json.Serialize(a), Json.Serialize(b))) changes.Add(what); }
        C("name", before.Name, after.Name);
        C("description", before.Description, after.Description);
        C("platforms", (before.IncludeWindows, before.IncludeLinux), (after.IncludeWindows, after.IncludeLinux));
        C("enabled", before.Enabled, after.Enabled);
        C("enforcement mode", before.Mode, after.Mode);
        C("deadlines", before.Deadlines, after.Deadlines);
        C("application scope", before.Scope, after.Scope);
        C("deployment rings", (before.Rings, before.DefaultRingId), (after.Rings, after.DefaultRingId));
        C("ring membership", before.RingAssignments, after.RingAssignments);
        C("maintenance windows", before.Maintenance, after.Maintenance);
        C("failure protection", before.Failure, after.Failure);
        C("endpoint availability", before.Availability, after.Availability);
        C("reference / owner", (before.Reference, before.Owner), (after.Reference, after.Owner));
        return changes.Count == 0 ? "No changes" : "Changed: " + string.Join(", ", changes);
    }

    public static string? Validate(CompliancePolicy p)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) return "Enter a name.";
        if (!p.IncludeWindows && !p.IncludeLinux) return "Include Windows, Linux or both.";
        if (p.Rings.Any(r => string.IsNullOrWhiteSpace(r.Name))) return "Every deployment ring needs a name.";
        if (p.Rings.Any(r => r.DelayHours < 0 || r.MinSuccess < 0 || r.MinSamples < 0 || r.ObservationHours < 0)) return "Ring delays and counts can't be negative.";
        if (p.Failure.MaxFailurePercent is < 0 or > 100) return "The failure percentage must be between 0 and 100.";
        foreach (var d in new[] { p.Deadlines.Critical, p.Deadlines.Security, p.Deadlines.Standard, p.Deadlines.Major, p.Deadlines.OperatingSystem })
            if (d.Enabled && d.Hours < 1) return "Deadlines must be at least one hour.";
        if (p.Maintenance.MaxConcurrent < 1) return "Allow at least one deployment at a time.";
        if (p.Maintenance.TimeZoneId != null) try { TimeZoneInfo.FindSystemTimeZoneById(p.Maintenance.TimeZoneId); } catch { return "Unknown time zone."; }
        if (p.Scope.Rules.Any(r => r.Behaviour is AppBehaviour.MinimumVersion or AppBehaviour.FixedVersion && string.IsNullOrWhiteSpace(r.Version))) return "Minimum and fixed version rules need a version.";
        return null;
    }

    /// <summary>Creates or updates a policy (and, from the wizard, its assignments) in one step. Returns an error or null.</summary>
    public string? Save(CompliancePolicy incoming, List<string>? assignTo, bool confirmAutomatic, string by, out string id)
    {
        id = incoming.Id;
        var error = Validate(incoming);
        if (error != null) return error;
        var nodes = _store.PoliciesSnapshot();
        if (assignTo != null)
        {
            foreach (var nodeId in assignTo)
            {
                var n = nodes.FirstOrDefault(x => x.Id == nodeId);
                if (n is not { IsPolicy: true }) return "Only Operating Policies can be assigned.";
                if (!incoming.Supports(n.IsLinux)) return $"\"{n.Name}\" is a {(n.IsLinux ? "Linux" : "Windows")} policy; this Compliance Policy doesn't include {(n.IsLinux ? "Linux" : "Windows")}.";
            }
        }
        CompliancePolicy? before;
        lock (_gate)
        {
            if (_state.Policies.Any(p => p.Id != incoming.Id && p.Name.Equals(incoming.Name.Trim(), StringComparison.OrdinalIgnoreCase))) return "Another Compliance Policy has that name.";
            before = _state.Policies.FirstOrDefault(p => p.Id == incoming.Id);
            if (before == null && incoming.Mode == EnforcementMode.Automatic && !confirmAutomatic) return "Automatic Enforcement needs explicit confirmation.";
            if (before != null && before.Mode != EnforcementMode.Automatic && incoming.Mode == EnforcementMode.Automatic && !confirmAutomatic) return "Switching to Automatic Enforcement needs explicit confirmation.";
            // Platforms can't be narrowed while assigned to policies of the dropped platform.
            if (before != null)
            {
                var assigned = nodes.Where(n => n.CompliancePolicyId == incoming.Id).ToList();
                var bad = assigned.FirstOrDefault(n => !incoming.Supports(n.IsLinux));
                if (bad != null) return $"It's assigned to \"{bad.Name}\" ({(bad.IsLinux ? "Linux" : "Windows")}); unassign it first.";
            }
        }
        // Assign first (store lock), then save the policy; a failure leaves nothing half-done.
        var policy = incoming.Clone();
        policy.Name = policy.Name.Trim();
        policy.ModifiedAt = DateTimeOffset.Now;
        policy.ModifiedBy = by;
        lock (_gate)
        {
            if (before == null) { policy.CreatedAt = DateTimeOffset.Now; policy.CreatedBy = by; policy.Revision = 1; EnsureCode(policy); }
            else { policy.CreatedAt = before.CreatedAt; policy.CreatedBy = before.CreatedBy; policy.Code = before.Code; policy.Revision = before.Revision + 1; }
            if (policy.DefaultRingId != null && policy.Rings.All(r => r.Id != policy.DefaultRingId)) policy.DefaultRingId = policy.Rings.FirstOrDefault()?.Id;
            var summary = Diff(before, policy);
            if (before != null && summary == "No changes") { id = policy.Id; return null; }
            var i = _state.Policies.FindIndex(p => p.Id == policy.Id);
            if (i >= 0) _state.Policies[i] = policy; else _state.Policies.Add(policy);
            _state.Revisions.Add(new PolicyRevision { PolicyId = policy.Id, Revision = policy.Revision, By = by, Summary = summary, Json = Json.Serialize(policy) });
            // Ring changes: rollouts keep their progress; new rings are appended.
            foreach (var r in _state.Rollouts.Where(r => r.PolicyId == policy.Id && !r.IsClosed))
                foreach (var ring in policy.Rings.Where(ring => r.Rings.All(x => x.RingId != ring.Id))) r.Rings.Add(new RingProgress { RingId = ring.Id });
            Save();
            AuditLog.Info("Compliance", $"Compliance Policy \"{policy.Name}\" ({policy.Code}) {(before == null ? "created" : $"revision {policy.Revision}")} by {by}: {summary}{(before != null && before.Mode != policy.Mode ? $" (mode {DeploymentGate.ModeText(before.Mode)} → {DeploymentGate.ModeText(policy.Mode)})" : "")}.");
            id = policy.Id;
        }
        if (assignTo != null)
        {
            var err = Assign(policy.Id, assignTo, replace: true, by);
            if (err != null && before == null)
            {
                // Creation with assignment is one step: undo the new policy.
                lock (_gate) { _state.Policies.RemoveAll(p => p.Id == policy.Id); _state.Revisions.RemoveAll(r => r.PolicyId == policy.Id); Save(); }
                return err;
            }
            if (err != null) return err;
        }
        RequestEvaluation("Compliance Policy saved");
        return null;
    }

    /// <summary>Sets the Operating Policies this Compliance Policy is assigned to (adding these; with <paramref name="replace"/> others are unassigned).</summary>
    public string? Assign(string policyId, IReadOnlyCollection<string> nodeIds, bool replace, string by)
    {
        var policy = Locked(() => _state.Policies.FirstOrDefault(p => p.Id == policyId));
        if (policy == null) return "Compliance Policy not found.";
        var nodes = _store.PoliciesSnapshot();
        var changes = new Dictionary<string, string?>();
        foreach (var id in nodeIds)
        {
            var n = nodes.FirstOrDefault(x => x.Id == id);
            if (n is not { IsPolicy: true }) return "Only Operating Policies can be assigned.";
            if (!policy.Supports(n.IsLinux)) return $"\"{n.Name}\" is a {(n.IsLinux ? "Linux" : "Windows")} policy; \"{policy.Name}\" doesn't include {(n.IsLinux ? "Linux" : "Windows")}.";
            if (n.CompliancePolicyId != policyId) changes[id] = policyId;
        }
        if (replace)
            foreach (var n in nodes.Where(n => n.CompliancePolicyId == policyId && !nodeIds.Contains(n.Id))) changes[n.Id] = null;
        if (changes.Count == 0) return null;
        var error = _store.SetCompliancePolicies(changes, id => PolicyName(id), by);
        if (error != null) return error;
        RequestEvaluation("assignment changed");
        return null;
    }

    public string? Unassign(string nodeId, string by)
    {
        var error = _store.SetCompliancePolicies(new Dictionary<string, string?> { [nodeId] = null }, id => PolicyName(id), by);
        if (error == null) RequestEvaluation("assignment removed");
        return error;
    }

    public string? Delete(string policyId, string by)
    {
        var nodes = _store.PoliciesSnapshot();
        var linked = nodes.Where(n => n.CompliancePolicyId == policyId).Select(n => n.Id).ToList();
        if (linked.Count > 0)
        {
            var err = _store.SetCompliancePolicies(linked.ToDictionary(i => i, _ => (string?)null), id => PolicyName(id), by);
            if (err != null) return err;
        }
        lock (_gate)
        {
            var p = _state.Policies.FirstOrDefault(x => x.Id == policyId);
            if (p == null) return "Compliance Policy not found.";
            _state.Policies.Remove(p);
            _state.DeletedPolicyNames[p.Id] = p.Name;
            foreach (var r in _state.Rollouts.Where(r => r.PolicyId == policyId && !r.IsClosed)) { r.State = RolloutState.Cancelled; r.StateNote = "Compliance Policy deleted"; r.CompletedAt = DateTimeOffset.Now; }
            _state.Assessments.RemoveAll(a => a.PolicyId == policyId);
            Save();
            AuditLog.Warn("Compliance", $"Compliance Policy \"{p.Name}\" ({p.Code}) deleted by {by}; it was assigned to {linked.Count} Operating Policies. History and revisions are kept.");
        }
        RequestEvaluation("policy deleted");
        return null;
    }

    public string? SetMode(string policyId, EnforcementMode mode, bool confirmed, string by, string? reason)
    {
        lock (_gate)
        {
            var p = _state.Policies.FirstOrDefault(x => x.Id == policyId);
            if (p == null) return "Compliance Policy not found.";
            if (p.Mode == mode) return null;
            if (mode == EnforcementMode.Automatic && !confirmed) return "Automatic Enforcement needs explicit confirmation.";
            var before = p.Mode;
            p.Mode = mode;
            p.Revision++;
            p.ModifiedAt = DateTimeOffset.Now;
            p.ModifiedBy = by;
            _state.Revisions.Add(new PolicyRevision { PolicyId = p.Id, Revision = p.Revision, By = by, Summary = $"Enforcement mode {DeploymentGate.ModeText(before)} → {DeploymentGate.ModeText(mode)}{(reason != null ? $": {reason}" : "")}", Json = Json.Serialize(p) });
            Save();
            AuditLog.Warn("Compliance", $"\"{p.Name}\" enforcement mode changed from {DeploymentGate.ModeText(before)} to {DeploymentGate.ModeText(mode)} by {by}{(reason != null ? $" ({reason})" : "")}. Deadlines are unchanged; outstanding updates go through the normal rollout process.");
        }
        RequestEvaluation("mode changed");
        return null;
    }

    public string? SetEnabled(string policyId, bool enabled, string by)
    {
        lock (_gate)
        {
            var p = _state.Policies.FirstOrDefault(x => x.Id == policyId);
            if (p == null) return "Compliance Policy not found.";
            if (p.Enabled == enabled) return null;
            p.Enabled = enabled;
            p.Revision++;
            p.ModifiedAt = DateTimeOffset.Now;
            p.ModifiedBy = by;
            _state.Revisions.Add(new PolicyRevision { PolicyId = p.Id, Revision = p.Revision, By = by, Summary = enabled ? "Enabled" : "Disabled (Operating Policies' own update settings apply again)", Json = Json.Serialize(p) });
            Save();
            AuditLog.Warn("Compliance", $"Compliance Policy \"{p.Name}\" {(enabled ? "enabled" : "disabled")} by {by}.");
        }
        RequestEvaluation("enabled changed");
        return null;
    }

    public string? Clone(string policyId, string name, string by, out string id)
    {
        id = "";
        CompliancePolicy copy;
        lock (_gate)
        {
            var p = _state.Policies.FirstOrDefault(x => x.Id == policyId);
            if (p == null) return "Compliance Policy not found.";
            copy = p.Clone();
        }
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Code = "";
        copy.Name = name;
        copy.Mode = EnforcementMode.AuditOnly;
        copy.RingAssignments = copy.RingAssignments.Where(a => a.Kind != RingTargetKind.Endpoint).ToList();
        return Save(copy, null, false, by, out id);
    }

    public string? Rename(string policyId, string name, string by)
    {
        CompliancePolicy? p = Locked(() => _state.Policies.FirstOrDefault(x => x.Id == policyId)?.Clone());
        if (p == null) return "Compliance Policy not found.";
        p.Name = name;
        return Save(p, null, true, by, out _);
    }

    public string? SetEndpointRing(string policyId, string endpointId, string? ringId, string by)
    {
        lock (_gate)
        {
            var p = _state.Policies.FirstOrDefault(x => x.Id == policyId);
            if (p == null) return "Compliance Policy not found.";
            if (ringId != null && p.Rings.All(r => r.Id != ringId)) return "Ring not found.";
            p.RingAssignments.RemoveAll(a => a.Kind == RingTargetKind.Endpoint && a.TargetId == endpointId);
            if (ringId != null) p.RingAssignments.Add(new RingAssignment { Kind = RingTargetKind.Endpoint, TargetId = endpointId, RingId = ringId });
            p.Revision++;
            _state.Revisions.Add(new PolicyRevision { PolicyId = p.Id, Revision = p.Revision, By = by, Summary = $"Ring of computer {endpointId} set to {p.Rings.FirstOrDefault(r => r.Id == ringId)?.Name ?? "inherited"}", Json = Json.Serialize(p) });
            Save();
            AuditLog.Info("Compliance", $"\"{p.Name}\": a computer's deployment ring was set to {p.Rings.FirstOrDefault(r => r.Id == ringId)?.Name ?? "inherited"} by {by}.");
        }
        RequestEvaluation("ring changed");
        return null;
    }

    // ================================================================== rollouts: admin actions

    public string? RolloutAction(string rolloutId, string action, string? ringId, string by, string? reason)
    {
        lock (_gate)
        {
            var r = _state.Rollouts.FirstOrDefault(x => x.Id == rolloutId);
            if (r == null) return "Rollout not found.";
            var policy = _state.Policies.FirstOrDefault(p => p.Id == r.PolicyId);
            switch (action)
            {
                case "approve":
                    if (r.ApprovedAt != null) return null;
                    r.ApprovedAt = DateTimeOffset.Now;
                    r.ApprovedBy = by;
                    r.State = RolloutState.Approved;
                    AuditLog.Info("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}) approved by {by}.");
                    break;
                case "pause":
                    r.Paused = true;
                    r.PauseAutomatic = false;
                    r.PausedAt = DateTimeOffset.Now;
                    r.PausedBy = by;
                    r.PauseReason = reason ?? "Paused by an administrator";
                    r.State = RolloutState.Paused;
                    AuditLog.Warn("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}) paused by {by}: {r.PauseReason}.");
                    break;
                case "resume":
                    if (!r.Paused) return null;
                    r.Paused = false;
                    r.ResumeNeedsApproval = false;
                    r.State = RolloutState.Deploying;
                    // Failed endpoints are retried from scratch after a resume.
                    foreach (var o in r.Outcomes.Where(o => o.State == OutcomeState.Held)) o.Blocked = new();
                    AuditLog.Warn("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}) resumed by {by}{(reason != null ? $": {reason}" : "")}.");
                    break;
                case "promote":
                    var rp = r.Rings.FirstOrDefault(x => x.RingId == ringId) ?? r.Rings.FirstOrDefault(x => x.State is RingStageState.Waiting or RingStageState.Deploying or RingStageState.Observing);
                    if (rp == null) return "No ring to promote.";
                    var index = r.Rings.IndexOf(rp);
                    // Promoting a ring completes the ones before it (an administrator's decision).
                    for (var i = 0; i < index; i++) if (r.Rings[i].State is not (RingStageState.Completed or RingStageState.Skipped)) { r.Rings[i].State = RingStageState.Completed; r.Rings[i].CompletedAt = DateTimeOffset.Now; r.Rings[i].Note = $"Promoted past by {by}"; }
                    rp.PromotedAt = DateTimeOffset.Now;
                    rp.PromotedBy = by;
                    if (rp.State is RingStageState.Deploying or RingStageState.Observing) { rp.State = RingStageState.Completed; rp.CompletedAt = DateTimeOffset.Now; rp.Note = $"Promoted by {by}"; }
                    AuditLog.Warn("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}): {policy?.Rings.FirstOrDefault(x => x.Id == rp.RingId)?.Name} promoted manually by {by}.");
                    break;
                case "cancel":
                    r.State = RolloutState.Cancelled;
                    r.CompletedAt = DateTimeOffset.Now;
                    r.StateNote = $"Cancelled by {by}{(reason != null ? $": {reason}" : "")}";
                    foreach (var o in r.Outcomes.Where(o => o.State is OutcomeState.Pending or OutcomeState.Held)) { o.State = OutcomeState.Skipped; o.Message = "Rollout cancelled"; }
                    AuditLog.Warn("Compliance", $"Rollout {r.Id} ({r.AppName} {r.TargetVersion}) cancelled by {by}. Jobs already sent to agents may still run.");
                    break;
                case "retry":
                    foreach (var o in r.Outcomes.Where(o => o.State == OutcomeState.Failed && (ringId == null || o.EndpointId == ringId)))
                    {
                        o.State = OutcomeState.Pending;
                        o.Attempts = 0;
                        o.Message = $"Retry requested by {by}";
                    }
                    AuditLog.Info("Compliance", $"Rollout {r.Id}: failed computers set to retry by {by}.");
                    break;
                default:
                    return "Unknown action.";
            }
            Save();
        }
        return null;
    }

    // ================================================================== exceptions

    public string? AddException(ComplianceException x, string by)
    {
        if (string.IsNullOrWhiteSpace(x.Reason)) return "Enter a reason.";
        if (!x.Indefinite && x.ExpiresAt == null) return "Set an expiry date, or explicitly approve no expiry.";
        if (x.ExpiresAt <= DateTimeOffset.Now) return "The expiry date is in the past.";
        if (x.Scope is ExceptionScope.Endpoint && x.EndpointId == null) return "Choose a computer.";
        if (x.Scope is ExceptionScope.Application or ExceptionScope.ApplicationVersion && string.IsNullOrWhiteSpace(x.AppKey)) return "Choose an application.";
        if (x.Scope == ExceptionScope.ApplicationVersion && string.IsNullOrWhiteSpace(x.Version)) return "Enter the version.";
        if (x.Scope == ExceptionScope.Folder && x.FolderId == null) return "Choose a folder.";
        lock (_gate)
        {
            x.Id = "EXC-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            x.By = by;
            x.CreatedAt = DateTimeOffset.Now;
            if (x.Indefinite) x.ExpiresAt = null;
            _state.Exceptions.Add(x);
            Save();
            AuditLog.Warn("Compliance", $"Exception {x.Id} approved by {by}: {x.Describe}{(x.PolicyId != null ? $" in \"{_state.Policies.FirstOrDefault(p => p.Id == x.PolicyId)?.Name}\"" : "")} — {x.Reason}{(x.Ticket != null ? $" ({x.Ticket})" : "")}; {(x.Indefinite ? "no expiry (explicitly approved)" : $"expires {x.ExpiresAt:dd MMM yyyy HH:mm}")}.");
        }
        RequestEvaluation("exception added");
        return null;
    }

    public string? RevokeException(string id, string by)
    {
        lock (_gate)
        {
            var x = _state.Exceptions.FirstOrDefault(e => e.Id == id);
            if (x == null) return "Exception not found.";
            if (x.RevokedAt != null) return null;
            x.RevokedAt = DateTimeOffset.Now;
            x.RevokedBy = by;
            Save();
            AuditLog.Warn("Compliance", $"Exception {x.Id} ({x.Describe}) revoked by {by}.");
        }
        RequestEvaluation("exception revoked");
        return null;
    }

    // ================================================================== emergency suspension

    public string? Suspend(EmergencySuspension s, string by)
    {
        if (string.IsNullOrWhiteSpace(s.Reason)) return "A reason is required.";
        if (s.Scope is SuspensionScope.CompliancePolicy or SuspensionScope.OperatingPolicy or SuspensionScope.Folder or SuspensionScope.Ring && s.TargetId == null) return "Choose what to suspend.";
        if (s.Scope is SuspensionScope.Application or SuspensionScope.ApplicationVersion && string.IsNullOrWhiteSpace(s.AppKey)) return "Choose the application.";
        if (s.Scope == SuspensionScope.ApplicationVersion && string.IsNullOrWhiteSpace(s.Version)) return "Enter the version.";
        if (s.Scope == SuspensionScope.Ring && s.RingId == null) return "Choose the ring.";
        lock (_gate)
        {
            s.Id = "SUS-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            s.By = by;
            s.At = DateTimeOffset.Now;
            s.State = SuspensionState.Active;
            _state.Suspensions.Add(s);
            Save();
        }
        AuditLog.Error("Compliance", $"EMERGENCY DEPLOYMENT SUSPENSION {s.Id} activated by {by}: {s.Describe}. Reason: {s.Reason}{(s.Incident != null ? $" (incident {s.Incident})" : "")}.");
        _hub?.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"Emergency deployment suspension: {s.Describe}", $"{s.Reason}\nActivated by {by}.");
        RequestEvaluation("emergency suspension");
        return null;
    }

    public string? Resume(string suspensionId, string by, string? note, int? reducedConcurrency, int throttleHours)
    {
        lock (_gate)
        {
            var s = _state.Suspensions.FirstOrDefault(x => x.Id == suspensionId);
            if (s == null) return "Suspension not found.";
            if (!s.IsActive) return null;
            s.State = SuspensionState.Resumed;
            s.ResumedAt = DateTimeOffset.Now;
            s.ResumedBy = by;
            s.ResumeNote = note;
            if (reducedConcurrency is > 0) _state.Throttle = new ResumeThrottle { MaxConcurrent = reducedConcurrency.Value, Until = DateTimeOffset.Now.AddHours(Math.Max(1, throttleHours)) };
            // Held jobs are re-checked by the normal scheduler (membership, mode, rings, windows, approvals, versions).
            foreach (var r in _state.Rollouts.Where(r => !r.IsClosed))
                foreach (var o in r.Outcomes.Where(o => o.State == OutcomeState.Held)) o.Blocked = new() { "Waiting to be re-checked after the suspension was lifted" };
            Save();
            AuditLog.Warn("Compliance", $"Emergency suspension {s.Id} ({s.Describe}) resumed by {by} after {(s.ResumedAt.Value - s.At).TotalHours:0.#} h{(note != null ? $": {note}" : "")}{(reducedConcurrency is > 0 ? $"; reduced concurrency {reducedConcurrency} for {throttleHours} h" : "")}. Other suspensions, paused rollouts, approvals and enforcement modes are unchanged.");
        }
        RequestEvaluation("suspension resumed");
        return null;
    }

    /// <summary>What a suspension covers right now (for the dialogs).</summary>
    public SuspensionImpact Impact(EmergencySuspension s)
    {
        var nodes = _store.PoliciesSnapshot();
        var clients = _store.ClientsSnapshot();
        var hosts = _store.LinuxHostsSnapshot();
        var ops = _linux()?.Ops.List() ?? new();
        var acks = AckStatuses().ToDictionary(a => a.EndpointId);
        List<CompliancePolicy> policies;
        List<Rollout> rollouts;
        lock (_gate) { policies = _state.Policies.ToList(); rollouts = _state.Rollouts.Where(r => !r.IsClosed).ToList(); }
        var impact = new SuspensionImpact { SuspensionId = s.Id };
        var opIds = new HashSet<string>();
        var cpIds = new HashSet<string>();
        void Consider(string id, string name, bool linux, string? placement, bool online, bool busy, IEnumerable<AgentAction> queued)
        {
            var ep = ComplianceEngine.Resolve(nodes, placement, linux);
            var cp = policies.FirstOrDefault(p => p.Id == ep.CompliancePolicyId);
            var ring = cp == null ? null : ComplianceEngine.RingFor(cp, nodes, id, placement).Ring?.Id;
            var req = new GateRequest { Linux = linux, EndpointId = id, PlacementId = placement, AppKey = s.AppKey, Version = s.Version };
            if (!DeploymentGate.Applies(s, req, nodes, ep, cp?.Id, ring)) return;
            impact.Endpoints++;
            if (linux) impact.Linux++; else impact.Windows++;
            if (ep.OperatingPolicyId != null) opIds.Add(ep.OperatingPolicyId);
            if (cp != null) cpIds.Add(cp.Id);
            var changing = queued.Count(a => a.Type is AgentActionType.Install or AgentActionType.Upgrade or AgentActionType.Uninstall && (s.AppKey == null || string.Equals(a.Item?.Key, s.AppKey, StringComparison.OrdinalIgnoreCase)));
            impact.QueuedJobs += changing;
            impact.QueuedJobs += rollouts.Sum(r => r.Outcomes.Count(o => o.EndpointId == id && o.State is OutcomeState.Pending or OutcomeState.Held && (s.AppKey == null || string.Equals(r.AppKey, s.AppKey, StringComparison.OrdinalIgnoreCase))));
            if (busy) { impact.Running++; impact.RunningNames.Add(name); }
            if (linux) impact.AckServerEnforced++;
            else if (acks.TryGetValue(id, out var a))
            {
                switch (a.State)
                {
                    case "Acknowledged": impact.AckConfirmed++; break;
                    case "Awaiting acknowledgement": impact.AckAwaiting++; break;
                    case "Agent offline": impact.AckOffline++; break;
                    default: impact.AckIncompatible++; break;
                }
            }
            else impact.AckOffline++;
        }
        foreach (var c in clients.Where(c => c.Status == ClientStatus.Approved))
            Consider(c.Id, c.Name, false, c.PolicyNodeId, c.LastSeen > DateTimeOffset.Now.AddMinutes(-10), c.Busy && c.LastSeen > DateTimeOffset.Now.AddMinutes(-10), c.PendingActions);
        foreach (var h in hosts)
            Consider(h.Id, h.Name, true, h.PolicyNodeId, h.LastError == null, ops.Any(o => o.IsRunning && o.HostId == h.Id), Array.Empty<AgentAction>());
        impact.OperatingPolicies = opIds.Select(i => nodes.FirstOrDefault(n => n.Id == i)?.Name ?? i).ToList();
        impact.CompliancePolicies = cpIds.Select(i => policies.FirstOrDefault(p => p.Id == i)?.Name ?? i).ToList();
        return impact;
    }

    /// <summary>Per Windows agent: whether it confirmed the current deployment restrictions.</summary>
    public List<AckStatus> AckStatuses()
    {
        var clients = _store.ClientsSnapshot();
        List<RestrictionAck> acks;
        lock (_gate) acks = _state.Acks.ToList();
        var list = new List<AckStatus>();
        foreach (var c in clients.Where(c => c.Status == ClientStatus.Approved))
        {
            var a = acks.FirstOrDefault(x => x.ClientId == c.Id);
            var online = c.LastSeen > DateTimeOffset.Now.AddMinutes(-10);
            var state = a == null ? (online ? "Awaiting acknowledgement" : "Agent offline")
                : !a.Capable ? $"Agent version incompatible ({c.AgentVersion ?? "unknown"}): restrictions are applied at check-in but can't be confirmed"
                : a.AckVersion == a.Version ? "Acknowledged"
                : !online ? "Agent offline"
                : "Awaiting acknowledgement";
            list.Add(new AckStatus { EndpointId = c.Id, Name = c.Name, State = state, SentAt = a?.SentAt, AckAt = a?.AckAt, AgentVersion = c.AgentVersion });
        }
        return list;
    }

    // ================================================================== simulation

    public ComplianceEngine.SimulationResult Simulate(CompliancePolicy proposed, List<string>? assignTo, string by)
    {
        var input = Input();
        CompliancePolicy? existing = input.Policies.FirstOrDefault(p => p.Id == proposed.Id);
        var result = ComplianceEngine.Simulate(proposed, assignTo, input, existing);
        lock (_gate)
        {
            // An audit record that a simulation ran (not evidence of remediation); real assessments are untouched.
            _state.Simulations.Add(new SimulationRecord
            {
                PolicyId = existing?.Id, PolicyName = proposed.Name, By = by,
                Summary = $"{result.Proposed.Total} endpoints: {result.Proposed.Compliant} compliant, {result.Proposed.NonCompliant} non-compliant, {result.Proposed.Pending} pending, {result.Proposed.Unknown + result.Proposed.NotEvaluated} unknown",
            });
            if (_state.Simulations.Count > 500) _state.Simulations.RemoveRange(0, _state.Simulations.Count - 500);
            Save();
        }
        AuditLog.Info("Compliance", $"Simulation of \"{proposed.Name}\" run by {by} (no changes made): {result.Proposed.Total} endpoints, {result.Proposed.NonCompliant} predicted non-compliant, {result.Installs + result.Updates + result.Removals} estimated actions.");
        return result;
    }

    /// <summary>What changes when a Compliance Policy stops controlling Operating Policies (unassign, disable or delete).</summary>
    public ReleaseImpact ReleaseImpact(IReadOnlyCollection<string> nodeIds)
    {
        var nodes = _store.PoliciesSnapshot();
        var clients = _store.ClientsSnapshot();
        var hosts = _store.LinuxHostsSnapshot();
        var impact = new ReleaseImpact();
        foreach (var id in nodeIds)
        {
            var n = nodes.FirstOrDefault(x => x.Id == id);
            if (n == null) continue;
            var endpoints = clients.Count(c => ComplianceEngine.OrderedChain(nodes, c.PolicyNodeId).Any(p => p.Id == id)) + hosts.Count(h => ComplianceEngine.OrderedChain(nodes, h.PolicyNodeId).Any(p => p.Id == id));
            impact.Endpoints += endpoints;
            impact.Lines.Add($"{n.Name} ({(n.IsLinux ? "Linux" : "Windows")}, {endpoints} computer(s)): its own settings become active again — " +
                             $"{(n.UpdateMode == PolicyUpdateMode.Automatic ? "automatic updates" : "manual updates")}, {(n.Schedule ?? new UpdateSchedule()).Describe()}" +
                             (n.IsLinux ? $", checks every {n.Linux.CheckEveryHours} h, {(n.Linux.Scope == LinuxUpdateScope.SecurityOnly ? "security updates only" : "all updates")}" : "") +
                             (n.UpdateMode == PolicyUpdateMode.Automatic ? ". Automatic updates will start on these computers." : "."));
        }
        lock (_gate) impact.ActiveRollouts = _state.Rollouts.Count(r => !r.IsClosed && r.Outcomes.Any(o => o.State is OutcomeState.Pending or OutcomeState.Held or OutcomeState.Dispatched or OutcomeState.Running));
        return impact;
    }
}

public sealed class ComplianceSnapshot
{
    public List<CompliancePolicy> Policies { get; set; } = new();
    public List<PolicyAssessment> Assessments { get; set; } = new();
    public List<Rollout> Rollouts { get; set; } = new();
    public List<ComplianceException> Exceptions { get; set; } = new();
    public List<EmergencySuspension> Suspensions { get; set; } = new();
    public List<HistoryPoint> History { get; set; } = new();
    public List<PolicyRevision> Revisions { get; set; } = new();
    public List<SimulationRecord> Simulations { get; set; } = new();
    public List<AckStatus> Acks { get; set; } = new();
    public string EngineStatus { get; set; } = "";
    public DateTimeOffset? LastRun { get; set; }
    public string? LastError { get; set; }
    public ResumeThrottle? Throttle { get; set; }
    public Dictionary<string, string> DeletedPolicyNames { get; set; } = new();
}

public sealed class AckStatus
{
    public string EndpointId { get; set; } = "";
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? AckAt { get; set; }
    public string? AgentVersion { get; set; }
}

public sealed class SuspensionImpact
{
    public string SuspensionId { get; set; } = "";
    public int Endpoints { get; set; }
    public int Windows { get; set; }
    public int Linux { get; set; }
    public List<string> OperatingPolicies { get; set; } = new();
    public List<string> CompliancePolicies { get; set; } = new();
    public int QueuedJobs { get; set; }
    public int Running { get; set; }
    public List<string> RunningNames { get; set; } = new();
    public int AckConfirmed { get; set; }
    public int AckAwaiting { get; set; }
    public int AckOffline { get; set; }
    public int AckIncompatible { get; set; }
    public int AckServerEnforced { get; set; }
}

public sealed class ReleaseImpact
{
    public int Endpoints { get; set; }
    public int ActiveRollouts { get; set; }
    public List<string> Lines { get; set; } = new();
}

/// <summary>What the store and the Linux manager ask before changing software.</summary>
public interface IDeploymentAuthority
{
    GateResult Check(GateRequest r, IReadOnlyList<PolicyNode> nodes);
    HashSet<string> SuspendedApps();
    CompliancePolicy? ActiveFor(IReadOnlyList<PolicyNode> nodes, string? placementId, bool linux);
    string? LockingPolicyName(string? compliancePolicyId);
    int? LinuxCheckHours(IReadOnlyList<PolicyNode> nodes, string? placementId);
    void RecordRestriction(string clientId, string version, bool capable, string? ackVersion);
    void OnResults(string clientId, IReadOnlyList<DeploymentResult> results);
    void OnInventory(string clientId);
    void RequestEvaluation(string reason);
}
