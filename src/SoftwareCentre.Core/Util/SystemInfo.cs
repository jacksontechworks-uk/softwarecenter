using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace SoftwareCentre.Core.Util;

public static class SystemInfo
{
    /// <summary>Full release version including any pre-release label (e.g. 1.0.0-beta.2).</summary>
    public static string AppVersion
    {
        get
        {
            var asm = typeof(SystemInfo).Assembly;
            var info = (Attribute.GetCustomAttribute(asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute)) as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
            return asm.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";
        }
    }

    public static string PrimaryIPv4 => IPv4Addresses().FirstOrDefault(a => !a.StartsWith("169.254.")) ?? "—";

    /// <summary>Total and free GB on the system drive.</summary>
    public static (double totalGb, double freeGb) SystemDrive()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var d = new DriveInfo(root);
            return (Math.Round(d.TotalSize / 1073741824.0, 1), Math.Round(d.AvailableFreeSpace / 1073741824.0, 1));
        }
        catch { return (0, 0); }
    }

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    public static bool IsSystemAccount
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return id.IsSystem;
            }
            catch { return false; }
        }
    }

    public static string CurrentUser
    {
        get
        {
            try { using var id = WindowsIdentity.GetCurrent(); return id.Name; } catch { return Environment.UserName; }
        }
    }

    public static string Hostname => Environment.MachineName;

    public static string Domain
    {
        get
        {
            try { return IPGlobalProperties.GetIPGlobalProperties().DomainName ?? ""; } catch { return ""; }
        }
    }

    public static bool IsDomainJoined => !string.IsNullOrWhiteSpace(Domain);

    public static string OsDescription
    {
        get
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var product = k?.GetValue("ProductName") as string ?? "Windows";
                var display = k?.GetValue("DisplayVersion") as string ?? k?.GetValue("ReleaseId") as string ?? "";
                var build = k?.GetValue("CurrentBuildNumber") as string ?? "";
                if (int.TryParse(build, out var b) && b >= 22000) product = product.Replace("Windows 10", "Windows 11");
                return $"{product} {display} (build {build})".Trim();
            }
            catch { return RuntimeInformation.OSDescription; }
        }
    }

    /// <summary>Physical, operational NIC MAC addresses formatted AA-BB-CC-DD-EE-FF.</summary>
    public static List<string> MacAddresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                if (bytes.Length != 6 || bytes.All(b => b == 0)) continue;
                var mac = FormatMac(bytes);
                if (!list.Contains(mac)) list.Add(mac);
            }
        }
        catch { }
        return list;
    }

    /// <summary>Network interfaces that are up, with their IPv4 addresses (for choosing what the server listens on).</summary>
    public static List<(string Name, string Address, string Description)> IPv4Interfaces()
    {
        var list = new List<(string, string, string)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) list.Add((nic.Name, ua.Address.ToString(), nic.Description));
            }
        }
        catch { }
        return list;
    }

    public static List<string> IPv4Addresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) list.Add(ua.Address.ToString());
            }
        }
        catch { }
        return list;
    }

    public static string FormatMac(byte[] bytes) => string.Join("-", bytes.Select(b => b.ToString("X2")));

    /// <summary>Normalises any MAC notation (aa:bb.., aabb.ccdd.., AA-BB..) to 12 upper-case hex chars.</summary>
    public static string NormaliseMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return "";
        return new string(mac.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());
    }

    public static string PrettyMac(string mac)
    {
        var n = NormaliseMac(mac);
        if (n.Length != 12) return mac;
        return string.Join("-", Enumerable.Range(0, 6).Select(i => n.Substring(i * 2, 2)));
    }

    /// <summary>User logged on at the physical console (works when running as SYSTEM).</summary>
    public static string? ConsoleUser()
    {
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return null;
            var user = QuerySession(session, 5 /* WTSUserName */);
            var domain = QuerySession(session, 7 /* WTSDomainName */);
            if (string.IsNullOrEmpty(user)) return null;
            return string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
        }
        catch { return null; }
    }

    static string? QuerySession(uint session, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, infoClass, out var buffer, out _)) return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);

    /// <summary>Starts this exe elevated (UAC). Returns null if the user cancelled the prompt.</summary>
    public static Process? StartElevated(string arguments, bool hidden = true, string? exe = null)
    {
        var psi = new ProcessStartInfo(exe ?? AppPaths.ExePath, arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
        };
        try { return Process.Start(psi); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return null; }
    }

    public static bool MatchesWildcard(string value, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(value ?? "", rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}
