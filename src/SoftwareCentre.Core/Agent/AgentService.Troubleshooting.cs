using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Agent;

/// <summary>
/// Agent troubleshooting (1.0.9.1): works out why a job failed, applies safe fixes by itself (Visual C++ runtime,
/// winget repair, source reset) and retries once; in Hybrid run mode retries in the signed-in user's session. Also a
/// periodic health check that winget can run as SYSTEM, reported to the server.
/// </summary>
public sealed partial class AgentService
{
    bool _recheck;
    DateTimeOffset _lastHealthCheck = DateTimeOffset.MinValue;
    readonly Dictionary<ProblemCode, AgentProblem> _health = new();
    /// <summary>When each automatic fix was last tried (each is tried at most every 6 hours, so a failing fix can't loop).</summary>
    readonly Dictionary<FixAction, DateTimeOffset> _fixAttempts = new();

    List<AgentProblem> HealthList()
    {
        lock (_health) return _health.Values.OrderByDescending(p => p.At).Select(p => new AgentProblem { Code = p.Code, Title = p.Title, Detail = p.Detail, At = p.At, Fixed = p.Fixed, Remediation = p.Remediation }).ToList();
    }

    void SetProblem(Diagnosis d, string? detail, bool fixedNow = false, string? remediation = null)
    {
        lock (_health)
            _health[d.Code] = new AgentProblem { Code = d.Code.ToString(), Title = d.Title, Detail = detail ?? d.Why, At = DateTimeOffset.Now, Fixed = fixedNow, Remediation = remediation };
    }

    void ClearProblem(ProblemCode code)
    {
        lock (_health) _health.Remove(code);
    }

    void ApplyServerRunMode(CheckInResponse ci)
    {
        var changed = ci.RunMode != _cfg.ServerRunMode || ci.RunModeSetAt != _cfg.ServerRunModeAt || ci.RunModeLocked != _cfg.RunModeLocked;
        if (!changed) return;
        var before = _cfg.EffectiveRunMode();
        _cfg.ServerRunMode = ci.RunMode;
        _cfg.ServerRunModeAt = ci.RunModeSetAt;
        _cfg.RunModeLocked = ci.RunModeLocked;
        _cfg.Save();
        var after = _cfg.EffectiveRunMode();
        if (after != before)
        {
            AuditLog.Info("Agent", $"Run mode is now {after.Mode} (set on the {(after.Source == "workstation" ? "workstation" : "server")}{(_cfg.RunModeLocked ? ", locked" : "")}).");
            _failures.Clear();
        }
    }

    /// <summary>
    /// Checks (at most hourly, or after a Recheck) that winget runs as SYSTEM. A broken winget fails every job, so it's
    /// worth finding before trying any: e.g. 0xC0000135 when the Visual C++ runtime is missing.
    /// </summary>
    async Task CheckHealthAsync(CancellationToken ct)
    {
        if (DateTimeOffset.Now - _lastHealthCheck < TimeSpan.FromHours(1)) return;
        _lastHealthCheck = DateTimeOffset.Now;
        if (!SystemInfo.IsSystemAccount || !PackageManager.Winget.IsAvailable) return;
        var mode = _cfg.EffectiveRunMode().Mode;
        var test = await PackageManager.Winget.SelfTestAsync(ct);
        if (test == null) return;
        if (test.Success)
        {
            foreach (var c in new[] { ProblemCode.VcRuntimeMissing, ProblemCode.WingetBroken, ProblemCode.DllInitFailed }) ClearProblem(c);
            return;
        }
        var d = Troubleshooter.Diagnose(PackageSource.Winget, test.ExitCode, $"winget exited with 0x{test.ExitCode:X8}. {test.Error}");
        if (d.Code == ProblemCode.Unknown) d = Troubleshooter.Describe(ProblemCode.WingetBroken);
        AuditLog.Warn("Agent", $"Health check: winget can't run as SYSTEM (0x{test.ExitCode:X8}) — {d.Title}.");
        if (d.AutoFix && await TryAutoFixAsync(d, ct) is { } fixMessage)
        {
            var again = await PackageManager.Winget.SelfTestAsync(ct);
            if (again?.Success == true)
            {
                SetProblem(d, null, fixedNow: true, remediation: fixMessage);
                AuditLog.Success("Agent", $"Health check: fixed ({fixMessage}). winget runs as SYSTEM again.");
                return;
            }
            SetProblem(d, $"{d.Why} Tried: {fixMessage}, but winget still fails (0x{again?.ExitCode:X8}).", remediation: fixMessage);
            return;
        }
        SetProblem(d, mode == AgentRunMode.System
            ? d.Why + " Hybrid or User session run mode avoids this while someone is signed in."
            : d.Why + $" The computer is in {mode} mode, so jobs run in the signed-in user's session when they can.");
    }

    /// <summary>A failed job: explain it, fix what's safe (once), retry; in Hybrid mode retry in the user's session.</summary>
    async Task<JobResult> TroubleshootAsync(PackageJob job, JobResult failed, CancellationToken ct)
    {
        var d = Troubleshooter.Diagnose(job.Source, failed.ExitCode, failed.Message);
        failed.Cause = d.Code.ToString();
        if (job.Source != PackageSource.Winget) return failed;
        var mode = _cfg.EffectiveRunMode().Mode;
        var ranInUserSession = failed.RanAs == "UserSession";

        // 1. Fix the computer (e.g. install the Visual C++ runtime), then retry once.
        if (d.AutoFix && !ranInUserSession && await TryAutoFixAsync(d, ct) is { } fixMessage)
        {
            AuditLog.Info("Agent", $"{job.Describe()} failed ({d.Title}). {fixMessage}; retrying.");
            var again = await RunJobOnceAsync(job, ct);
            again.Remediation = $"{fixMessage}, then retried";
            if (!again.Success) again.Cause = Troubleshooter.Diagnose(job.Source, again.ExitCode, again.Message).Code.ToString();
            if (again.Success) ClearProblem(d.Code);
            return again;
        }

        // 2. Hybrid: the same job in the signed-in user's session (where winget has App Installer's own runtime).
        if (mode == AgentRunMode.Hybrid && !ranInUserSession && d.Code is not (ProblemCode.NetworkUnavailable or ProblemCode.DiskFull or ProblemCode.PackageNotFound or ProblemCode.HashMismatch or ProblemCode.InstallInProgress or ProblemCode.BlockedByPolicy))
        {
            var user = UserSession.Current();
            if (user == null)
            {
                failed.Remediation = "Hybrid mode: nobody is signed in, so it couldn't be retried in a user's session yet (it retries later)";
                return failed;
            }
            AuditLog.Info("Agent", $"{job.Describe()} failed as SYSTEM ({d.Title}); retrying in {user.Name}'s session (Hybrid mode).");
            var again = await RunJobOnceAsync(job, ct, userSession: true);
            again.Remediation = $"Failed as SYSTEM ({d.Title}); retried in {user.Name}'s session";
            if (!again.Success) again.Cause = Troubleshooter.Diagnose(job.Source, again.ExitCode, again.Message).Code.ToString();
            return again;
        }
        return failed;
    }

    /// <summary>Runs an automatic fix for a problem, at most once every 6 hours per fix. Returns what was done, or null.</summary>
    async Task<string?> TryAutoFixAsync(Diagnosis d, CancellationToken ct)
    {
        if (!SystemInfo.IsSystemAccount && !SystemInfo.IsElevated) return null;
        lock (_fixAttempts)
        {
            if (_fixAttempts.TryGetValue(d.Fix, out var last) && DateTimeOffset.Now - last < TimeSpan.FromHours(6)) return null;
            _fixAttempts[d.Fix] = DateTimeOffset.Now;
        }
        var (ok, message) = await RunFixAsync(d.Fix, ct);
        SetProblem(d, ok ? null : $"{d.Why} The automatic fix didn't work: {message}", fixedNow: ok, remediation: message);
        return ok ? message.TrimEnd('.') : null;
    }

    async Task<(bool Ok, string Message)> RunFixAsync(FixAction fix, CancellationToken ct)
    {
        try
        {
            _status.CurrentActivity = Troubleshooter.FixText(fix);
            switch (fix)
            {
                case FixAction.InstallVcRuntime:
                    return await DependencyBootstrapper.InstallVcRuntimeAsync(ct);
                case FixAction.RepairWinget:
                {
                    // The runtime is the usual reason a present winget won't start as SYSTEM: install it first.
                    var vc = await DependencyBootstrapper.InstallVcRuntimeAsync(ct);
                    var test = await PackageManager.Winget.SelfTestAsync(ct);
                    if (test?.Success == true) return (true, vc.Message + " winget works again.");
                    var (ok, log) = await DependencyBootstrapper.RepairWingetAsync(ct);
                    test = await PackageManager.Winget.SelfTestAsync(ct);
                    return test?.Success == true ? (true, "Re-installed App Installer (winget); it works again.") : (false, $"winget still doesn't start. {log}".Trim());
                }
                case FixAction.ResetWingetSource:
                    var result = await PackageManager.Winget.RepairAsync(ct);
                    return (result.StartsWith("winget is working", StringComparison.Ordinal), "Reset the winget source: " + result);
                default:
                    return (false, $"{fix} can't be done automatically.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>A fix requested from the console ("Fix it"): run it, report the outcome, then re-apply the policy.</summary>
    async Task RemediateAsync(AgentAction action, CancellationToken ct)
    {
        if (!Enum.TryParse<FixAction>(action.Fix, out var fix)) return;
        AuditLog.Info("Agent", $"Fix requested ({action.Trigger}): {Troubleshooter.FixText(fix)}.");
        string message;
        bool ok;
        switch (fix)
        {
            case FixAction.UseHybridMode:
            case FixAction.UseUserSessionMode:
                // Normally changed through the server's run mode setting; accepted here too.
                _cfg.ServerRunMode = fix == FixAction.UseHybridMode ? AgentRunMode.Hybrid : AgentRunMode.UserSession;
                _cfg.ServerRunModeAt = DateTimeOffset.Now;
                _cfg.Save();
                (ok, message) = (true, $"Run mode set to {_cfg.ServerRunMode}.");
                break;
            case FixAction.Retry:
                (ok, message) = (true, "Retrying failed installs.");
                break;
            default:
                lock (_fixAttempts) _fixAttempts.Remove(fix);   // asked for explicitly: don't wait for the 6-hour limit
                (ok, message) = await RunFixAsync(fix, ct);
                break;
        }
        var job = new PackageJob { Action = PackageAction.Install, Source = PackageSource.Winget, Id = "SoftwareCentre.Fix", Name = $"Fix: {Troubleshooter.FixText(fix)}" };
        Record(job, new JobResult { Job = job, Success = ok, ExitCode = ok ? 0 : -1, Message = message, Remediation = message, Cause = ok ? null : "Unknown" }, action.Trigger, action.Id);
        if (ok)
        {
            lock (_health) foreach (var p in _health.Values) { p.Fixed = true; p.Remediation ??= message; }
            _failures.Clear();
            _recheck = true;
            _lastHealthCheck = DateTimeOffset.MinValue;
        }
    }
}
