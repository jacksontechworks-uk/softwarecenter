using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

/// <summary>
/// Keeps software that Software Centre installed up to date. Runs from a scheduled task
/// ("--update-managed" for the user store, "--update-managed --machine" as SYSTEM for the machine store)
/// and from the agent service on managed clients.
/// </summary>
public static class AutoUpdater
{
    public const string UserTaskName = @"SoftwareCentre\Update user apps";
    public const string MachineTaskName = @"SoftwareCentre\Update machine apps";

    public static async Task<List<JobResult>> UpdateManagedAsync(bool machine, string origin = "Auto-update", ISet<string>? skip = null, CancellationToken ct = default,
        Func<PackageInfo, bool>? skipIf = null, Func<PackageJob, Task<bool>>? beforeEach = null)
    {
        var store = machine ? ManagedPackageStore.Machine : ManagedPackageStore.User;
        var managed = store.Load();
        var results = new List<JobResult>();
        if (managed.Count == 0)
        {
            AuditLog.Info("Auto-update", $"No {(machine ? "machine" : "user")} packages are managed by Software Centre.");
            return results;
        }

        AuditLog.Info("Auto-update", $"Checking {managed.Count} managed {(machine ? "machine" : "user")} package(s) for updates…");
        var upgrades = await PackageManager.ListUpgradesAsync(ct);
        var keys = managed.ToDictionary(m => m.Key, m => m);
        var due = upgrades.Where(u => keys.ContainsKey(u.Key) && (skip == null || !skip.Contains(u.Key)) && (skipIf == null || !skipIf(u))).ToList();
        if (due.Count == 0)
        {
            AuditLog.Success("Auto-update", "All managed packages are up to date.");
            return results;
        }

        foreach (var u in due)
        {
            ct.ThrowIfCancellationRequested();
            var m = keys[u.Key];
            var job = new PackageJob
            {
                Action = PackageAction.Upgrade,
                Source = u.Source,
                Id = u.Id,
                Name = m.Name,
                Scope = m.Scope,
                Origin = origin,
            };
            // e.g. the app is open and the user postponed closing it: try again later.
            if (beforeEach != null && !await beforeEach(job)) continue;
            results.Add(await JobRunner.RunOneAsync(job, ct));
        }
        AuditLog.Info("Auto-update", $"Auto-update finished: {results.Count(r => r.Success)} updated, {results.Count(r => !r.Success)} failed.");
        return results;
    }

    /// <summary>Copies the exe to a stable per-user location so the scheduled task survives the download being moved.</summary>
    static string StableUserExe()
    {
        if (AppPaths.IsRunningFromInstallDirectory) return AppPaths.ExePath;
        var dest = Path.Combine(AppPaths.Ensure(AppPaths.UserInstallDirectory), AppPaths.ExeName);
        SelfDeploy.CopySelfTo(dest);
        return dest;
    }

    public static async Task<bool> SetUserScheduleAsync(bool enabled)
    {
        if (!enabled)
        {
            await ProcessRunner.RunAsync("schtasks.exe", $"/Delete /TN \"{UserTaskName}\" /F");
            AuditLog.Info("Auto-update", "Daily auto-update of user apps disabled.");
            return true;
        }
        var exe = StableUserExe();
        var r = await ProcessRunner.RunAsync("schtasks.exe",
            $"/Create /TN \"{UserTaskName}\" /TR \"\\\"{exe}\\\" --update-managed\" /SC DAILY /ST 12:30 /RL LIMITED /F");
        if (r.Success) AuditLog.Success("Auto-update", "Daily auto-update of user apps scheduled (12:30).");
        else AuditLog.Error("Auto-update", "Could not create the user auto-update task.", r.Output + r.Error);
        return r.Success;
    }

    /// <summary>Requires elevation. Runs as SYSTEM daily.</summary>
    public static async Task<bool> SetMachineScheduleAsync(bool enabled)
    {
        if (!enabled)
        {
            await ProcessRunner.RunAsync("schtasks.exe", $"/Delete /TN \"{MachineTaskName}\" /F");
            AuditLog.Info("Auto-update", "Daily auto-update of machine apps disabled.");
            return true;
        }
        SelfDeploy.EnsureInstalledCopy();
        var r = await ProcessRunner.RunAsync("schtasks.exe",
            $"/Create /TN \"{MachineTaskName}\" /TR \"\\\"{AppPaths.InstalledExe}\\\" --update-managed --machine\" /SC DAILY /ST 03:15 /RU SYSTEM /RL HIGHEST /F");
        if (r.Success) AuditLog.Success("Auto-update", "Daily auto-update of machine apps scheduled (03:15, SYSTEM).");
        else AuditLog.Error("Auto-update", "Could not create the machine auto-update task.", r.Output + r.Error);
        return r.Success;
    }

    public static async Task<bool> IsScheduledAsync(bool machine)
    {
        var r = await ProcessRunner.RunAsync("schtasks.exe", $"/Query /TN \"{(machine ? MachineTaskName : UserTaskName)}\"", timeout: TimeSpan.FromSeconds(20));
        return r.Success;
    }
}
