using Microsoft.Win32;

namespace SoftwareCentre.Core.Util;

public enum ServiceState { NotInstalled, Stopped, StartPending, StopPending, Running, Unknown }

/// <summary>Thin wrapper over sc.exe / netsh so the Core library has no extra dependencies.</summary>
public static class ServiceControl
{
    public static ServiceState Query(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            if (key == null) return ServiceState.NotInstalled;
        }
        catch { }

        var r = ProcessRunner.RunAsync("sc.exe", $"query {name}", timeout: TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        var o = r.Output;
        if (o.Contains("1060")) return ServiceState.NotInstalled;
        if (o.Contains("RUNNING")) return ServiceState.Running;
        if (o.Contains("START_PENDING")) return ServiceState.StartPending;
        if (o.Contains("STOP_PENDING")) return ServiceState.StopPending;
        if (o.Contains("STOPPED")) return ServiceState.Stopped;
        return ServiceState.Unknown;
    }

    public static bool IsInstalled(string name) => Query(name) != ServiceState.NotInstalled;

    public static async Task<bool> InstallAsync(string name, string displayName, string description, string binPath)
    {
        await StopAsync(name);
        if (IsInstalled(name))
        {
            await ProcessRunner.RunAsync("sc.exe", $"config {name} binPath= {ProcessRunner.Quote(binPath)} start= auto DisplayName= {ProcessRunner.Quote(displayName)}");
        }
        else
        {
            var r = await ProcessRunner.RunAsync("sc.exe", $"create {name} binPath= {ProcessRunner.Quote(binPath)} start= auto DisplayName= {ProcessRunner.Quote(displayName)}");
            if (!r.Success)
            {
                AuditLog.Error("Service", $"Could not create service {name}.", r.Output + r.Error);
                return false;
            }
        }
        await ProcessRunner.RunAsync("sc.exe", $"description {name} {ProcessRunner.Quote(description)}");
        await ProcessRunner.RunAsync("sc.exe", $"failure {name} reset= 86400 actions= restart/30000/restart/60000/restart/120000");
        await ProcessRunner.RunAsync("sc.exe", $"config {name} start= delayed-auto");
        return true;
    }

    public static async Task<bool> StartAsync(string name)
    {
        await ProcessRunner.RunAsync("sc.exe", $"start {name}");
        for (int i = 0; i < 40; i++)
        {
            if (Query(name) == ServiceState.Running) return true;
            await Task.Delay(500);
        }
        return Query(name) == ServiceState.Running;
    }

    public static async Task StopAsync(string name)
    {
        if (Query(name) is ServiceState.NotInstalled or ServiceState.Stopped) return;
        await ProcessRunner.RunAsync("sc.exe", $"stop {name}");
        for (int i = 0; i < 60; i++)
        {
            if (Query(name) is ServiceState.Stopped or ServiceState.NotInstalled) return;
            await Task.Delay(500);
        }
    }

    public static async Task DeleteAsync(string name)
    {
        await StopAsync(name);
        await ProcessRunner.RunAsync("sc.exe", $"delete {name}");
    }

    /// <summary>Inbound TCP rule for one or more ports (e.g. "8531" or "8531,9443"), domain and private profiles.</summary>
    public static Task AddFirewallRuleAsync(string ruleName, string ports) =>
        ProcessRunner.RunAsync("netsh.exe", $"advfirewall firewall add rule name={ProcessRunner.Quote(ruleName)} dir=in action=allow protocol=TCP localport={ports} profile=domain,private");

    public static Task AddFirewallRuleAsync(string ruleName, int port) =>
        ProcessRunner.RunAsync("netsh.exe", $"advfirewall firewall add rule name={ProcessRunner.Quote(ruleName)} dir=in action=allow protocol=TCP localport={port} profile=domain,private");

    public static Task RemoveFirewallRuleAsync(string ruleName) =>
        ProcessRunner.RunAsync("netsh.exe", $"advfirewall firewall delete rule name={ProcessRunner.Quote(ruleName)}");
}
