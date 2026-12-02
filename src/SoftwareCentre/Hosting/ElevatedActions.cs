using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Hosting;

/// <summary>
/// Administrator operations. The UI runs them in-process when already elevated, otherwise it starts
/// "SoftwareCentre.exe --elevated-action NAME ... --log FILE" through UAC and tails the log into the live audit view.
/// </summary>
public static class ElevatedActions
{
    public static async Task<int> RunAsync(string action, Args a)
    {
        switch (action)
        {
            case "enable-server":
            {
                var port = int.TryParse(a.Value("--port"), out var p) ? p : AppPaths.DefaultServerPort;
                if (!await ServerRoleInstaller.InstallAsync(port)) return 1;
                if (!a.Has("--with-agent")) return 0;
                return await InstallLocalAgentAsync(port) ? 0 : 1;
            }

            case "install-local-agent":
                return await InstallLocalAgentAsync(ServerHost.LoadConfig().Port) ? 0 : 1;

            case "apply-update":
                return await Core.Updates.AppUpdater.ApplyAsync(a.Value("--target")) ? 0 : 1;

            case "disable-server":
                await ServerRoleInstaller.UninstallAsync();
                return 0;

            case "install-agent":
                var r = await AgentInstaller.InstallAsync(a.Value("--server")!, a.Value("--thumbprint")!, a.Value("--token"), a.Value("--replace"), a.Value("--joinkey"));
                return r.Success ? 0 : 1;

            case "uninstall-agent":
                await AgentInstaller.UninstallAsync();
                return 0;

            case "bootstrap":
                return await DependencyBootstrapper.RunElevatedBootstrapAsync(a.Has("--winget"), a.Has("--choco"), a.Value("--script"), null);

            case "schedule-machine-updates":
                return await AutoUpdater.SetMachineScheduleAsync(a.Value("--enabled") == "true") ? 0 : 1;

            case "save-branding":
            {
                // Only the logo and the app icon can be branded. "default" = built-in image; absent = unchanged.
                static string? Arg(string? v) => v == null ? null : v.Equals("default", StringComparison.OrdinalIgnoreCase) ? "" : v;
                var logo = Arg(a.Value("--logo"));
                var icon = Arg(a.Value("--icon"));
                Branding.SaveMachine(logo, icon);
                AuditLog.Success("Branding", $"Logo {(logo == null ? "unchanged" : logo.Length == 0 ? "reset to built-in" : "updated")}, icon {(icon == null ? "unchanged" : icon.Length == 0 ? "reset to built-in" : "updated")}.");
                if (ServerRoleInstaller.IsInstalled) { using var c = AdminClient.TryCreate(); if (c != null) try { await c.ReloadBrandingAsync(); } catch { } }
                return 0;
            }

            case "reset-branding":
                Branding.ResetMachine();
                AuditLog.Info("Branding", "Logo and icon reset to the built-in ones.");
                return 0;

            case "restart-agent":
                await ServiceControl.StopAsync(AppPaths.AgentServiceName);
                return await ServiceControl.StartAsync(AppPaths.AgentServiceName) ? 0 : 1;

            case "restart-server":
                await ServiceControl.StopAsync(AppPaths.ServerServiceName);
                return await ServiceControl.StartAsync(AppPaths.ServerServiceName) ? 0 : 1;
        }
        AuditLog.Error("Elevation", $"Unknown action '{action}'.");
        return 87;
    }

    /// <summary>Installs the agent on the server machine itself, pointing at the local server and auto-approved.</summary>
    static async Task<bool> InstallLocalAgentAsync(int port)
    {
        string thumb = "";
        for (int i = 0; i < 40 && thumb.Length == 0; i++)
        {
            try { thumb = File.ReadAllText(ServerCertificate.ThumbprintPath).Trim(); } catch { }
            if (thumb.Length == 0) await Task.Delay(500);
        }
        if (thumb.Length == 0) { AuditLog.Error("Agent setup", "The server certificate was not found; is the server service running?"); return false; }
        string? token = null;
        using (var admin = AdminClient.TryCreate())
        {
            for (int i = 0; admin != null && i < 10 && token == null; i++)
            {
                try { token = (await admin.CreateEnrolmentTokenAsync(new EnrolmentTokenRequest { AutoApprove = true, ValidHours = 1 }))?.Token; }
                catch { await Task.Delay(1000); }
            }
        }
        var r = await AgentInstaller.InstallAsync($"https://{Environment.MachineName}:{port}", thumb, token);
        return r.Success;
    }

    /// <summary>Runs an action with administrator rights from the UI. Returns true on success.</summary>
    public static Task<bool> InvokeAsync(string action, params string[] extra) => InvokeWithAsync(null, action, extra);

    /// <summary>Runs an action elevated using a specific exe (used to apply an update from the downloaded build).</summary>
    public static async Task<bool> InvokeWithAsync(string? exe, string action, params string[] extra)
    {
        var parts = new List<string> { "--elevated-action", action };
        parts.AddRange(extra);

        if (SystemInfo.IsElevated && exe == null)
            return await RunAsync(action, new Args(parts.ToArray())) == 0;

        var work = AppPaths.Ensure(Path.Combine(Path.GetTempPath(), "SoftwareCentre", Guid.NewGuid().ToString("N")));
        var log = Path.Combine(work, "log.jsonl");
        File.WriteAllText(log, "");
        var args = string.Join(" ", parts.Select(ProcessRunner.Quote)) + " --log " + ProcessRunner.Quote(log);

        AuditLog.Info("Elevation", "Requesting administrator approval…");
        var p = SystemInfo.StartElevated(args, exe: exe);
        if (p == null)
        {
            AuditLog.Warn("Elevation", "Administrator approval was declined.");
            return false;
        }

        long offset = 0;
        while (!p.HasExited)
        {
            offset = JobRunner.TailLog(log, offset);
            await Task.Delay(400);
        }
        JobRunner.TailLog(log, offset);
        try { Directory.Delete(work, true); } catch { }
        return p.ExitCode == 0;
    }
}
