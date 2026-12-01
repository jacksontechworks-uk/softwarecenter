using System.Runtime.InteropServices;

namespace SoftwareCentre.Core.Util;

/// <summary>Live disk activity (% disk time across all physical disks) via the PDH API.</summary>
public sealed class DiskMonitor : IDisposable
{
    IntPtr _query;
    IntPtr _counter;
    bool _ok;

    public DiskMonitor()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) return;
            if (PdhAddEnglishCounter(_query, @"\PhysicalDisk(_Total)\% Disk Time", IntPtr.Zero, out _counter) != 0) return;
            PdhCollectQueryData(_query);
            _ok = true;
        }
        catch { _ok = false; }
    }

    /// <summary>Disk busy percentage since the previous call (0–100), or null if unavailable.</summary>
    public double? Sample()
    {
        if (!_ok) return null;
        try
        {
            if (PdhCollectQueryData(_query) != 0) return null;
            if (PdhGetFormattedCounterValue(_counter, PDH_FMT_DOUBLE, out _, out var value) != 0) return null;
            return Math.Clamp(value.doubleValue, 0, 100);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) { PdhCloseQuery(_query); _query = IntPtr.Zero; }
    }

    const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Explicit)]
    struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double doubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
}
