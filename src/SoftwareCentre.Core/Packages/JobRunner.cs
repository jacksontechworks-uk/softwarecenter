using System.Diagnostics;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

/// <summary>
/// Executes package jobs. Jobs that need administrative rights (machine scope, Chocolatey) are batched into a
/// single elevated helper process (one UAC prompt). The helper writes its audit entries to a shared file that
/// this process tails, so the live audit log shows everything as it happens.
/// </summary>
public static class JobRunner
{
    static readonly SemaphoreSlim Lock = new(1, 1);

    public static bool IsBusy => Lock.CurrentCount == 0;
    public static event Action<bool>? BusyChanged;

    public static async Task<List<JobResult>> RunAsync(IReadOnlyList<PackageJob> jobs, CancellationToken ct = default)
    {
        await Lock.WaitAsync(ct);
        BusyChanged?.Invoke(true);
        try
        {
            var results = new List<JobResult>();
            var elevated = jobs.Where(j => PackageManager.Get(j.Source).RequiresElevation(j)).ToList();
            var local = jobs.Except(elevated).ToList();

            foreach (var job in local)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await RunOneAsync(job, ct));
            }

            if (elevated.Count > 0)
                results.AddRange(await RunElevatedAsync(elevated, ct));

            return results;
        }
        finally
        {
            Lock.Release();
            BusyChanged?.Invoke(false);
        }
    }

    /// <summary>Runs one job in this process and records it in the managed store.</summary>
    /// <param name="inUserSession">Run winget in the signed-in user's session (agent User session / Hybrid run modes).</param>
    public static async Task<JobResult> RunOneAsync(PackageJob job, CancellationToken ct = default, bool inUserSession = false)
    {
        var provider = PackageManager.Get(job.Source);
        var label = string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;
        var category = job.Action.ToString();
        AuditLog.Info(category, $"Starting: {job.Describe()}");

        OperationResult r;
        try
        {
            if (inUserSession && provider is WingetProvider winget)
                r = await winget.ExecuteInUserSessionAsync(job, line => AuditLog.Debug(category, $"[{label}] {line}"), ct)
                    ?? new OperationResult(false, -1, "This computer is in User session mode and nobody is signed in, so it couldn't run. It will try again.");
            else
                r = await provider.ExecuteAsync(job, line => AuditLog.Debug(category, $"[{label}] {line}"), ct);
        }
        catch (Exception ex)
        {
            r = new OperationResult(false, -1, ex.Message);
        }

        if (r.Success)
        {
            var store = ManagedPackageStore.For(job.Source == PackageSource.Chocolatey ? InstallScope.Machine : job.Scope);
            try
            {
                if (job.Action == PackageAction.Uninstall)
                {
                    ManagedPackageStore.User.Remove(job.Source, job.Id);
                    if (SystemInfo.IsElevated) ManagedPackageStore.Machine.Remove(job.Source, job.Id);
                }
                else
                {
                    store.Upsert(new ManagedPackage
                    {
                        Source = job.Source,
                        Id = job.Id,
                        Name = label,
                        Scope = job.Source == PackageSource.Chocolatey ? InstallScope.Machine : job.Scope,
                        Version = job.Version,
                        InstalledBy = SystemInfo.CurrentUser,
                        Origin = job.Origin,
                    });
                }
            }
            catch (Exception ex)
            {
                AuditLog.Warn(category, $"Could not update managed package list: {ex.Message}");
            }

            AuditLog.Success(category, $"{job.Action} succeeded: {label}. {r.Message}");
            if (r.RebootRequired) AuditLog.Warn(category, $"{label} requires a restart to complete.");
        }
        else
        {
            AuditLog.Error(category, $"{job.Action} failed: {label}. {r.Message}");
        }

        return new JobResult { Job = job, Success = r.Success, ExitCode = r.ExitCode, Message = r.Message, RebootRequired = r.RebootRequired };
    }

    static async Task<List<JobResult>> RunElevatedAsync(List<PackageJob> jobs, CancellationToken ct)
    {
        var work = AppPaths.Ensure(Path.Combine(Path.GetTempPath(), "SoftwareCentre", Guid.NewGuid().ToString("N")));
        var jobsFile = Path.Combine(work, "jobs.json");
        var logFile = Path.Combine(work, "log.jsonl");
        var resultFile = Path.Combine(work, "results.json");
        Json.WriteFile(jobsFile, jobs);
        File.WriteAllText(logFile, "");

        AuditLog.Info("Elevation", $"Requesting administrator approval for {jobs.Count} job(s)…");
        var p = SystemInfo.StartElevated($"--elevated-job {ProcessRunner.Quote(jobsFile)} --log {ProcessRunner.Quote(logFile)} --result {ProcessRunner.Quote(resultFile)}");
        if (p == null)
        {
            AuditLog.Warn("Elevation", "Administrator approval was declined. Machine-wide jobs were not run.");
            return jobs.Select(j => new JobResult { Job = j, Success = false, ExitCode = 1223, Message = "Administrator approval declined." }).ToList();
        }

        long offset = 0;
        while (true)
        {
            offset = TailLog(logFile, offset);
            if (p.HasExited) break;
            try { await Task.Delay(400, ct); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        }
        TailLog(logFile, offset);

        var results = Json.ReadFile<List<JobResult>>(resultFile)
                      ?? jobs.Select(j => new JobResult { Job = j, Success = false, ExitCode = p.ExitCode, Message = "Elevated helper did not report results." }).ToList();
        try { Directory.Delete(work, true); } catch { }
        return results;
    }

    public static long TailLog(string path, long offset)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= offset) return offset;
            fs.Seek(offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            var lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0) return offset;
            foreach (var line in text[..lastNewline].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var e = Json.Deserialize<AuditEntry>(line.Trim());
                if (e != null) AuditLog.Import(e, persist: true);
            }
            return offset + System.Text.Encoding.UTF8.GetByteCount(text[..(lastNewline + 1)]);
        }
        catch { return offset; }
    }

    /// <summary>Entry point for "--elevated-job". Runs in the elevated helper process.</summary>
    public static async Task<int> RunElevatedHelperAsync(string jobsFile, string logFile, string resultFile)
    {
        AuditLog.AddFileSink(logFile);
        var jobs = Json.ReadFile<List<PackageJob>>(jobsFile) ?? new List<PackageJob>();
        var results = new List<JobResult>();
        foreach (var job in jobs) results.Add(await RunOneAsync(job));
        Json.WriteFile(resultFile, results);
        return results.All(r => r.Success) ? 0 : 1;
    }
}
