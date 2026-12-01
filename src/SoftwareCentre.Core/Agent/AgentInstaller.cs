using Microsoft.Win32;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Agent;

public sealed class SetupBootstrap
{
    public string ServerUrl { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public string? EnrolmentToken { get; set; }
    public string? ReplaceCode { get; set; }
    public string? JoinKey { get; set; }
}

public sealed class SetupResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string? Hostname { get; set; }
}

/// <summary>Installs the agent on this machine (self-copy to Program Files + Windows service + tray). Requires elevation.</summary>
public static class AgentInstaller
{
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsInstalled => ServiceControl.IsInstalled(AppPaths.AgentServiceName);

    public static async Task<SetupResult> InstallAsync(string serverUrl, string thumbprint, string? enrolmentToken, string? replaceCode = null, string? joinKey = null)
    {
        try
        {
            AuditLog.Info("Agent setup", $"Installing the agent and connecting it to {serverUrl}…");
            AgentConfig.WriteRegistry(serverUrl, thumbprint, enrolmentToken, replaceCode, joinKey);

            await ServiceControl.StopAsync(AppPaths.AgentServiceName);
            var exe = SelfDeploy.EnsureInstalledCopy();

            var brand = Branding.Current;
            if (!await ServiceControl.InstallAsync(AppPaths.AgentServiceName, $"{brand.ProductName} Agent",
                    "Receives software assignments from the Software Centre server, installs and updates software, and reports status.",
                    $"\"{exe}\" --agent-service"))
                return new SetupResult { Success = false, Message = "The agent service could not be created.", Hostname = Environment.MachineName };

            EnsureTrayAtLogon(exe);

            if (!await ServiceControl.StartAsync(AppPaths.AgentServiceName))
                return new SetupResult { Success = false, Message = "The agent service was installed but did not start.", Hostname = Environment.MachineName };

            AuditLog.Success("Agent setup", "Agent installed and running. It will appear on the server for approval.");
            return new SetupResult { Success = true, Message = "Agent installed and running.", Hostname = Environment.MachineName };
        }
        catch (Exception ex)
        {
            AuditLog.Error("Agent setup", $"Agent installation failed: {ex.Message}");
            return new SetupResult { Success = false, Message = ex.Message, Hostname = Environment.MachineName };
        }
    }

    /// <summary>Starts the tray icon (by the clock) for every user at sign-in.</summary>
    public static void EnsureTrayAtLogon(string exe)
    {
        using var run = Registry.LocalMachine.CreateSubKey(RunKey);
        run.SetValue(AppPaths.TrayRunValueName, $"\"{exe}\" --tray");
    }

    public static async Task UninstallAsync()
    {
        await ServiceControl.DeleteAsync(AppPaths.AgentServiceName);
        try
        {
            if (!ServiceControl.IsInstalled(AppPaths.ServerServiceName))
            {
                using var run = Registry.LocalMachine.OpenSubKey(RunKey, true);
                run?.DeleteValue(AppPaths.TrayRunValueName, false);
            }
            Registry.LocalMachine.DeleteSubKeyTree(AppPaths.AgentRegistryKey, false);
        }
        catch { }
        try { File.Delete(Path.Combine(AppPaths.AgentData, "agent.json")); } catch { }
        AuditLog.Warn("Agent setup", "Agent removed from this computer.");
    }

    /// <summary>Entry point for "--setup-service": the temporary service created by remote deployment.</summary>
    public static async Task RunSetupBootstrapAsync()
    {
        var dir = AppPaths.ExeDirectory;
        var resultPath = Path.Combine(dir, "result.json");
        SetupResult result;
        try
        {
            var b = Json.ReadFile<SetupBootstrap>(Path.Combine(dir, "bootstrap.json"))
                    ?? throw new InvalidOperationException("bootstrap.json is missing.");
            result = await InstallAsync(b.ServerUrl, b.Thumbprint, b.EnrolmentToken, b.ReplaceCode);
        }
        catch (Exception ex)
        {
            result = new SetupResult { Success = false, Message = ex.Message, Hostname = Environment.MachineName };
        }
        Json.WriteFile(resultPath, result);
    }
}
