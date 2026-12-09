using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Windows;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Hosting;

namespace SoftwareCentre;

/// <summary>
/// One executable, several roles:
///   (no args)                 Software Centre UI (standalone, server console, or managed client — detected)
///   --client                  UI in managed-client mode (launched from the tray icon)
///   --tray                    Agent tray icon (per user session, started via HKLM Run)
///   --agent-service           Agent Windows service (LocalSystem)
///   --server-service          Management server Windows service (LocalSystem)
///   --setup-service           Temporary service used by remote agent deployment
///   --install-agent --server URL --thumbprint HEX --joinkey 12345678 [--replace SC-XXXX-XXXX]   Scripted agent install (elevated)
///   --managed                 Agent-mode window ("This workstation is managed by …"); what the tray opens on clients
///   --request                 Full self-service window on a managed client
///   --agent-replace           Internal: agent self-update (started by the agent service)
///   --uninstall-agent         Remove the agent (elevated)
///   --update-managed [--machine]   Update software installed by Software Centre (scheduled task)
///   --elevated-job / --elevated-action   Internal: elevated helper processes
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var a = new Args(args);
        AppSettings.Current.Apply();

        try
        {
            if (a.Has("--agent-service")) return RunService(new AgentWindowsService(), "agent");
            if (a.Has("--server-service")) return RunService(new ServerWindowsService(), "server");
            if (a.Has("--setup-service")) return RunService(new SetupWindowsService(), "setup");

            if (a.Has("--agent-console"))
            {
                AttachConsole(-1);
                AuditLog.Initialise(AppPaths.MachineLogs, "agent");
                AuditLog.EntryAdded += e => Console.WriteLine($"{e.Timestamp:HH:mm:ss} {e.Level,-7} {e.Category}: {e.Message}");
                using var cts = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                new AgentService().RunAsync(cts.Token).GetAwaiter().GetResult();
                return 0;
            }

            if (a.Has("--agent-replace"))
            {
                AuditLog.Initialise(AppPaths.MachineLogs, "agent");
                return Core.Updates.AppUpdater.RunAgentReplaceAsync().GetAwaiter().GetResult();
            }

            if (a.Has("--elevated-job"))
            {
                // No log directory: entries go to the shared file the UI tails (and the UI persists them).
                return JobRunner.RunElevatedHelperAsync(a.Value("--elevated-job")!, a.Value("--log")!, a.Value("--result")!).GetAwaiter().GetResult();
            }

            if (a.Has("--set-run-mode"))
            {
                // Started elevated by the workstation window: ask the agent service to change its run mode.
                if (!Enum.TryParse<Core.Protocol.AgentRunMode>(a.Value("--set-run-mode"), out var mode)) return 2;
                var resp = Core.Agent.AgentPipe.SendAsync(new Core.Protocol.PipeRequest { Type = "runmode", RunMode = mode }).GetAwaiter().GetResult();
                return resp == null ? 3 : resp.Ok ? 0 : 1;
            }

            if (a.Has("--elevated-action"))
            {
                var log = a.Value("--log");
                if (log != null) AuditLog.AddFileSink(log);
                return ElevatedActions.RunAsync(a.Value("--elevated-action")!, a).GetAwaiter().GetResult();
            }

            if (a.Has("--update-managed"))
            {
                var machine = a.Has("--machine");
                AuditLog.Initialise(machine ? AppPaths.MachineLogs : AppPaths.UserLogs, "autoupdate");
                var results = AutoUpdater.UpdateManagedAsync(machine).GetAwaiter().GetResult();
                return results.All(r => r.Success) ? 0 : 1;
            }

            if (a.Has("--install-agent"))
            {
                AttachConsole(-1);
                AuditLog.Initialise(AppPaths.MachineLogs, "setup");
                AuditLog.EntryAdded += e => Console.WriteLine($"{e.Level}: {e.Message}");
                if (!SystemInfo.IsElevated) { Console.WriteLine("Run this command from an elevated prompt."); return 5; }
                var server = a.Value("--server");
                var thumb = a.Value("--thumbprint");
                if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(thumb)) { Console.WriteLine("Usage: SoftwareCentre.exe --install-agent --server https://SERVER:8531 --thumbprint <SHA256> --joinkey <8-digit key> [--replace SC-XXXX-XXXX]"); return 87; }
                var r = AgentInstaller.InstallAsync(ServerCertificate.NormaliseServerUrl(server), thumb, a.Value("--token"), a.Value("--replace"), a.Value("--joinkey")).GetAwaiter().GetResult();
                return r.Success ? 0 : 1;
            }

            if (a.Has("--uninstall-agent"))
            {
                AuditLog.Initialise(AppPaths.MachineLogs, "setup");
                if (!SystemInfo.IsElevated) return 5;
                AgentInstaller.UninstallAsync().GetAwaiter().GetResult();
                return 0;
            }

            if (a.Has("--tray"))
            {
                AuditLog.Initialise(AppPaths.UserLogs, "tray");
                return TrayApp.Run();
            }

            return RunUi(a);
        }
        catch (Exception ex)
        {
            try { AuditLog.Error("Startup", ex.Message, ex.ToString()); } catch { }
            if (Environment.UserInteractive && !a.Has("--elevated-job") && !a.Has("--elevated-action"))
                MessageBox.Show(ex.Message, "Software Centre could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    static int RunService(ServiceBase service, string logPrefix)
    {
        AuditLog.Initialise(AppPaths.MachineLogs, logPrefix);
        ServiceBase.Run(service);
        return 0;
    }

    static int RunUi(Args a)
    {
        // Restarting (e.g. after enabling the server role): wait for the previous instance to exit first.
        if (int.TryParse(a.Value("--after"), out var previous))
        {
            try { System.Diagnostics.Process.GetProcessById(previous).WaitForExit(15000); } catch { }
        }

        using var single = new SingleInstance("SoftwareCentreUI");
        if (!single.IsFirst)
        {
            single.SignalFirst();
            return 0;
        }

        AuditLog.Initialise(AppPaths.UserLogs, "audit");
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        Ui.LoadTheme(app, AppSettings.Current.DarkMode);
        app.DispatcherUnhandledException += (_, e) =>
        {
            AuditLog.Error("UI", e.Exception.Message, e.Exception.ToString());
            Ui.Error("Something went wrong", e.Exception.Message);
            e.Handled = true;
        };

        var mode = AppModeDetector.Detect(a.Has("--client") || a.Has("--managed") || a.Has("--request"));
        // Agent mode shows only "This workstation is managed by …"; the full self-service window opens on request.
        Window window = mode == AppMode.Client && !a.Has("--request") ? new ManagedWindow() : new MainWindow(mode);
        single.OnSignal(() => app.Dispatcher.Invoke(() =>
        {
            var w = app.MainWindow ?? window;
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Show();
            w.Activate();
        }));
        return app.Run(window);
    }

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
}

/// <summary>Minimal argument reader: flags and "--name value" pairs.</summary>
public sealed class Args
{
    readonly string[] _args;
    public Args(string[] args) => _args = args;
    public bool Has(string flag) => _args.Any(x => string.Equals(x, flag, StringComparison.OrdinalIgnoreCase));
    public string? Value(string name)
    {
        for (int i = 0; i < _args.Length - 1; i++)
            if (string.Equals(_args[i], name, StringComparison.OrdinalIgnoreCase)) return _args[i + 1];
        return null;
    }
}

public sealed class SingleInstance : IDisposable
{
    readonly Mutex _mutex;
    readonly EventWaitHandle _event;
    public bool IsFirst { get; }

    public SingleInstance(string name)
    {
        _mutex = new Mutex(true, $"Local\\{name}", out var created);
        IsFirst = created;
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\{name}.Show");
    }

    public void SignalFirst() => _event.Set();

    public void OnSignal(Action action)
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try { _event.WaitOne(); action(); } catch { return; }
            }
        }) { IsBackground = true };
        t.Start();
    }

    public void Dispose()
    {
        if (IsFirst) try { _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
    }
}
