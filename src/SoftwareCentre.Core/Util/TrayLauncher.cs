using System.Runtime.InteropServices;

namespace SoftwareCentre.Core.Util;

/// <summary>
/// Makes sure the Software Centre icon is by the clock for every signed-in user. Runs inside the agent and server
/// Windows services (LocalSystem): for each active session without a running tray it starts
/// "SoftwareCentre.exe --tray" in that user's session. This works straight after installation, without signing out.
/// </summary>
public static class TrayLauncher
{
    /// <summary>Per-session, globally visible mutex held by the tray so the services can see it is running.</summary>
    public static string MutexName(int sessionId) => $"Global\\SoftwareCentreTray-S{sessionId}";

    public static async Task RunAsync(CancellationToken ct)
    {
        if (!SystemInfo.IsSystemAccount) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            while (!ct.IsCancellationRequested)
            {
                try { LaunchMissing(); }
                catch (Exception ex) { AuditLog.Debug("Tray", $"Tray launcher: {ex.Message}"); }
                await Task.Delay(TimeSpan.FromSeconds(45), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    static void LaunchMissing()
    {
        var exe = File.Exists(AppPaths.InstalledExe) ? AppPaths.InstalledExe : AppPaths.ExePath;
        foreach (var session in ActiveUserSessions())
        {
            if (Mutex.TryOpenExisting(MutexName(session), out var m)) { m.Dispose(); continue; }
            if (StartInSession(session, exe, "--tray"))
                AuditLog.Info("Tray", $"Started the Software Centre tray icon in session {session}.");
        }
    }

    static List<int> ActiveUserSessions()
    {
        var list = new List<int>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count)) return list;
        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(buffer + i * size);
                if (info.State == 0 /* WTSActive */ && info.SessionID != 0) list.Add(info.SessionID);
            }
        }
        finally { WTSFreeMemory(buffer); }
        return list;
    }

    static bool StartInSession(int sessionId, string exe, string args)
    {
        if (!WTSQueryUserToken((uint)sessionId, out var token)) return false;
        IntPtr env = IntPtr.Zero;
        try
        {
            CreateEnvironmentBlock(out env, token, false);
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = "winsta0\\default" };
            var cmd = $"\"{exe}\" {args}";
            var ok = CreateProcessAsUser(token, null, cmd, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW, env, Path.GetDirectoryName(exe), ref si, out var pi);
            if (ok)
            {
                CloseHandle(pi.hProcess);
                CloseHandle(pi.hThread);
            }
            return ok;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(token);
        }
    }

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

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(IntPtr token, string? application, string commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInfo);
}
