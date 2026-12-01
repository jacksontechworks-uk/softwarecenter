using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Deploy;

public sealed class RemoteCredential
{
    public string User { get; }
    public string Domain { get; }
    public string Password { get; }

    public RemoteCredential(string userInput, string password)
    {
        Password = password;
        if (userInput.Contains('\\'))
        {
            var p = userInput.Split('\\', 2);
            Domain = p[0] == "." ? "." : p[0];
            User = p[1];
        }
        else if (userInput.Contains('@'))
        {
            User = userInput;
            Domain = "";
        }
        else
        {
            User = userInput;
            Domain = ".";
        }
    }
}

/// <summary>
/// Pushes the agent to a remote Windows machine using supplied administrator credentials (never stored):
///  1. authenticate with LogonUser(LOGON32_LOGON_NEW_CREDENTIALS) and impersonate for outbound connections
///  2. copy SoftwareCentre.exe + bootstrap.json to \\target\ADMIN$\Temp\SoftwareCentreSetup
///  3. create and start a temporary "SoftwareCentreSetup" service via the remote Service Control Manager
///  4. the setup service installs the real agent service locally, writes result.json and stops
///  5. remove the temporary service and files
/// Works with domain accounts and with local administrator accounts (workgroup machines need the built-in
/// Administrator or LocalAccountTokenFilterPolicy=1 for UAC remote restrictions).
/// </summary>
public static class RemoteDeployer
{
    public static Task<SetupResult> DeployAgentAsync(string target, RemoteCredential cred, SetupBootstrap bootstrap, Action<string> log, CancellationToken ct)
        => Task.Run(() => Deploy(target, cred, bootstrap, log, ct), ct);

    static SetupResult Deploy(string target, RemoteCredential cred, SetupBootstrap bootstrap, Action<string> log, CancellationToken ct)
    {
        if (!LogonUser(cred.User, cred.Domain, cred.Password, LOGON32_LOGON_NEW_CREDENTIALS, LOGON32_PROVIDER_WINNT50, out var token))
            return Fail($"Could not use the supplied credentials: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        using (token)
        {
            return WindowsIdentity.RunImpersonated(token, () =>
            {
                var share = $@"\\{target}\ADMIN$\Temp\SoftwareCentreSetup";
                IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero;
                try
                {
                    log($"{target}: connecting to ADMIN$ share…");
                    Directory.CreateDirectory(share);
                    var resultPath = Path.Combine(share, "result.json");
                    if (File.Exists(resultPath)) File.Delete(resultPath);

                    log($"{target}: copying Software Centre ({new FileInfo(AppPaths.ExePath).Length / 1024 / 1024} MB)…");
                    File.Copy(AppPaths.ExePath, Path.Combine(share, AppPaths.ExeName), true);
                    foreach (var extra in new[] { "branding.json", "logo.png" })
                    {
                        var src = Path.Combine(Branding.Current.LoadedFrom != null ? Path.GetDirectoryName(Branding.Current.LoadedFrom)! : AppPaths.ExeDirectory, extra);
                        if (File.Exists(src)) File.Copy(src, Path.Combine(share, extra), true);
                    }
                    Json.WriteFile(Path.Combine(share, "bootstrap.json"), bootstrap);

                    log($"{target}: creating temporary setup service…");
                    scm = OpenSCManager(target, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE);
                    if (scm == IntPtr.Zero) return Fail(Win32("Could not open the remote Service Control Manager"));

                    var old = OpenService(scm, AppPaths.SetupServiceName, SERVICE_ALL_ACCESS);
                    if (old != IntPtr.Zero)
                    {
                        var st = new SERVICE_STATUS();
                        ControlService(old, SERVICE_CONTROL_STOP, ref st);
                        DeleteService(old);
                        CloseServiceHandle(old);
                        Thread.Sleep(1500);
                    }

                    svc = CreateService(scm, AppPaths.SetupServiceName, "Software Centre Setup", SERVICE_ALL_ACCESS,
                        SERVICE_WIN32_OWN_PROCESS, SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL,
                        $"\"%SystemRoot%\\Temp\\SoftwareCentreSetup\\{AppPaths.ExeName}\" --setup-service",
                        null, IntPtr.Zero, null, null, null);
                    if (svc == IntPtr.Zero) return Fail(Win32("Could not create the setup service"));

                    if (!StartService(svc, 0, null)) return Fail(Win32("Could not start the setup service"));
                    log($"{target}: installing agent service…");

                    var deadline = DateTime.UtcNow.AddMinutes(10);
                    while (DateTime.UtcNow < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        Thread.Sleep(2000);
                        var status = new SERVICE_STATUS();
                        if (QueryServiceStatus(svc, ref status) && status.dwCurrentState == SERVICE_STOPPED) break;
                    }

                    var result = Json.ReadFile<SetupResult>(resultPath)
                                 ?? new SetupResult { Success = false, Message = "The setup service finished without reporting a result." };
                    result.Hostname ??= target;
                    return result;
                }
                catch (UnauthorizedAccessException)
                {
                    return Fail("Access denied. The account must be a local administrator on the target. For local (non-domain) accounts, UAC remote restrictions may block access (LocalAccountTokenFilterPolicy).");
                }
                catch (IOException ex)
                {
                    return Fail($"Cannot reach \\\\{target}\\ADMIN$: {ex.Message} Check File and Printer Sharing is allowed through the firewall.");
                }
                catch (OperationCanceledException)
                {
                    return Fail("Cancelled.");
                }
                catch (Exception ex)
                {
                    return Fail(ex.Message);
                }
                finally
                {
                    if (svc != IntPtr.Zero) { DeleteService(svc); CloseServiceHandle(svc); }
                    if (scm != IntPtr.Zero) CloseServiceHandle(scm);
                    for (int i = 0; i < 5; i++)
                    {
                        try { if (Directory.Exists(share)) Directory.Delete(share, true); break; }
                        catch { Thread.Sleep(1500); }
                    }
                }
            });
        }

        SetupResult Fail(string msg) => new() { Success = false, Message = msg, Hostname = target };
        static string Win32(string what) => $"{what}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
    }

    const int LOGON32_LOGON_NEW_CREDENTIALS = 9;
    const int LOGON32_PROVIDER_WINNT50 = 3;
    const uint SC_MANAGER_CONNECT = 0x0001;
    const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
    const uint SERVICE_ALL_ACCESS = 0xF01FF;
    const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    const uint SERVICE_DEMAND_START = 0x3;
    const uint SERVICE_ERROR_NORMAL = 0x1;
    const uint SERVICE_CONTROL_STOP = 0x1;
    const uint SERVICE_STOPPED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenSCManager(string machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenService(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateService(IntPtr scm, string name, string displayName, uint access, uint serviceType, uint startType,
        uint errorControl, string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool StartService(IntPtr svc, int argc, string[]? argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool ControlService(IntPtr svc, uint control, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool QueryServiceStatus(IntPtr svc, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DeleteService(IntPtr svc);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CloseServiceHandle(IntPtr handle);
}
