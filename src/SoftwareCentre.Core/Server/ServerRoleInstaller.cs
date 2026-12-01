using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

/// <summary>Enables/disables the server role on this machine. Must run elevated.</summary>
public static class ServerRoleInstaller
{
    public const string FirewallRuleName = "Software Centre Server (TCP-In)";

    public static bool IsInstalled => ServiceControl.IsInstalled(AppPaths.ServerServiceName);

    public static async Task<bool> InstallAsync(int port)
    {
        AuditLog.Info("Server role", "Enabling the server role on this computer…");
        SelfDeploy.LockDownDirectory(AppPaths.ServerData);
        Json.WriteFile(ServerHost.ConfigPath, new ServerConfig { Port = port });

        await ServiceControl.StopAsync(AppPaths.ServerServiceName);
        var exe = SelfDeploy.EnsureInstalledCopy();
        AuditLog.Info("Server role", $"Server binary installed to {exe}.");

        var brand = Branding.Current;
        if (!await ServiceControl.InstallAsync(AppPaths.ServerServiceName, $"{brand.ProductName} Server",
                "Management server for Software Centre agents (software lists, approvals and deployments).",
                $"\"{exe}\" --server-service"))
            return false;

        Agent.AgentInstaller.EnsureTrayAtLogon(exe);
        await ServiceControl.RemoveFirewallRuleAsync(FirewallRuleName);
        await ServiceControl.AddFirewallRuleAsync(FirewallRuleName, port);
        AuditLog.Info("Server role", $"Firewall rule added for TCP {port} (domain/private profiles).");

        var ok = await ServiceControl.StartAsync(AppPaths.ServerServiceName);
        if (!ok)
        {
            AuditLog.Error("Server role", "The server service did not start. Check the server log in %ProgramData%\\SoftwareCentre\\Logs.");
            return false;
        }

        for (int i = 0; i < 30 && !File.Exists(ServerHost.AdminKeyPath); i++) await Task.Delay(500);
        AuditLog.Success("Server role", $"Server role enabled. Agents connect to https://{Environment.MachineName}:{port}");
        return true;
    }

    public static async Task UninstallAsync()
    {
        await ServiceControl.DeleteAsync(AppPaths.ServerServiceName);
        await ServiceControl.RemoveFirewallRuleAsync(FirewallRuleName);
        AuditLog.Warn("Server role", "Server role disabled. Server data was kept in %ProgramData%\\SoftwareCentre\\Server.");
    }
}
