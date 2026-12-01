using System.ServiceProcess;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Hosting;

public sealed class AgentWindowsService : ServiceBase
{
    CancellationTokenSource? _cts;
    Task? _run;

    public AgentWindowsService()
    {
        ServiceName = AppPaths.AgentServiceName;
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        _cts = new CancellationTokenSource();
        _run = Task.Run(() => new AgentService().RunAsync(_cts.Token));
    }

    protected override void OnStop()
    {
        _cts?.Cancel();
        try { _run?.Wait(TimeSpan.FromSeconds(20)); } catch { }
    }

    protected override void OnShutdown() => OnStop();
}

public sealed class ServerWindowsService : ServiceBase
{
    ServerHost? _host;

    public ServerWindowsService()
    {
        ServiceName = AppPaths.ServerServiceName;
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(60000);
        _host = new ServerHost();
        try
        {
            _host.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AuditLog.Error("Server", $"Server failed to start: {ex.Message}", ex.ToString());
            throw;
        }
    }

    protected override void OnStop()
    {
        try { _host?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(20)); } catch { }
    }

    protected override void OnShutdown() => OnStop();
}

/// <summary>Short-lived service created by remote deployment: installs the agent, then stops itself.</summary>
public sealed class SetupWindowsService : ServiceBase
{
    public SetupWindowsService()
    {
        ServiceName = AppPaths.SetupServiceName;
        CanStop = true;
    }

    protected override void OnStart(string[] args)
    {
        Task.Run(async () =>
        {
            try { await AgentInstaller.RunSetupBootstrapAsync(); }
            finally { Stop(); }
        });
    }
}
