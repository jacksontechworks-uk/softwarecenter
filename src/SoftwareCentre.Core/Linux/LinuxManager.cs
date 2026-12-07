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
    public LinuxOperations Ops { get; } = new();
    /// <summary>What the server is doing on each computer right now (shown in the console).</summary>
    public Dictionary<string, string> Activity => Ops.List().Where(o => o.IsRunning).GroupBy(o => o.HostId).ToDictionary(g => g.Key, g => g.First().Step);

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
                    var every = TimeSpan.FromHours(Math.Max(1, policy?.Linux.CheckEveryHours ?? 6));
                    var checkDue = host.LastCheck == null || DateTimeOffset.Now - host.LastCheck > every;
                    var sc = policy?.Schedule ?? new UpdateSchedule();
                    var now = DateTime.Now;
                    var windowKey = sc.Timing == UpdateTiming.Immediately ? null : sc.WindowKey(now);
                    var updateDue = policy is { Enabled: true, UpdateMode: PolicyUpdateMode.Automatic } && host.Updates.Count > 0 && sc.IsOpen(now)
                                    && (windowKey == null || host.LastWindowKey != windowKey) && !host.IdentityMismatch;
                    if (!checkDue && !updateDue) continue;
                    tasks.Add(Task.Run(async () =>
                    {
                        if (checkDue) await CheckAsync(host.Id, "Scheduled check", ct);
                        if (updateDue)
                        {
                            await UpdateAsync(host.Id, new List<string>(), "Automatic update", ct);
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

    /// <summary>The operation a piece of work runs in: its step text, terminal and outcome.</summary>
    sealed class OpScope(LinuxOperations ops, string id)
    {
        public string Id => id;
        public string Result = "Done.";
        public bool RestartNeeded;
        public void Step(string text) => ops.Step(id, text);
        public void Line(string text) => ops.Write(id, text);
    }

    /// <summary>
    /// Runs work on a computer with its own lock and the global limit, as a live operation (terminal output, can be
    /// stopped), recording errors on the computer.
    /// </summary>
    async Task<bool> WithSessionAsync(string hostId, string activity, string trigger, Func<Context, SshSession, OpScope, CancellationToken, Task> work, CancellationToken ct)
    {
        var ctx = Resolve(hostId, out var error);
        var hostName = ctx?.Host.Name ?? _store.LinuxHostsSnapshot().FirstOrDefault(h => h.Id == hostId)?.Name ?? hostId;
        var (opId, token) = Ops.Start(hostId, hostName, activity, trigger, ct);
        var scope = new OpScope(Ops, opId);
        if (ctx == null)
        {
            _store.UpdateLinuxHost(hostId, h => h.LastError = error);
            Ops.Finish(opId, LinuxOperationState.Failed, error ?? "Couldn't start.");
            return false;
        }
        var gate = _hostLocks.GetOrAdd(hostId, _ => new SemaphoreSlim(1));
        var gateHeld = false;
        var parallelHeld = false;
        try
        {
            if (gate.CurrentCount == 0) scope.Step("Waiting for the computer's previous task to finish");
            await gate.WaitAsync(token);
            gateHeld = true;
            await _parallel.WaitAsync(token);
            parallelHeld = true;
            if (string.IsNullOrEmpty(ctx.Host.HostKeySha256)) throw new InvalidOperationException("This computer has no pinned SSH host key. Remove it and add it again.");
            scope.Step($"Connecting to {ctx.Host.Address}:{ctx.Host.Port} as {ctx.Profile.Username}");
            using var ssh = await ConnectAsync(ctx.Host.Address, ctx.Host.Port, ctx.Profile, ctx.Host.HostKeySha256, null, token);
            ssh.Output = scope.Line;
            scope.Line($"Connected (host key {ssh.HostKeyAlgorithm} SHA256:{ssh.HostKeySha256} ✓).");
            scope.Step(activity);
            await work(ctx, ssh, scope, token);
            var wasOffline = ctx.Host.OfflineNotified;
            _store.UpdateLinuxHost(hostId, h => { h.LastContact = DateTimeOffset.Now; h.LastError = null; h.IdentityMismatch = false; h.OfflineNotified = false; });
            if (wasOffline) AuditLog.Success("Linux", $"{ctx.Host.Name} is reachable again.");
            Ops.Finish(opId, LinuxOperationState.Succeeded, scope.Result, scope.RestartNeeded);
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
            AuditLog.Warn("Linux", $"{ctx.Host.Name}: \"{activity}\" stopped by an administrator.");
            _store.UpdateLinuxHost(hostId, h => AddHistory(h, activity.ToLowerInvariant(), PackageAction.Upgrade, false, "Stopped by an administrator. If a package manager was interrupted, the next update finishes its work first.", trigger));
            return false;
        }
        catch (LinuxTaskFailedException ex)
        {
            // The computer was reachable; the task itself failed (already recorded in its history and the log).
            Ops.Finish(opId, LinuxOperationState.Failed, ex.Message, scope.RestartNeeded);
            _store.UpdateLinuxHost(hostId, h => { h.LastContact = DateTimeOffset.Now; h.LastError = null; });
            return false;
        }
        catch (HostKeyMismatchException ex)
        {
            Fail(ctx.Host, ex.Message, identity: true);
            Ops.Finish(opId, LinuxOperationState.Failed, ex.Message);
            return false;
        }
        catch (Exception ex)
        {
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

    // ------------------------------------------------------------------ check (and keep the policy's packages installed)

    public Task<bool> CheckAsync(string hostId, string trigger, CancellationToken stopping) =>
        WithSessionAsync(hostId, "Checking for updates", trigger, async (ctx, ssh, op, ct) =>
        {
            var os = LinuxOps.ParseProbe((await ssh.RunAsync(LinuxOps.ProbeCommand, TimeSpan.FromSeconds(30), ct)).Output);
            if (os.Family == PackageFamily.Unknown) throw new InvalidOperationException("No supported package manager found (apt, dnf, yum or zypper).");

            // Package cache (apt only): point apt at the server's caching proxy, or remove that setting.
            string? proxy = null;
            if (_proxyPort() is int port && ctx.Policy?.Linux.UsePackageCache == true)
            {
                // The server's address as this computer sees it (first field of SSH_CONNECTION is our IP).
                var me = (await ssh.RunAsync("echo $SSH_CONNECTION", TimeSpan.FromSeconds(15), ct)).Output.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (me != null) proxy = $"http://{(me.Contains(':') ? $"[{me}]" : me)}:{port}/";
            }
            if (os.Family == PackageFamily.Apt)
                await ssh.RunRootAsync(ctx.Policy?.Linux.UsePackageCache == true && proxy != null ? LinuxOps.AptProxyOnCommand(proxy) : LinuxOps.AptProxyOffCommand, TimeSpan.FromSeconds(30), ct);

            op.Line($"{os.PrettyName} · kernel {os.Kernel} · {os.Family}");
            op.Step("Refreshing package lists and checking for updates");
            var check = await ssh.RunRootAsync(LinuxOps.CheckUpdatesCommand(os.Family), TimeSpan.FromMinutes(10), ct);
            var updates = LinuxOps.ParseUpdates(os.Family, check.Output);
            var reboot = (await ssh.RunAsync(LinuxOps.RebootRequiredCommand(os.Family), TimeSpan.FromSeconds(60), ct)).Output.Contains("REBOOT");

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
            if (missing.Count > 0)
            {
                op.Step($"Installing {string.Join(", ", missing)} (policy packages)");
                var r = await ssh.RunRootAsync(LinuxOps.InstallCommand(os.Family, missing), TimeSpan.FromMinutes(60), ct);
                foreach (var m in missing) log.Add((m, PackageAction.Install, r.Success, r.Success ? $"Installed (policy {ctx.Policy?.Name})." : Tail(r)));
                AuditLog.Write(r.Success ? AuditLevel.Success : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: install {string.Join(", ", missing)} — {(r.Success ? "succeeded" : "failed: " + Tail(r))}");
                if (!r.Success) _hub.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"{ctx.Host.Name}: install failed", $"{string.Join(", ", missing)}\n{Tail(r)}", ctx.Host.Name);
            }
            if (toRemove.Count > 0)
            {
                op.Step($"Removing {string.Join(", ", toRemove)} (taken out of the policy)");
                var r = await ssh.RunRootAsync(LinuxOps.RemoveCommand(os.Family, toRemove), TimeSpan.FromMinutes(30), ct);
                foreach (var m in toRemove) log.Add((m, PackageAction.Uninstall, r.Success, r.Success ? "Removed: taken out of its policy." : Tail(r)));
                AuditLog.Write(r.Success ? AuditLevel.Warning : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: remove {string.Join(", ", toRemove)} (taken out of the policy) — {(r.Success ? "done" : "failed: " + Tail(r))}");
            }
            if (missing.Count + toRemove.Count > 0)
                state = LinuxOps.ParseInstalled((await ssh.RunAsync(LinuxOps.InstalledCommand(os.Family, names), TimeSpan.FromSeconds(60), ct)).Output);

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
            var failed = log.Count(l => !l.Ok);
            op.RestartNeeded = reboot;
            op.Result = (updates.Count == 0 ? "Up to date." : $"{updates.Count} update(s) available ({updates.Count(u => u.Security)} security).")
                        + (missing.Count > 0 ? $" Installed {string.Join(", ", missing)}{(failed > 0 ? " — failed, see the output" : "")}." : "")
                        + (toRemove.Count > 0 ? $" Removed {string.Join(", ", toRemove)}." : "")
                        + (reboot ? " A restart is needed." : "");
            AuditLog.Info("Linux", $"{ctx.Host.Name}: {trigger.ToLowerInvariant()} — {op.Result}");
        }, stopping);

    // ------------------------------------------------------------------ updates

    /// <summary>Installs updates (all allowed by the policy, or just <paramref name="only"/>), then restarts if the policy says so.</summary>
    public Task<bool> UpdateAsync(string hostId, List<string> only, string trigger, CancellationToken stopping) =>
        WithSessionAsync(hostId, only.Count > 0 ? $"Installing {only.Count} update(s)" : "Installing updates", trigger, async (ctx, ssh, op, ct) =>
        {
            var os = ctx.Host.Os.Family != PackageFamily.Unknown ? ctx.Host.Os : LinuxOps.ParseProbe((await ssh.RunAsync(LinuxOps.ProbeCommand, TimeSpan.FromSeconds(30), ct)).Output);
            var policies = _store.PoliciesSnapshot();
            var held = PolicyTree.EffectiveItems(policies, ctx.Host.PolicyNodeId, linux: true).Where(e => e.Item.HoldUpdates)
                .Select(e => LinuxOps.NameFor(os.Family, e.Item.Id, e.Item.RpmName)).ToList();
            var scope = ctx.Policy?.Linux.Scope ?? LinuxUpdateScope.All;
            var pending = ctx.Host.Updates.Where(u => (only.Count == 0 || only.Contains(u.Name)) && !held.Contains(u.Name) && (scope == LinuxUpdateScope.All || u.Security || only.Count > 0)).ToList();
            if (pending.Count == 0 && only.Count == 0 && ctx.Host.Updates.Count > 0 && scope == LinuxUpdateScope.SecurityOnly)
            {
                op.Result = "No security updates waiting (this policy installs security updates only).";
                return;
            }
            var terminal = ctx.Policy?.Linux.NotifyTerminal ?? true;
            if (terminal) await ssh.RunAsync(LinuxOps.WallCommand($"Software Centre: your IT administrator is installing {(pending.Count > 0 ? pending.Count.ToString() : "")} update(s) on this computer."), TimeSpan.FromSeconds(15), ct);

            var cmd = LinuxOps.UpgradeCommand(os.Family, scope, only, held, ctx.Host.Updates.Where(u => u.Security).Select(u => u.Name).ToList());
            op.Step(pending.Count > 0 ? $"Installing {pending.Count} update(s)" : "Installing updates");
            var r = await ssh.RunRootAsync(cmd, TimeSpan.FromMinutes(90), ct);
            op.Line($"Exit code {r.ExitCode}.");
            var summary = pending.Count > 0 ? string.Join(", ", pending.Take(12).Select(u => $"{u.Name} {u.Available}")) + (pending.Count > 12 ? $" and {pending.Count - 12} more" : "") : "available updates";
            AuditLog.Write(r.Success ? AuditLevel.Success : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: {trigger.ToLowerInvariant()} — {(r.Success ? "installed" : "failed")}: {summary}{(r.Success ? "" : ". " + Tail(r))}");
            if (!r.Success) _hub.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"{ctx.Host.Name}: updates failed", Tail(r), ctx.Host.Name);

            // Refresh the picture after installing.
            op.Step("Checking what's left and whether a restart is needed");
            var check = await ssh.RunRootAsync(LinuxOps.CheckUpdatesCommand(os.Family).Replace("apt-get update -q 1>&2; ", ""), TimeSpan.FromMinutes(5), ct);
            var reboot = (await ssh.RunAsync(LinuxOps.RebootRequiredCommand(os.Family), TimeSpan.FromSeconds(60), ct)).Output.Contains("REBOOT");
            _store.UpdateLinuxHost(ctx.Host.Id, h =>
            {
                h.Updates = LinuxOps.ParseUpdates(os.Family, check.Output);
                h.RebootRequired = reboot;
                h.LastCheck = DateTimeOffset.Now;
                AddHistory(h, pending.Count == 1 ? pending[0].Name : "updates", PackageAction.Upgrade, r.Success,
                    r.Success ? $"Installed {pending.Count} update(s): {summary}." : Tail(r), trigger);
            });

            var left = LinuxOps.ParseUpdates(os.Family, check.Output).Count;
            if (reboot && !ctx.Host.RebootNotified)
            {
                _store.UpdateLinuxHost(ctx.Host.Id, h => h.RebootNotified = true);
                _hub.Raise(NotifyEvent.LinuxRestartNeeded, NotifySeverity.Warning, $"{ctx.Host.Name} needs a restart", "Updates were installed that need a restart to take effect.", ctx.Host.Name);
            }
            op.RestartNeeded = reboot;
            if (!r.Success) throw new LinuxTaskFailedException($"The update failed (exit code {r.ExitCode}): {Tail(r)}");
            var restart = await MaybeRestartAsync(ctx, ssh, reboot, pending.Count > 0, terminal, ct);
            op.Result = $"Installed {(pending.Count > 0 ? pending.Count.ToString() : "the available")} update(s)."
                        + (left > 0 ? $" {left} still waiting." : " Up to date.")
                        + (restart != null ? $" {restart}" : reboot ? " A restart is needed." : " No restart needed.");
        }, stopping);

    /// <summary>
    /// Installs packages now (from the computer's policy, or any other package). Policy packages would be installed at
    /// the next check anyway; installed packages are kept up to date by the policy's updates like everything else.
    /// </summary>
    public Task<bool> InstallNowAsync(string hostId, List<string> packages, string by, CancellationToken stopping) =>
        WithSessionAsync(hostId, $"Installing {string.Join(", ", packages)}", $"Installed by {by}", async (ctx, ssh, op, ct) =>
        {
            var names = packages.Where(LinuxOps.IsSafePackageName).Distinct().ToList();
            if (names.Count == 0) throw new LinuxTaskFailedException("No valid package names.");
            var os = ctx.Host.Os.Family != PackageFamily.Unknown ? ctx.Host.Os : LinuxOps.ParseProbe((await ssh.RunAsync(LinuxOps.ProbeCommand, TimeSpan.FromSeconds(30), ct)).Output);
            if (os.Family == PackageFamily.Apt)
            {
                op.Step("Refreshing package lists");
                await ssh.RunRootAsync("apt-get update -q", TimeSpan.FromMinutes(10), ct);
            }
            op.Step($"Installing {string.Join(", ", names)}");
            var r = await ssh.RunRootAsync(LinuxOps.InstallCommand(os.Family, names), TimeSpan.FromMinutes(60), ct);
            op.Line($"Exit code {r.ExitCode}.");
            var policyNames = PolicyTree.EffectiveItems(_store.PoliciesSnapshot(), ctx.Host.PolicyNodeId, linux: true)
                .Select(e => LinuxOps.NameFor(os.Family, e.Item.Id, e.Item.RpmName)).Distinct().ToList();
            var state = LinuxOps.ParseInstalled((await ssh.RunAsync(LinuxOps.InstalledCommand(os.Family, policyNames.Concat(names).Distinct()), TimeSpan.FromSeconds(60), ct)).Output);
            _store.UpdateLinuxHost(ctx.Host.Id, h =>
            {
                h.Packages = state.Where(x => policyNames.Contains(x.Name)).ToList();
                foreach (var n in names)
                {
                    var v = state.FirstOrDefault(x => x.Name == n)?.Version;
                    AddHistory(h, n, PackageAction.Install, r.Success && v != null, r.Success && v != null ? $"Installed {v} (by {by}{(policyNames.Contains(n) ? "; kept up to date by the policy" : "; kept up to date by the policy's updates")})." : Tail(r), $"Installed by {by}");
                }
            });
            AuditLog.Write(r.Success ? AuditLevel.Success : AuditLevel.Error, "Linux", $"{ctx.Host.Name}: {by} installed {string.Join(", ", names)} — {(r.Success ? "succeeded" : "failed: " + Tail(r))}");
            if (!r.Success)
            {
                _hub.Raise(NotifyEvent.UpdateFailed, NotifySeverity.Error, $"{ctx.Host.Name}: install failed", $"{string.Join(", ", names)}\n{Tail(r)}", ctx.Host.Name);
                throw new LinuxTaskFailedException($"Install failed (exit code {r.ExitCode}): {Tail(r)}");
            }
            op.Result = $"Installed {string.Join(", ", names.Select(n => $"{n} {state.FirstOrDefault(x => x.Name == n)?.Version}".Trim()))}.";
        }, stopping);

    /// <returns>What was scheduled, or null when the policy doesn't restart.</returns>
    async Task<string?> MaybeRestartAsync(Context ctx, SshSession ssh, bool rebootRequired, bool installedSomething, bool terminal, CancellationToken ct)
    {
        var sc = ctx.Policy?.Schedule ?? new UpdateSchedule();
        var needed = sc.Reboot == RebootBehaviour.Always ? installedSomething : sc.Reboot == RebootBehaviour.IfRequired && rebootRequired;
        if (!needed) return null;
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
        var r = await ssh.RunRootAsync(LinuxOps.RestartCommand(when, text), TimeSpan.FromSeconds(30), ct);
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
        WithSessionAsync(hostId, "Restarting", $"Requested by {by}", async (ctx, ssh, op, ct) =>
        {
            var text = $"This computer will restart in 1 minute (requested by {by} in Software Centre).";
            await ssh.RunAsync(LinuxOps.WallCommand(text), TimeSpan.FromSeconds(15), ct);
            var r = await ssh.RunRootAsync(LinuxOps.RestartCommand("+1", text), TimeSpan.FromSeconds(30), ct);
            _store.UpdateLinuxHost(ctx.Host.Id, h => AddHistory(h, "restart", PackageAction.Upgrade, r.Success, r.Success ? $"Restart requested by {by}." : Tail(r), "Admin"));
            AuditLog.Warn("Linux", $"{ctx.Host.Name}: restart requested by {by}.");
            if (!r.Success) throw new LinuxTaskFailedException($"Restart failed: {Tail(r)}");
            _store.UpdateLinuxHost(ctx.Host.Id, h => h.RestartScheduledFor = DateTimeOffset.Now.AddMinutes(1));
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
