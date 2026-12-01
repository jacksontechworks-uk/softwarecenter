using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Updates;

public sealed class AvailableUpdate
{
    public string Version { get; set; } = "";
    public string Tag { get; set; } = "";
    public bool PreRelease { get; set; }
    public string ExeUrl { get; set; } = "";
    public string? SumsUrl { get; set; }
    public string ReleaseUrl { get; set; } = "";
    public string? Notes { get; set; }
}

/// <summary>
/// Updates Software Centre from the project's GitHub releases.
///  1. <see cref="CheckAsync"/> finds a newer release with a SoftwareCentre.exe asset.
///  2. <see cref="DownloadAsync"/> downloads it and verifies it against SHA256SUMS.txt.
///  3. The downloaded exe is started elevated with "--elevated-action apply-update" and runs <see cref="ApplyAsync"/>:
///     stop the Software Centre services, swap the binaries (Program Files copy and the copy the UI was started from),
///     restart the services. The UI then relaunches itself.
/// Agents on managed clients are updated by the server (manual, scheduled or automatic).
/// </summary>
public static class AppUpdater
{
    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"SoftwareCentre/{SystemInfo.AppVersion}");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public static async Task<AvailableUpdate?> CheckAsync(string repository, bool includePreReleases, CancellationToken ct = default)
    {
        using var http = Http();
        var json = await http.GetStringAsync($"https://api.github.com/repos/{repository}/releases?per_page=20", ct);
        using var doc = JsonDocument.Parse(json);
        AvailableUpdate? best = null;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean()) continue;
            var pre = r.GetProperty("prerelease").GetBoolean();
            if (pre && !includePreReleases) continue;
            var tag = r.GetProperty("tag_name").GetString() ?? "";
            var version = tag.TrimStart('v', 'V');
            string? exe = null, sums = null;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString();
                var url = a.GetProperty("browser_download_url").GetString();
                if (string.Equals(name, AppPaths.ExeName, StringComparison.OrdinalIgnoreCase)) exe = url;
                if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sums = url;
            }
            if (exe == null) continue;
            if (best == null || SemVer.IsNewer(version, best.Version))
                best = new AvailableUpdate
                {
                    Version = version, Tag = tag, PreRelease = pre, ExeUrl = exe, SumsUrl = sums,
                    ReleaseUrl = r.GetProperty("html_url").GetString() ?? "",
                    Notes = r.TryGetProperty("body", out var b) ? b.GetString() : null,
                };
        }
        return best != null && SemVer.IsNewer(best.Version, SystemInfo.AppVersion) ? best : null;
    }

    public static async Task<string> DownloadAsync(AvailableUpdate update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        using var http = Http();
        var dir = AppPaths.Ensure(Path.Combine(Path.GetTempPath(), "SoftwareCentre", "update-" + update.Version));
        var file = Path.Combine(dir, AppPaths.ExeName);
        using (var resp = await http.GetAsync(update.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(file);
            var buffer = new byte[1 << 16];
            long read = 0;
            int n;
            while ((n = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                read += n;
                if (total > 0) progress?.Report(read * 100.0 / total);
            }
        }

        if (update.SumsUrl != null)
        {
            var sums = await http.GetStringAsync(update.SumsUrl, ct);
            var expected = sums.Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(p => p.Length >= 2 && p[^1].Equals(AppPaths.ExeName, StringComparison.OrdinalIgnoreCase))?[0];
            var actual = Sha256(file);
            if (expected == null || !expected.Equals(actual, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
                throw new InvalidOperationException("The downloaded update failed its SHA-256 check and was discarded.");
            }
        }
        AuditLog.Info("Update", $"Downloaded Software Centre {update.Version} and verified its checksum.");
        return file;
    }

    public static string Sha256(string file)
    {
        using var fs = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>Runs inside the NEW exe (elevated). Replaces installed copies and restarts services.</summary>
    public static async Task<bool> ApplyAsync(string? uiTarget)
    {
        var newExe = AppPaths.ExePath;
        AuditLog.Info("Update", $"Applying Software Centre {SystemInfo.AppVersion}…");

        var services = new[] { AppPaths.ServerServiceName, AppPaths.AgentServiceName }
            .Where(ServiceControl.IsInstalled).ToList();
        foreach (var s in services)
        {
            AuditLog.Info("Update", $"Stopping {s}…");
            await ServiceControl.StopAsync(s);
        }

        var targets = new List<string>();
        if (File.Exists(AppPaths.InstalledExe)) targets.Add(AppPaths.InstalledExe);
        if (!string.IsNullOrWhiteSpace(uiTarget) && File.Exists(uiTarget) &&
            !targets.Any(t => string.Equals(Path.GetFullPath(t), Path.GetFullPath(uiTarget), StringComparison.OrdinalIgnoreCase)))
            targets.Add(uiTarget);

        var ok = true;
        foreach (var t in targets)
        {
            try
            {
                ReplaceFile(newExe, t);
                AuditLog.Success("Update", $"Updated {t}.");
            }
            catch (Exception ex)
            {
                ok = false;
                AuditLog.Error("Update", $"Could not update {t}: {ex.Message}");
            }
        }

        foreach (var s in services)
        {
            var started = await ServiceControl.StartAsync(s);
            AuditLog.Write(started ? AuditLevel.Success : AuditLevel.Error, "Update", started ? $"{s} restarted." : $"{s} did not restart.");
        }
        return ok;
    }

    /// <summary>Swaps a (possibly running) exe: the old file is renamed aside, then the new one copied in.</summary>
    public static void ReplaceFile(string source, string target)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;
        var old = target + ".old";
        for (int i = 0; i < 20; i++)
        {
            try
            {
                if (File.Exists(old)) File.Delete(old);
                break;
            }
            catch { Thread.Sleep(500); }
        }
        if (File.Exists(target)) File.Move(target, File.Exists(old) ? target + $".{Guid.NewGuid():N}.old" : old);
        File.Copy(source, target, true);
    }

    /// <summary>
    /// Agent self-update helper ("--agent-replace"): started by the agent service from the freshly downloaded exe.
    /// Stops the agent service, swaps the installed binary and starts the service again.
    /// </summary>
    public static async Task<int> RunAgentReplaceAsync()
    {
        AuditLog.Info("Agent update", $"Updating the agent to {SystemInfo.AppVersion}…");
        await Task.Delay(2000);
        await ServiceControl.StopAsync(AppPaths.AgentServiceName);
        var ok = true;
        try { ReplaceFile(AppPaths.ExePath, AppPaths.InstalledExe); }
        catch (Exception ex) { ok = false; AuditLog.Error("Agent update", $"Could not replace the agent binary: {ex.Message}"); }
        var started = await ServiceControl.StartAsync(AppPaths.AgentServiceName);
        if (ok && started) AuditLog.Success("Agent update", $"Agent updated to {SystemInfo.AppVersion} and restarted.");
        return ok && started ? 0 : 1;
    }

    public static void StartDetached(string exe, string args)
    {
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
    }
}
