using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SoftwareCentre.Core.Util;

/// <summary>
/// Runs a command in the signed-in user's session from the agent service (LocalSystem). Used by the agent's User session
/// and Hybrid run modes: winget then starts the way it does when the user runs it (with App Installer's own runtime).
/// If the user is an administrator, the command runs with their full (elevated) token, so machine-wide installs work
/// without a UAC prompt; for a standard user it runs with their normal rights.
/// </summary>
public static class UserSession
{
    public sealed record SignedInUser(int SessionId, string Name, bool Admin);

    /// <summary>The user at the console (or the first active session, e.g. Remote Desktop), or null if nobody is signed in.</summary>
    public static SignedInUser? Current()
    {
        if (!OperatingSystem.IsWindows() || !SystemInfo.IsSystemAccount) return null;
        foreach (var session in Candidates())
        {
            if (!WTSQueryUserToken((uint)session, out var token)) continue;
            try
            {
                var (_, admin) = PickToken(token);
                string name;
                try { using var id = new WindowsIdentity(token); name = id.Name; } catch { name = $"session {session}"; }
                return new SignedInUser(session, name, admin);
            }
            finally { CloseHandle(token); }
        }
        return null;
    }

    static IEnumerable<int> Candidates()
    {
        var console = WTSGetActiveConsoleSessionId();
        if (console != 0xFFFFFFFF && console != 0) yield return (int)console;
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count)) yield break;
        var list = new List<int>();
        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(buffer + i * size);
                if (info.State == 0 && info.SessionID != 0 && info.SessionID != console) list.Add(info.SessionID);
            }
        }
        finally { WTSFreeMemory(buffer); }
        foreach (var s in list) yield return s;
    }

    /// <summary>
    /// The token to run with: an administrator's full (linked) token when UAC gave them a filtered one, otherwise the
    /// session token. The returned handle is either the input token or a new one the caller must close.
    /// </summary>
    static (IntPtr Token, bool Admin) PickToken(IntPtr token)
    {
        if (GetTokenInformation(token, TokenElevationType, out int type, sizeof(int), out _) && type == 3 /* Limited */)
        {
            if (GetTokenInformation(token, TokenLinkedToken, out IntPtr linked, IntPtr.Size, out _) && linked != IntPtr.Zero)
                return (linked, true);
        }
        try
        {
            using var id = new WindowsIdentity(token);
            return (token, new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator));
        }
        catch { return (token, false); }
    }

    /// <summary>
    /// Runs <paramref name="commandLine"/> (through cmd.exe, so PATH and App Execution Aliases resolve as for the user)
    /// in the signed-in user's session and returns its exit code and output, or null if nobody is signed in.
    /// </summary>
    public static async Task<(ProcessResult Result, SignedInUser User)?> RunAsync(string commandLine, TimeSpan timeout, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !SystemInfo.IsSystemAccount) return null;
        foreach (var session in Candidates())
        {
            if (!WTSQueryUserToken((uint)session, out var sessionToken)) continue;
            IntPtr token = IntPtr.Zero, env = IntPtr.Zero;
            var output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", $"sc-user-{Guid.NewGuid():N}.log");
            try
            {
                bool admin;
                (token, admin) = PickToken(sessionToken);
                string name;
                try { using var id = new WindowsIdentity(sessionToken); name = id.Name; } catch { name = $"session {session}"; }
                CreateEnvironmentBlock(out env, token, false);
                var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = "winsta0\\default" };
                var cmd = $"\"{Path.Combine(Environment.SystemDirectory, "cmd.exe")}\" /d /s /c \"{commandLine} > \"{output}\" 2>&1\"";
                if (!CreateProcessAsUser(token, null, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW, env, null, ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Couldn't start the command in the user's session");
                try
                {
                    var deadline = DateTime.UtcNow + timeout;
                    var timedOut = false;
                    var process = pi.hProcess;
                    while (await Task.Run(() => WaitForSingleObject(process, 500)) == WAIT_TIMEOUT)
                    {
                        if (ct.IsCancellationRequested || DateTime.UtcNow > deadline)
                        {
                            timedOut = !ct.IsCancellationRequested;
                            TerminateProcess(pi.hProcess, 1);
                            ct.ThrowIfCancellationRequested();
                            break;
                        }
                    }
                    GetExitCodeProcess(pi.hProcess, out var exit);
                    string text = "";
                    for (var i = 0; i < 10; i++)
                    {
                        try { text = File.Exists(output) ? await File.ReadAllTextAsync(output, ct) : ""; break; }
                        catch (IOException) { await Task.Delay(200, ct); }
                    }
                    return (new ProcessResult(unchecked((int)exit), text, "", timedOut), new SignedInUser(session, name, admin));
                }
                finally
                {
                    CloseHandle(pi.hProcess);
                    CloseHandle(pi.hThread);
                }
            }
            finally
            {
                if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
                if (token != IntPtr.Zero && token != sessionToken) CloseHandle(token);
                CloseHandle(sessionToken);
                try { File.Delete(output); } catch { }
            }
        }
        return null;
    }

    const int TokenElevationType = 18;
    const int TokenLinkedToken = 19;
    const uint WAIT_TIMEOUT = 0x102;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    const uint CREATE_NO_WINDOW = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    struct WTS_SESSION_INFO
    {
        public int SessionID;
        public IntPtr pWinStationName;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int infoClass, out IntPtr info, int length, out int returned);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(IntPtr token, string? application, string commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInfo);
}
