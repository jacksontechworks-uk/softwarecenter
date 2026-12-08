using System.Collections.Concurrent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Linux;

/// <summary>
/// Manages Linux computers over SSH from the server (no agent): checks for updates on each policy's schedule,
/// installs the policy's packages (and removes ones taken out of the policy), installs updates automatically or when
/// approved, restarts as the policy says, and tells signed-in users in their terminals. Everything is logged to the
/// server's activity log, the computer's history and the notification hub.
/// </summary>
public sealed class LinuxManager
{
    readonly ServerStore _store;
    readonly NotificationHub _hub;
    readonly Func<int?> _proxyPort;
    readonly SemaphoreSlim _parallel;
    readonly ConcurrentDictionary<string, SemaphoreSlim> _hostLocks = new();
    /// <summary>Live operations: steps, terminal output and stopping.</summary>
    public LinuxOperations Ops { get; } = new(Path.Combine(AppPaths.ServerData, "Tasks"));
    /// <summary>What the server is doing on each computer right now (shown in the console).</summary>
    public Dictionary<string, string> Activity => Ops.List().Where(o => o.IsRunning).GroupBy(o => o.HostId).ToDictionary(g => g.Key, g => g.First().Step);

    /// <summary>Deployment eligibility (compliance enforcement and emergency suspensions); null = no restrictions.</summary>
    public Compliance.IDeploymentAuthority? Authority { get; set; }

    /// <summary>Asks the central deployment eligibility resolver whether a software change may run on this computer now.</summary>
    Compliance.GateResult Gate(LinuxHost host, Compliance.DeploymentKind kind, string? app = null) =>
        Authority?.Check(new Compliance.GateRequest { Linux = true, EndpointId = host.Id, PlacementId = host.PolicyNodeId, Kind = kind, AppKey = app == null ? null : PackageInfo.MakeKey(PackageSource.Linux, app) }, _store.PoliciesSnapshot())
        ?? new Compliance.GateResult();

    HashSet<string> SuspendedPackages() =>
        (Authority?.SuspendedApps() ?? new HashSet<string>()).Where(k => k.StartsWith("linux:", StringComparison.OrdinalIgnoreCase)).Select(k => k[6..]).ToHashSet();

    public LinuxManager(ServerStore store, NotificationHub hub, Func<int?> proxyPort)
    {
        _store = store;
        _hub = hub;
        _proxyPort = proxyPort;
        _parallel = new SemaphoreSlim(Math.Clamp(store.LinuxSettings.MaxParallel, 1, 16));
    }

    // ------------------------------------------------------------------ schedule loop

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), ct);
            while (!ct.IsCancellationRequested)
            {
                var policies = _store.PoliciesSnapshot();
                var tasks = new List<Task>();
                foreach (var host in _store.LinuxHostsSnapshot())
                {
                    if (Ops.IsRunningOn(host.Id)) continue;
                    var policy = PolicyTree.GoverningLinuxPolicy(policies, host.PolicyNodeId);
                    // Under an enabled Compliance Policy the check frequency comes from it (inventory freshness).
                    var every = TimeSpan.FromHours(Math.Max(1, Authority?.LinuxCheckHours(policies, host.PolicyNodeId) ?? policy?.Linux.CheckEveryHours ?? 6));
                    var checkDue = host.LastCheck == null || DateTimeOffset.Now - host.LastCheck > every;
                    var sc = policy?.Schedule ?? new UpdateSchedule();
                    var now = DateTime.Now;
                    var windowKey = sc.Timing == UpdateTiming.Immediately ? null : sc.WindowKey(now);
                    var updateDue = policy is { Enabled: true, UpdateMode: PolicyUpdateMode.Automatic } && host.Updates.Count > 0 && sc.IsOpen(now)
                                    && (windowKey == null || host.LastWindowKey != windowKey) && !host.IdentityMismatch
                                    // Compliance rollouts or an emergency suspension take over automatic updates.
                                    && Gate(host, Compliance.DeploymentKind.AutomaticUpdate).Allowed;
                    if (!checkDue && !updateDue) continue;
                    tasks.Add(Task.Run(async () =>
                    {
                        if (checkDue) await CheckAsync(host.Id, "Scheduled check", ct);
                        if (updateDue)
                        {
                            await UpdateAsync(host.Id, new List<string>(), "Automatic update", ct, Compliance.DeploymentKind.AutomaticUpdate);
                            if (windowKey != null) _store.UpdateLinuxHost(host.Id, h => h.LastWindowKey = windowKey);
                        }
                    }, ct));
                }
                await Task.WhenAll(tasks);
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------------ connection

    sealed record Context(LinuxHost Host, PolicyNode? Policy, CredentialProfile Profile);

    Context? Resolve(string hostId, out string? error)
    {
        error = null;
        var host = _store.LinuxHostsSnapshot().FirstOrDefault(h => h.Id == hostId);
        if (host == null) { error = "Computer not found."; return null; }
        var policy = PolicyTree.GoverningLinuxPolicy(_store.PoliciesSnapshot(), host.PolicyNodeId);
        var profileId = policy?.Linux.AuthProfileId ?? host.AuthProfileId;
        var profile = profileId == null ? null : _store.CredentialProfileRaw(profileId);
        if (profile == null) { error = "No sign-in is set for this computer. Choose one in its policy (Sign-in) or on the computer."; return null; }
        return new Context(host, policy, profile);
    }

    static Task<SshSession> ConnectAsync(string address, int port, CredentialProfile p, string? expectedSha256, Func<string, bool>? acceptUnknown, CancellationToken ct) =>
        SshSession.ConnectAsync(address, port, p.Username, SecretBox.Unprotect(p.EncPassword), SecretBox.Unprotect(p.EncPrivateKey),
            SecretBox.Unprotect(p.EncPassphrase), p.Sudo, expectedSha256, acceptUnknown, ct);

    // ------------------------------------------------------------------ tasks and stages

    const string SConnect = "connect", SAuth = "auth", SAdmin = "admin", SRefresh = "refresh", SIdentify = "identify", SPackages = "packages",
        SDownload = "download", SInstall = "install", SVerify = "verify", SNotify = "notify", SRestart = "restart", SReport = "report";

    static readonly (string, string)[] Base = { (SConnect, "Establishing SSH connection"), (SAuth, "Authenticating"), (SAdmin, "Checking administrative permissions") };
    static (string, string)[] Stages(params (string, string)[] more) => Base.Concat(more).Append((SReport, "Reporting results to server")).ToArray();
    static readonly (string, string)[] CheckStages = Stages((SRefresh, "Refreshing package repositories"), (SIdentify, "Identifying available updates"),
        (SPackages, "Installing policy packages"), (SVerify, "Verifying installed versions"));
    static readonly (string, string)[] UpdateStages = Stages((SRefresh, "Refreshing package repositories"), (SIdentify, "Identifying available updates"),
        (SNotify, "Notifying signed-in users"), (SDownload, "Downloading packages"), (SInstall, "Installing packages"), (SVerify, "Verifying installed versions"), (SRestart, "Scheduling restart"));
    static readonly (string, string)[] InstallStages = Stages((SRefresh, "Refreshing package repositories"), (SDownload, "Downloading packages"),
        (SInstall, "Installing packages"), (SVerify, "Verifying installed versions"));
    static readonly (string, string)[] RestartStages = Stages((SNotify, "Notifying signed-in users"), (SRestart, "Restarting"));

    static readonly System.Text.RegularExpressions.Regex InstallLine = new(@"^(Unpacking|Setting up|Preparing to unpack|Selecting previously|Running transaction|Transaction test|\s*(Installing|Upgrading|Updating|Reinstalling)\s*:|\(\s*\d+/\s*\d+\) Installing)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The task a piece of work runs in: stages, output, exit codes and outcome.</summary>
    sealed class OpScope(LinuxOperations ops, string id)
    {
        public string Id => id;
        public string Result = "Done.";
        public bool RestartNeeded;
        public void Stage(string key, string? detail = null) => ops.Stage(id, key, detail);
        public void Detail(string key, string detail) => ops.StageDetail(id, key, detail);
        public void End(string key, TaskStageState state, string? detail = null) => ops.EndStage(id, key, state, detail);
        public void Info(string text) => ops.Info(id, text);
        public void ExitCode(int code) => ops.SetExitCode(id, code);

        /// <summary>Command output: also moves "Downloading" on to "Installing" when the package manager starts unpacking.</summary>
        public void Line(TaskStream stream, string text)
        {
            ops.Write(id, stream, text);
            if (stream != TaskStream.Info && ops.RunningStage(id) == SDownload && InstallLine.IsMatch(text)) ops.Stage(id, SInstall);
        }

        /// <summary>Runs a root command, showing it and its exit code.</summary>
        public async Task<SshResult> RootAsync(SshSession ssh, string command, TimeSpan timeout, CancellationToken ct, bool main = false)
        {
            Info("# " + (command.Length > 400 ? command[..400] + " …" : command));
            var r = await ssh.RunRootAsync(command, timeout, ct);
            Info($"exit code {r.ExitCode}");
            if (main) ExitCode(r.ExitCode);
            return r;
        }

    }

    /// <summary>
    /// Runs work on a computer as a task (stages, live output, can be stopped) with its own lock and the global limit:
    /// TCP connection, SSH sign-in (host key checked), root access check, then the work, then reporting.
    /// </summary>
    async Task<bool> WithSessionAsync(string hostId, string title, string trigger, (string, string)[] stages, Func<Context, SshSession, OpScope, CancellationToken, Task> work, CancellationToken ct)
    {
        var ctx = Resolve(hostId, out var error);
        var hostName = ctx?.Host.Name ?? _store.LinuxHostsSnapshot().FirstOrDefault(h => h.Id == hostId)?.Name ?? hostId;
        var (opId, token) = Ops.Start(hostId, hostName, title, trigger, stages, ct);
        var op = new OpScope(Ops, opId);
        if (ctx == null)
        {
            _store.UpdateLinuxHost(hostId, h => h.LastError = error);
            Ops.Finish(opId, LinuxOperationState.Failed, error ?? "Couldn't start.");
            return false;
        }
        if (ctx.Host.Os.PrettyName.Length > 0) Ops.SetHostInfo(opId, $"{ctx.Host.Os.PrettyName} · {ctx.Host.Os.Family} · SSH {ctx.Host.Address}:{ctx.Host.Port}");
        var gate = _hostLocks.GetOrAdd(hostId, _ => new SemaphoreSlim(1));
        var gateHeld = false;
        var parallelHeld = false;
        try
        {
            if (gate.CurrentCount == 0) op.Info("Waiting for this computer's previous task to finish…");
            await gate.WaitAsync(token);
            gateHeld = true;
            await _parallel.WaitAsync(token);
            parallelHeld = true;
            if (string.IsNullOrEmpty(ctx.Host.HostKeySha256)) throw new InvalidOperationException("This computer has no pinned SSH host key. Remove it and add it again.");

            op.Stage(SConnect);
            Ops.SetConnection(opId, "Connecting");
            await SshSession.TcpCheckAsync(ctx.Host.Address, ctx.Host.Port, TimeSpan.FromSeconds(15), token);
            op.End(SConnect, TaskStageState.Done, $"{ctx.Host.Address}:{ctx.Host.Port}");
            op.Info($"TCP connection to {ctx.Host.Address}:{ctx.Host.Port} open.");

            op.Stage(SAuth);
            using var ssh = await ConnectAsync(ctx.Host.Address, ctx.Host.Port, ctx.Profile, ctx.Host.HostKeySha256, null, token);
            ssh.Output = op.Line;
            Ops.SetConnection(opId, "Connected");
            op.End(SAuth, TaskStageState.Done, $"{ctx.Profile.Username} ({ctx.Profile.Type})");
            op.Info($"Authentication successful as {ctx.Profile.Username}. Host key {ssh.HostKeyAlgorithm} SHA256:{ssh.HostKeySha256} matches.");

            op.Stage(SAdmin);
            var id = await ssh.RunRootAsync("id -u", TimeSpan.FromSeconds(30), token);
            if (!id.Success || id.Output.Trim() != "0")
                throw new InvalidOperationException($"Root access failed ({(id.Error.Trim().Length > 0 ? id.Error.Trim() : "sudo isn't allowed for this user")}). Check the sign-in's sudo rule.");
            op.End(SAdmin, TaskStageState.Done, ctx.Profile.Sudo == SudoMode.Root ? "signed in as root" : "sudo OK");

            await work(ctx, ssh, op, token);

            op.Stage(SReport);
            var wasOffline = ctx.Host.OfflineNotified;
            _store.UpdateLinuxHost(hostId, h => { h.LastContact = DateTimeOffset.Now; h.LastError = null; h.IdentityMismatch = false; h.OfflineNotified = false; });
            if (wasOffline) AuditLog.Success("Linux", $"{ctx.Host.Name} is reachable again.");
            if (_store.LinuxHostsSnapshot().FirstOrDefault(h => h.Id == hostId) is { } fresh)
                Ops.SetHostInfo(opId, $"{fresh.Os.PrettyName} · {fresh.Os.Family} · SSH {fresh.Address}:{fresh.Port}");
            Ops.Finish(opId, LinuxOperationState.Succeeded, op.Result, op.RestartNeeded);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Ops.Finish(opId, LinuxOperationState.Stopped, "Stopped: the server service is shutting down.");
            throw;
        }
        catch (OperationCanceledException)
        {
            Ops.Finish(opId, LinuxOperationState.Stopped, "Stopped by an administrator.");
            AuditLog.Warn("Linux", $"{ctx.Host.Name}: \"{title}\" stopped by an administrator.");
            _store.UpdateLinuxHost(hostId, h => AddHistory(h, title.ToLowerInvariant(), PackageAction.Upgrade, false, "Stopped by an administrator. If a package manager was interrupted, the next install finishes its work first.", trigger));
            return false;
        }
        catch (LinuxTaskFailedException ex)
        {
            // The computer was reachable; the task itself failed (recorded in its history and the log).
            Ops.Finish(opId, LinuxOperationState.Failed, ex.Message, op.RestartNeeded);
            _store.UpdateLinuxHost(hostId, h => { h.LastContact = DateTimeOffset.Now; h.LastError = null; });
            return false;
        }
        catch (HostKeyMismatchException ex)
        {
            Ops.SetConnection(opId, "Failed");
            Fail(ctx.Host, ex.Message, identity: true);
            Ops.Finish(opId, LinuxOperationState.Failed, ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            Ops.SetConnection(opId, "Failed");
            Fail(ctx.Host, ex.Message, identity: false);
            Ops.Finish(opId, LinuxOperationState.Failed, ex.Message);
            return false;
        }
        finally
        {
            if (parallelHeld) _parallel.Release();
            if (gateHeld) gate.Release();
        }
    }

    void Fail(LinuxHost host, string message, bool identity)
    {
        var notify = !host.OfflineNotified || (identity && !host.IdentityMismatch);
        _store.UpdateLinuxHost(host.Id, h => { h.LastError = message; h.IdentityMismatch = identity; h.OfflineNotified = true; });
        AuditLog.Warn("Linux", $"{host.Name} ({host.Address}): {message}");
        if (notify)
            _hub.Raise(NotifyEvent.LinuxUnreachable, identity ? NotifySeverity.Error : NotifySeverity.Warning,
                identity ? $"{host.Name}: SSH host key changed — not connecting" : $"{host.Name} can't be reached",
                identity ? $"{message} If the computer was rebuilt, remove it and add it again so its new key can be checked." : message, host.Name);
    }

    static void AddHistory(LinuxHost h, string name, PackageAction action, bool ok, string message, string trigger)
    {
        h.History.Insert(0, new DeploymentResult { Source = PackageSource.Linux, Id = name, Name = name, Action = action, Success = ok, Message = message, Trigger = trigger });
        if (h.History.Count > 300) h.History.RemoveRange(300, h.History.Count - 300);
    }

    static string Tail(SshResult r)
    {
        var text = (r.Error.Length > 0 && !r.Success ? r.Error : r.Output).Trim();
        var lines = text.Split('\n');
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 6))).Trim();
    }

    /// <summary>Stops a task before it changes anything because a restriction applies (recorded with the reasons).</summary>
    void Blocked(Context ctx, OpScope op, Compliance.GateResult gate, string trigger)
    {
        var why = string.Join("; ", gate.Reasons);
        op.Info("Deployment blocked: " + why);
        _store.UpdateLinuxHost(ctx.Host.Id, h => AddHistory(h, "software change", PackageAction.Upgrade, false, "Deployment blocked: " + why, trigger));
        AuditLog.Warn("Linux", $"{ctx.Host.Name}: {trigger.ToLowerInvariant()} blocked — {why}.");
        throw new LinuxTaskFailedException("Deployment blocked: " + why);
    }

    // ------------------------------------------------------------------ check (and keep the policy's packages installed)

    async Task<LinuxOsInfo> ProbeOsAsync(Context ctx, SshSession ssh, OpScope op, CancellationToken ct)
    {
        var os = LinuxOps.ParseProbe((await ssh.RunAsync(LinuxOps.ProbeCommand, TimeSpan.FromSeconds(30), ct)).Output);
        if (os.Family == PackageFamily.Unknown) throw new LinuxTaskFailedException("No supported package manager found (apt, dnf, yum or zypper).");
        op.Info($"Distribution: {os.PrettyName} · kernel {os.Kernel} · package provider: {os.Family}");
        Ops.SetHostInfo(op.Id, $"{os.PrettyName} · {os.Family} · SSH {ctx.Host.Address}:{ctx.Host.Port}");
        return os;
    }

    async Task<List<LinuxUpdate>> RefreshAndListAsync(Context ctx, SshSession ssh, OpScope op, LinuxOsInfo os, CancellationToken ct)
    {
        // Package cache (apt only): point apt at the server's caching proxy, or remove that setting.
        if (os.Family == PackageFamily.Apt)
        {
            string? proxy = null;
            if (_proxyPort() is int port && ctx.Policy?.Linux.UsePackageCache == true)
            {
                var me = (await ssh.RunAsync("echo $SSH_CONNECTION", TimeSpan.FromSeconds(15), ct)).Output.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (me != null) proxy = $"http://{(me.Contains(':') ? $"[{me}]" : me)}:{port}/";
            }
            await ssh.RunRootAsync(proxy != null ? LinuxOps.AptProxyOnCommand(proxy) : LinuxOps.AptProxyOffCommand, TimeSpan.FromSeconds(30), ct);
            if (proxy != null) op.Info($"apt uses the server's package cache ({proxy}).");
        }
        op.Stage(SRefresh);
        var refresh = await op.RootAsync(ssh, LinuxOps.RefreshCommand(os.Family), TimeSpan.FromMinutes(10), ct);
        op.End(SRefresh, refresh.Success ? TaskStageState.Done : TaskStageState.Failed, refresh.Success ? null : $"exit code {refresh.ExitCode} (some repositories may be unreachable)");
        op.Stage(SIdentify);
        var list = await ssh.RunRootAsync(LinuxOps.ListUpdatesCommand(os.Family), TimeSpan.FromMinutes(5), ct);
        var updates = LinuxOps.ParseUpdates(os.Family, list.Output);
        op.Info(updates.Count == 0 ? "No updates available." : $"{updates.Count} package(s) can be updated ({updates.Count(u => u.Security)} security): {string.Join(", ", updates.Take(20).Select(u => u.Name))}{(updates.Count > 20 ? "…" : "")}");
        op.End(SIdentify, TaskStageState.Done, updates.Count == 0 ? "up to date" : $"{updates.Count} update(s)");
        return updates;
    }

    /// <param name="readOnly">Inventory only: never install or remove policy packages (e.g. before a simulation).</param>
    public Task<bool> CheckAsync(string hostId, string trigger, CancellationToken stopping, bool readOnly = false) =>
        WithSessionAsync(hostId, readOnly ? "Refreshing inventory" : "Checking for updates", trigger, CheckStages, async (ctx, ssh, op, ct) =>
        {
            var os = await ProbeOsAsync(ctx, ssh, op, ct);
            var updates = await RefreshAndListAsync(ctx, ssh, op, os, ct);
            var reboot = (await ssh.RunAsync(LinuxOps.RebootRequiredCommand(os.Family), TimeSpan.FromSeconds(60), ct)).Output.Contains("REBOOT");
            if (reboot) op.Info("A restart is pending (earlier updates need it).");

            // Policy packages: install what's missing; remove what was taken out of the policy.
            var policies = _store.PoliciesSnapshot();
            var wanted = PolicyTree.EffectiveItems(policies, ctx.Host.PolicyNodeId, linux: true)
                .Where(e => policies.FirstOrDefault(p => p.Id == e.FromNodeId)?.Enabled == true).ToList();
            var names = wanted.Select(e => LinuxOps.NameFor(os.Family, e.Item.Id, e.Item.RpmName)).Distinct().ToList();
            var applied = ctx.Host.AppliedPackages.Select(a => a.Split('|', 2)).Where(a => a.Length == 2).ToList();
            // Only packages taken out of a policy this computer still gets its software from (moving a computer, or
            // deleting or disabling a policy, never uninstalls anything).
            var chain = PolicyTree.PolicyChain(policies, ctx.Host.PolicyNodeId);
            var removed = applied.Where(a =>
            {
                var policy = policies.FirstOrDefault(p => p.Id == a[0]);
                return policy is { Enabled: true } && chain.Contains(a[0]) && policy.Items.All(i => LinuxOps.NameFor(os.Family, i.Id, i.RpmName) != a[1]);
            }).Select(a => a[1]).Distinct().Where(n => !names.Contains(n)).ToList();

            var state = names.Count + removed.Count > 0
                ? LinuxOps.ParseInstalled((await ssh.RunAsync(LinuxOps.InstalledCommand(os.Family, names.Concat(removed)), TimeSpan.FromSeconds(60), ct)).Output)
                : new List<LinuxPackageState>();
            var missing = names.Where(n => state.FirstOrDefault(s => s.Name == n)?.Version == null).ToList();
            var toRemove = removed.Where(n => state.FirstOrDefault(s => s.Name == n)?.Version != null).ToList();

            var log = new List<(string Name, PackageAction Action, bool Ok, string Message)>();
            var packagesBlocked = false;
            if (readOnly && missing.Count + toRemove.Count > 0)
            {
                op.Info($"Read-only inventory: not installing {string.Join(", ", missing)}{(toRemove.Count > 0 ? $" or removing {string.Join(", ", toRemove)}" : "")}.");
                missing.Clear();
                toRemove.Clear();
                op.End(SPackages, TaskStageState.Skipped, "read-only inventory");
                packagesBlocked = true;
            }
            if (missing.Count + toRemove.Count > 0)
            {
                // Installing or removing policy packages is an automatic change: compliance mode and suspensions apply.
                var gate = Gate(ctx.Host, Compliance.DeploymentKind.AssignmentChange);
                var suspendedPkgs = SuspendedPackages();
                var blockedNames = missing.Concat(toRemove).Where(n => suspendedPkgs.Contains(n)).ToList();
                if (!gate.Allowed || blockedNames.Count > 0)
                {
                    var why = gate.Allowed ? $"emergency suspension of {string.Join(", ", blockedNames)}" : string.Join("; ", gate.Reasons);
                    op.Info($"Deployment blocked: {why}. Not installing/removing {string.Join(", ", (gate.Allowed ? blockedNames : missing.Concat(toRemove)))}.");
                    if (!gate.Allowed) { missing.Clear(); toRemove.Clear(); op.End(SPackages, TaskStageState.Skipped, "blocked: " + why); packagesBlocked = true; }
                    else { missing.RemoveAll(blockedNames.Contains); toRemove.RemoveAll(blockedNames.Contains); }
                }
            }
            if (missing.Count + toRemove.Count == 0 && !packagesBlocked) op.End(SPackages, TaskStageState.Skipped, names.Count == 0 ? "no policy packages" : "nothing to change");
            else op.Stage(SPackages);
            if (missing.Count > 0)
            {
                op.Info($"Installing policy packages: {string.Join(", ", missing)}");
                var r = await op.RootAsync(ssh, LinuxOps.InstallCommand(os.Family, missing), TimeSpan.FromMinutes(60), ct, main: true);
                foreach (var m in missing) log.Add((m, PackageAction.Install, r.Success, r.Success ? $"Installed (policy {ctx.Policy?.Name})." : Tail(r)));
                AuditLog.Write(r.Success ? AuditLevel.Success : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: install {string.Join(", ", missing)} — {(r.Success ? "succeeded" : "failed: " + Tail(r))}");
                if (!r.Success) _hub.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"{ctx.Host.Name}: install failed", $"{string.Join(", ", missing)}\n{Tail(r)}", ctx.Host.Name);
            }
            if (toRemove.Count > 0)
            {
                op.Info($"Removing packages taken out of the policy: {string.Join(", ", toRemove)}");
                var r = await op.RootAsync(ssh, LinuxOps.RemoveCommand(os.Family, toRemove), TimeSpan.FromMinutes(30), ct);
                foreach (var m in toRemove) log.Add((m, PackageAction.Uninstall, r.Success, r.Success ? "Removed: taken out of its policy." : Tail(r)));
                AuditLog.Write(r.Success ? AuditLevel.Warning : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: remove {string.Join(", ", toRemove)} (taken out of the policy) — {(r.Success ? "done" : "failed: " + Tail(r))}");
            }
            if (missing.Count + toRemove.Count > 0) op.End(SPackages, log.All(l => l.Ok) ? TaskStageState.Done : TaskStageState.Failed, $"{log.Count(l => l.Ok)}/{log.Count} OK");

            op.Stage(SVerify);
            if (names.Count > 0)
                state = LinuxOps.ParseInstalled((await ssh.RunAsync(LinuxOps.InstalledCommand(os.Family, names), TimeSpan.FromSeconds(60), ct)).Output);
            var notInstalled = names.Where(n => state.FirstOrDefault(s => s.Name == n)?.Version == null).ToList();
            foreach (var st in state.Where(x => names.Contains(x.Name))) op.Info($"{st.Name}: {st.Version ?? "not installed"}");
            op.End(SVerify, notInstalled.Count == 0 ? TaskStageState.Done : TaskStageState.Failed, names.Count == 0 ? "nothing to verify" : notInstalled.Count == 0 ? $"{names.Count} package(s) installed" : $"not installed: {string.Join(", ", notInstalled)}");

            op.Stage(SReport);
            var newSecurity = updates.Where(u => u.Security && ctx.Host.Updates.All(o => o.Name != u.Name || o.Available != u.Available)).ToList();
            var rebootNotify = reboot && !ctx.Host.RebootNotified;
            _store.UpdateLinuxHost(ctx.Host.Id, h =>
            {
                h.Os = os;
                h.Updates = updates;
                h.RebootRequired = reboot;
                h.RebootNotified = reboot && (h.RebootNotified || rebootNotify);
                h.Packages = state.Where(s => names.Contains(s.Name)).ToList();
                h.LastCheck = DateTimeOffset.Now;
                h.AppliedPackages = wanted.Select(w => $"{w.FromNodeId}|{LinuxOps.NameFor(os.Family, w.Item.Id, w.Item.RpmName)}").Distinct().ToList();
                foreach (var l in log) AddHistory(h, l.Name, l.Action, l.Ok, l.Message, trigger);
            });
            if (newSecurity.Count > 0)
                _hub.Raise(NotifyEvent.LinuxUpdates, NotifySeverity.Warning, $"{ctx.Host.Name}: {newSecurity.Count} security update(s) available",
                    string.Join(", ", newSecurity.Take(15).Select(u => $"{u.Name} {u.Available}")) + (newSecurity.Count > 15 ? "…" : ""), ctx.Host.Name);
            if (rebootNotify)
                _hub.Raise(NotifyEvent.LinuxRestartNeeded, NotifySeverity.Warning, $"{ctx.Host.Name} needs a restart", "Installed updates need a restart to take effect.", ctx.Host.Name);
            op.RestartNeeded = reboot;
            op.Result = (updates.Count == 0 ? "Up to date." : $"{updates.Count} update(s) available ({updates.Count(u => u.Security)} security).")
                        + (missing.Count > 0 ? $" Installed {string.Join(", ", missing.Except(notInstalled))}{(missing.Intersect(notInstalled).Any() ? $"; failed: {string.Join(", ", missing.Intersect(notInstalled))}" : "")}." : "")
                        + (toRemove.Count > 0 ? $" Removed {string.Join(", ", toRemove)}." : "")
                        + (reboot ? " A restart is needed." : "");
            AuditLog.Info("Linux", $"{ctx.Host.Name}: {trigger.ToLowerInvariant()} — {op.Result}");
            if (missing.Intersect(notInstalled).Any()) throw new LinuxTaskFailedException(op.Result);
        }, stopping);

    // ------------------------------------------------------------------ updates

    /// <summary>Installs updates (all allowed by the policy, or just <paramref name="only"/>), verifies them, then restarts if the policy says so.</summary>
    public Task<bool> UpdateAsync(string hostId, List<string> only, string trigger, CancellationToken stopping, Compliance.DeploymentKind kind = Compliance.DeploymentKind.Manual) =>
        WithSessionAsync(hostId, only.Count > 0 ? $"Updating {(only.Count == 1 ? only[0] : $"{only.Count} packages")}" : "Updating packages", trigger, UpdateStages, async (ctx, ssh, op, ct) =>
        {
            // Re-check eligibility right before changing anything (it may have changed while queued).
            var gate = Gate(ctx.Host, kind, only.Count == 1 ? only[0] : null);
            if (!gate.Allowed) Blocked(ctx, op, gate, trigger);
            var os = await ProbeOsAsync(ctx, ssh, op, ct);
            var available = await RefreshAndListAsync(ctx, ssh, op, os, ct);
            var policies = _store.PoliciesSnapshot();
            var held = PolicyTree.EffectiveItems(policies, ctx.Host.PolicyNodeId, linux: true).Where(e => e.Item.HoldUpdates)
                .Select(e => LinuxOps.NameFor(os.Family, e.Item.Id, e.Item.RpmName)).ToList();
            // Packages under an application-specific emergency suspension are held too.
            var suspended = SuspendedPackages().Where(p => available.Any(u => u.Name == p)).ToList();
            if (suspended.Count > 0) op.Info($"Held by emergency suspension: {string.Join(", ", suspended)}");
            held = held.Concat(suspended).Distinct().ToList();
            var scope = ctx.Policy?.Linux.Scope ?? LinuxUpdateScope.All;
            var pending = available.Where(u => (only.Count == 0 || only.Contains(u.Name)) && !held.Contains(u.Name) && (scope == LinuxUpdateScope.All || u.Security || only.Count > 0)).ToList();
            if (held.Count > 0) op.Info($"Held (not updated): {string.Join(", ", held)}");
            if (pending.Count == 0)
            {
                op.Result = available.Count == 0 ? "Nothing to update: already up to date."
                    : scope == LinuxUpdateScope.SecurityOnly && only.Count == 0 ? $"No security updates waiting ({available.Count} other update(s); this policy installs security updates only)."
                    : "Nothing to update (the selected updates are no longer available or are held).";
                op.Stage(SReport);
                _store.UpdateLinuxHost(ctx.Host.Id, h => { h.Os = os; h.Updates = available; h.LastCheck = DateTimeOffset.Now; });
                return;
            }
            op.Info($"Updating {pending.Count} package(s): {string.Join(", ", pending.Take(30).Select(u => $"{u.Name} {u.Installed} → {u.Available}"))}{(pending.Count > 30 ? "…" : "")}");

            var terminal = ctx.Policy?.Linux.NotifyTerminal ?? true;
            if (terminal)
            {
                op.Stage(SNotify);
                await ssh.RunAsync(LinuxOps.WallCommand($"Software Centre: your IT administrator is installing {pending.Count} update(s) on this computer."), TimeSpan.FromSeconds(15), ct);
            }
            else op.End(SNotify, TaskStageState.Skipped, "turned off in the policy");

            op.Stage(SDownload);
            var cmd = LinuxOps.UpgradeCommand(os.Family, scope, only, held, available.Where(u => u.Security).Select(u => u.Name).ToList());
            var r = await op.RootAsync(ssh, cmd, TimeSpan.FromMinutes(90), ct, main: true);
            if (Ops.RunningStage(op.Id) == SDownload) op.Stage(SInstall);   // nothing printed the install phase
            op.End(SInstall, r.Success ? TaskStageState.Done : TaskStageState.Failed, $"exit code {r.ExitCode}");
            var summary = string.Join(", ", pending.Take(12).Select(u => $"{u.Name} {u.Available}")) + (pending.Count > 12 ? $" and {pending.Count - 12} more" : "");

            // Don't trust output alone: check what's actually installed now.
            op.Stage(SVerify);
            var state = LinuxOps.ParseInstalled((await ssh.RunAsync(LinuxOps.InstalledCommand(os.Family, pending.Select(u => u.Name)), TimeSpan.FromSeconds(90), ct)).Output);
            var verified = new List<string>();
            var notUpdated = new List<string>();
            foreach (var u in pending)
            {
                var now = state.FirstOrDefault(x => x.Name == u.Name)?.Version;
                if (LinuxOps.SameVersion(now, u.Available) || (now != null && u.Installed != null && !LinuxOps.SameVersion(now, u.Installed))) verified.Add(u.Name);
                else notUpdated.Add($"{u.Name} (still {now ?? "not installed"})");
            }
            op.Info($"Verified {verified.Count} of {pending.Count} update(s) installed.{(notUpdated.Count > 0 ? " Not updated: " + string.Join(", ", notUpdated.Take(15)) : "")}");
            // Packages the manager keeps back (e.g. they need new dependencies) aren't a failure if the command succeeded.
            var failed = !r.Success || verified.Count == 0;
            op.End(SVerify, notUpdated.Count == 0 ? TaskStageState.Done : failed ? TaskStageState.Failed : TaskStageState.Done, $"{verified.Count}/{pending.Count} verified");

            var left = await ssh.RunRootAsync(LinuxOps.ListUpdatesCommand(os.Family), TimeSpan.FromMinutes(5), ct);
            var leftUpdates = LinuxOps.ParseUpdates(os.Family, left.Output);
            var reboot = (await ssh.RunAsync(LinuxOps.RebootRequiredCommand(os.Family), TimeSpan.FromSeconds(60), ct)).Output.Contains("REBOOT");
            op.RestartNeeded = reboot;
            AuditLog.Write(!failed ? notUpdated.Count == 0 ? AuditLevel.Success : AuditLevel.Warning : AuditLevel.Error, "Linux",
                $"{ctx.Host.Name}: {trigger.ToLowerInvariant()} — exit code {r.ExitCode}, {verified.Count}/{pending.Count} verified: {summary}{(r.Success ? "" : ". " + Tail(r))}");
            _store.UpdateLinuxHost(ctx.Host.Id, h =>
            {
                h.Os = os;
                h.Updates = leftUpdates;
                h.RebootRequired = reboot;
                h.LastCheck = DateTimeOffset.Now;
                AddHistory(h, pending.Count == 1 ? pending[0].Name : "updates", PackageAction.Upgrade, !failed,
                    !failed ? $"Installed and verified {verified.Count} update(s): {summary}.{(notUpdated.Count > 0 ? $" Not updated (kept back): {string.Join(", ", notUpdated.Take(10))}." : "")}" : $"Exit code {r.ExitCode}; {verified.Count}/{pending.Count} verified. {Tail(r)}", trigger);
            });
            if (reboot && !ctx.Host.RebootNotified)
            {
                _store.UpdateLinuxHost(ctx.Host.Id, h => h.RebootNotified = true);
                _hub.Raise(NotifyEvent.LinuxRestartNeeded, NotifySeverity.Warning, $"{ctx.Host.Name} needs a restart", "Updates were installed that need a restart to take effect.", ctx.Host.Name);
            }
            if (failed)
            {
                _hub.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"{ctx.Host.Name}: updates failed", $"Exit code {r.ExitCode}. {Tail(r)}", ctx.Host.Name);
                op.End(SRestart, TaskStageState.Skipped);
                throw new LinuxTaskFailedException($"Updates failed: exit code {r.ExitCode}, {verified.Count} of {pending.Count} verified. {Tail(r)}".Trim());
            }
            var restart = await MaybeRestartAsync(ctx, ssh, op, reboot, true, terminal, ct);
            op.Result = $"Installed and verified {verified.Count} update(s)."
                        + (notUpdated.Count > 0 ? $" {notUpdated.Count} kept back by the package manager." : "")
                        + (leftUpdates.Count > 0 ? $" {leftUpdates.Count} still waiting." : " Up to date.")
                        + (restart != null ? $" {restart}" : reboot ? " A restart is needed." : " No restart needed.");
        }, stopping);

    /// <summary>
    /// Installs packages now (from the computer's policy, or any other package). Policy packages would be installed at
    /// the next check anyway; installed packages are kept up to date by the policy's updates like everything else.
    /// </summary>
    public Task<bool> InstallNowAsync(string hostId, List<string> packages, string by, CancellationToken stopping) =>
        WithSessionAsync(hostId, $"Installing {string.Join(", ", packages)}", $"Installed by {by}", InstallStages, async (ctx, ssh, op, ct) =>
        {
            var names = packages.Where(LinuxOps.IsSafePackageName).Distinct().ToList();
            if (names.Count == 0) throw new LinuxTaskFailedException("No valid package names.");
            foreach (var n in names)
            {
                var gate = Gate(ctx.Host, Compliance.DeploymentKind.Manual, n);
                if (!gate.Allowed) Blocked(ctx, op, gate, $"Installed by {by}");
            }
            var os = await ProbeOsAsync(ctx, ssh, op, ct);
            if (os.Family == PackageFamily.Apt)
            {
                op.Stage(SRefresh);
                var refresh = await op.RootAsync(ssh, LinuxOps.RefreshCommand(os.Family), TimeSpan.FromMinutes(10), ct);
                op.End(SRefresh, refresh.Success ? TaskStageState.Done : TaskStageState.Failed);
            }
            else op.End(SRefresh, TaskStageState.Skipped, $"{os.Family} refreshes as it installs");
            op.Stage(SDownload);
            var r = await op.RootAsync(ssh, LinuxOps.InstallCommand(os.Family, names), TimeSpan.FromMinutes(60), ct, main: true);
            if (Ops.RunningStage(op.Id) == SDownload) op.Stage(SInstall);
            op.End(SInstall, r.Success ? TaskStageState.Done : TaskStageState.Failed, $"exit code {r.ExitCode}");

            op.Stage(SVerify);
            var policyNames = PolicyTree.EffectiveItems(_store.PoliciesSnapshot(), ctx.Host.PolicyNodeId, linux: true)
                .Select(e => LinuxOps.NameFor(os.Family, e.Item.Id, e.Item.RpmName)).Distinct().ToList();
            var state = LinuxOps.ParseInstalled((await ssh.RunAsync(LinuxOps.InstalledCommand(os.Family, policyNames.Concat(names).Distinct()), TimeSpan.FromSeconds(60), ct)).Output);
            var installed = names.Where(n => state.FirstOrDefault(x => x.Name == n)?.Version != null).ToList();
            foreach (var n in names) op.Info($"{n}: {state.FirstOrDefault(x => x.Name == n)?.Version ?? "not installed"}");
            op.End(SVerify, installed.Count == names.Count ? TaskStageState.Done : TaskStageState.Failed, $"{installed.Count}/{names.Count} installed");

            op.Stage(SReport);
            _store.UpdateLinuxHost(ctx.Host.Id, h =>
            {
                h.Packages = state.Where(x => policyNames.Contains(x.Name)).ToList();
                foreach (var n in names)
                {
                    var v = state.FirstOrDefault(x => x.Name == n)?.Version;
                    AddHistory(h, n, PackageAction.Install, v != null, v != null ? $"Installed {v} (by {by}; kept up to date by the policy's updates)." : $"Exit code {r.ExitCode}. {Tail(r)}", $"Installed by {by}");
                }
            });
            var ok = r.Success && installed.Count == names.Count;
            AuditLog.Write(ok ? AuditLevel.Success : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: {by} installed {string.Join(", ", names)} — exit code {r.ExitCode}, {installed.Count}/{names.Count} verified");
            if (!ok)
            {
                _hub.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"{ctx.Host.Name}: install failed", $"{string.Join(", ", names)}\n{Tail(r)}", ctx.Host.Name);
                throw new LinuxTaskFailedException($"Install failed: exit code {r.ExitCode}, {installed.Count} of {names.Count} installed. {Tail(r)}".Trim());
            }
            op.Result = $"Installed and verified {string.Join(", ", names.Select(n => $"{n} {state.FirstOrDefault(x => x.Name == n)?.Version}".Trim()))}.";
        }, stopping);

    /// <returns>What was scheduled, or null when the policy doesn't restart.</returns>
    async Task<string?> MaybeRestartAsync(Context ctx, SshSession ssh, OpScope op, bool rebootRequired, bool installedSomething, bool terminal, CancellationToken ct)
    {
        var sc = ctx.Policy?.Schedule ?? new UpdateSchedule();
        var needed = sc.Reboot == RebootBehaviour.Always ? installedSomething : sc.Reboot == RebootBehaviour.IfRequired && rebootRequired;
        if (!needed)
        {
            op.End(SRestart, TaskStageState.Skipped, sc.Reboot == RebootBehaviour.Never ? "policy never restarts" : "not needed");
            return null;
        }
        var gate = Gate(ctx.Host, Compliance.DeploymentKind.AutomaticRestart);
        if (!gate.Allowed)
        {
            op.Info($"Restart not scheduled: {string.Join("; ", gate.Reasons)}. A restart is still needed and is reported as pending.");
            op.End(SRestart, TaskStageState.Skipped, "blocked: " + string.Join("; ", gate.Reasons));
            return "Restart needed but blocked (" + string.Join("; ", gate.Reasons) + ").";
        }
        op.Stage(SRestart);
        string when, text;
        DateTimeOffset at;
        if (sc.RestartTiming == RestartTiming.AtTime)
        {
            var now = DateTime.Now;
            var t = now.Date.AddHours(Math.Clamp(sc.RestartAtHour, 0, 23));
            if (t <= now.AddMinutes(5)) t = t.AddDays(1);
            when = $"{sc.RestartAtHour:00}:00";
            at = t;
            text = $"This computer will restart at {when} to finish installing updates (Software Centre).";
        }
        else
        {
            var minutes = Math.Clamp(sc.RebootDelayMinutes, 1, 240);
            when = $"+{minutes}";
            at = DateTimeOffset.Now.AddMinutes(minutes);
            text = $"This computer will restart in {minutes} minute(s) to finish installing updates (Software Centre). Please save your work.";
        }
        if (terminal) await ssh.RunAsync(LinuxOps.WallCommand(text), TimeSpan.FromSeconds(15), ct);
        var r = await op.RootAsync(ssh, LinuxOps.RestartCommand(when, text), TimeSpan.FromSeconds(30), ct);
        op.End(SRestart, r.Success ? TaskStageState.Done : TaskStageState.Failed, r.Success ? $"at {at:HH:mm}" : $"exit code {r.ExitCode}");
        _store.UpdateLinuxHost(ctx.Host.Id, h =>
        {
            if (r.Success) h.RestartScheduledFor = at;
            AddHistory(h, "restart", PackageAction.Upgrade, r.Success, r.Success ? $"Restart scheduled for {at:ddd HH:mm} (policy restart setting)." : Tail(r), "Policy restart");
        });
        if (r.Success)
            _hub.Raise(NotifyEvent.Restart, NotifySeverity.Info, $"{ctx.Host.Name} restarts at {at:HH:mm}", "To finish installing updates (policy restart setting).", ctx.Host.Name);
        return r.Success ? $"Restart scheduled for {at:HH:mm} (policy setting)." : "Couldn't schedule the restart.";
    }

    public Task<bool> RestartNowAsync(string hostId, string by, CancellationToken stopping) =>
        WithSessionAsync(hostId, "Restarting", $"Requested by {by}", RestartStages, async (ctx, ssh, op, ct) =>
        {
            var gate = Gate(ctx.Host, Compliance.DeploymentKind.Manual);
            if (!gate.Allowed) Blocked(ctx, op, gate, $"Requested by {by}");
            var text = $"This computer will restart in 1 minute (requested by {by} in Software Centre).";
            op.Stage(SNotify);
            await ssh.RunAsync(LinuxOps.WallCommand(text), TimeSpan.FromSeconds(15), ct);
            op.Stage(SRestart);
            var r = await op.RootAsync(ssh, LinuxOps.RestartCommand("+1", text), TimeSpan.FromSeconds(30), ct, main: true);
            op.Stage(SReport);
            _store.UpdateLinuxHost(ctx.Host.Id, h => AddHistory(h, "restart", PackageAction.Upgrade, r.Success, r.Success ? $"Restart requested by {by}." : Tail(r), "Admin"));
            AuditLog.Warn("Linux", $"{ctx.Host.Name}: restart requested by {by}.");
            if (!r.Success) throw new LinuxTaskFailedException($"Restart failed (exit code {r.ExitCode}): {Tail(r)}");
            _store.UpdateLinuxHost(ctx.Host.Id, h => { h.RestartScheduledFor = DateTimeOffset.Now.AddMinutes(1); h.RebootRequired = false; h.RebootNotified = false; });
            op.Result = "Restarting in 1 minute. Use Check now in a few minutes to confirm it's back.";
        }, stopping);

    // ------------------------------------------------------------------ package search

    /// <summary>Searches package names: on a reachable managed computer of each family, else public sources.</summary>
    public async Task<LinuxPackageSearchResult> SearchPackagesAsync(string query, List<RepoFamily> families, CancellationToken ct)
    {
        var q = query.Trim().ToLowerInvariant();
        var result = new LinuxPackageSearchResult();
        if (!LinuxPackageSearch.IsValidQuery(q)) { result.Notes.Add("Type a package name (letters, digits, . + _ -)."); return result; }
        var hosts = _store.LinuxHostsSnapshot().Where(h => h.LastError == null && !h.IdentityMismatch && h.Os.Family != PackageFamily.Unknown)
            .OrderByDescending(h => h.LastContact).ToList();
        var tasks = families.Distinct().Select(async family =>
        {
            foreach (var host in hosts.Where(h => LinuxPackageSearch.FamilyOf(h.Os.Family) == family).Take(2))
            {
                var ctx = Resolve(host.Id, out _);
                if (ctx == null) continue;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    using var ssh = await ConnectAsync(host.Address, host.Port, ctx.Profile, host.HostKeySha256, null, timeout.Token);
                    var (cmd, root) = LinuxPackageSearch.Command(host.Os.Family, q);
                    var r = root ? await ssh.RunRootAsync(cmd, TimeSpan.FromSeconds(18), timeout.Token) : await ssh.RunAsync(cmd, TimeSpan.FromSeconds(18), timeout.Token);
                    var source = $"{host.Name} ({host.Os.PrettyName})";
                    return (LinuxPackageSearch.Parse(host.Os.Family, r.Output, q, source), $"{LinuxPackageSearch.FamilyLabel(family)}: searched the repositories configured on {source}.");
                }
                catch (Exception) when (!ct.IsCancellationRequested) { }
            }
            var (hits, note) = await LinuxPackageSearch.OnlineAsync(family, q, ct);
            return (hits, note);
        }).ToList();
        foreach (var (hits, note) in await Task.WhenAll(tasks))
        {
            result.Hits.AddRange(hits);
            result.Notes.Add(note);
        }
        result.Hits = LinuxPackageSearch.Rank(result.Hits, q);
        return result;
    }

    // ------------------------------------------------------------------ adding computers

    /// <summary>
    /// Connects to a computer that isn't added yet: records its SSH host key (or checks it against FreeIPA), reads the
    /// OS and confirms sudo works. Nothing is changed on the computer.
    /// </summary>
    public async Task<LinuxProbeResult> ProbeAsync(LinuxHostInput input, CancellationToken ct)
    {
        var result = new LinuxProbeResult();
        var profileId = input.AuthProfileId ?? PolicyTree.GoverningLinuxPolicy(_store.PoliciesSnapshot(), input.PolicyNodeId)?.Linux.AuthProfileId;
        var profile = profileId == null ? null : _store.CredentialProfileRaw(profileId);
        if (profile == null) { result.Error = "Choose a sign-in for the computer or its policy."; return result; }

        List<string>? ipaKeys = null;
        if (profile.Type == CredentialType.FreeIpa && profile.VerifyHostKeysWithIpa && !string.IsNullOrWhiteSpace(profile.IpaUrl))
        {
            try
            {
                using var ipa = new FreeIpaClient(profile.IpaUrl!, profile.IpaCertThumbprint);
                await ipa.LoginAsync(profile.IpaUser ?? "", SecretBox.Unprotect(profile.EncIpaPassword) ?? "", ct);
                ipaKeys = await ipa.HostKeysAsync(input.Address.Contains('.') ? input.Address : input.Name, ct);
            }
            catch (Exception ex) { result.Error = $"FreeIPA: {ex.Message}"; return result; }
        }
        try
        {
            using var ssh = await ConnectAsync(input.Address, input.Port, profile, null, _ => true, ct);
            result.Connected = true;
            result.HostKeyAlgorithm = ssh.HostKeyAlgorithm;
            result.HostKeySha256 = ssh.HostKeySha256;
            if (ipaKeys != null)
            {
                result.HostKeyVerifiedByIpa = ipaKeys.Contains(ssh.HostKeySha256);
                result.HostKeyMismatch = ipaKeys.Count > 0 && !result.HostKeyVerifiedByIpa;
            }
            result.Os = LinuxOps.ParseProbe((await ssh.RunAsync(LinuxOps.ProbeCommand, TimeSpan.FromSeconds(30), ct)).Output);
            var sudo = await ssh.RunRootAsync("id -u", TimeSpan.FromSeconds(30), ct);
            result.SudoOk = sudo.Success && sudo.Output.Trim() == "0";
            result.SudoMessage = result.SudoOk ? "Administrator (root) access works." : $"Root access failed: {(sudo.Error.Trim().Length > 0 ? sudo.Error.Trim() : "sudo isn't allowed")}. Add a sudo rule for this user (see the README).";
        }
        catch (Exception ex) { result.Error = ex.Message; }
        return result;
    }

    public async Task<List<IpaHost>> IpaHostsAsync(string profileId, CancellationToken ct)
    {
        var profile = _store.CredentialProfileRaw(profileId) ?? throw new InvalidOperationException("Sign-in not found.");
        if (profile.Type != CredentialType.FreeIpa || string.IsNullOrWhiteSpace(profile.IpaUrl)) throw new InvalidOperationException("That sign-in isn't a FreeIPA one.");
        using var ipa = new FreeIpaClient(profile.IpaUrl!, profile.IpaCertThumbprint);
        await ipa.LoginAsync(profile.IpaUser ?? "", SecretBox.Unprotect(profile.EncIpaPassword) ?? "", ct);
        if (string.IsNullOrEmpty(profile.IpaCertThumbprint) && ipa.ObservedThumbprint != null) _store.PinIpaCertificate(profileId, ipa.ObservedThumbprint);
        var hosts = await ipa.HostsAsync(profile.IpaHostGroup, ct);
        var existing = _store.LinuxHostsSnapshot().Select(h => h.Address.ToLowerInvariant()).ToHashSet();
        foreach (var h in hosts) h.AlreadyAdded = existing.Contains(h.Fqdn.ToLowerInvariant());
        return hosts;
    }

    /// <summary>Tests a FreeIPA sign-in: logs in, pins the IPA certificate and counts the hosts it can see.</summary>
    public async Task<string> TestIpaAsync(string profileId, CancellationToken ct)
    {
        var hosts = await IpaHostsAsync(profileId, ct);
        var p = _store.CredentialProfileRaw(profileId);
        return $"Signed in to FreeIPA. {hosts.Count} host(s){(string.IsNullOrWhiteSpace(p?.IpaHostGroup) ? "" : $" in host group {p!.IpaHostGroup}")}. IPA certificate {ServerCertificate.Format(p?.IpaCertThumbprint ?? "")} is pinned.";
    }
}

/// <summary>A task on a reachable computer failed (as opposed to not being able to connect).</summary>
public sealed class LinuxTaskFailedException(string message) : Exception(message);
