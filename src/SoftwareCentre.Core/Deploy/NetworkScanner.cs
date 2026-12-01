using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Deploy;

public sealed class DiscoveredHost
{
    public string Address { get; set; } = "";
    public string? Hostname { get; set; }
    public string? Mac { get; set; }
    public bool Responds { get; set; }
    public bool SmbOpen { get; set; }
    public string Source { get; set; } = "Network scan";
    public string? ManagedStatus { get; set; }
    public bool Selected { get; set; }
    public string? DeployStatus { get; set; }

    /// <summary>Name used for remote deployment (hostname preferred so Kerberos works on domains).</summary>
    public string Target => !string.IsNullOrWhiteSpace(Hostname) ? Hostname! : Address;
    public string DisplayName => Hostname ?? Address;
}

/// <summary>Finds Windows machines on the local network (ping + SMB probe, ARP for MAC) or in Active Directory.</summary>
public static class NetworkScanner
{
    public const int MaxHosts = 4096;

    public static List<string> LocalSubnets()
    {
        var list = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var prefix = Math.Max(ua.PrefixLength, 22); // never sweep more than a /22 by default
                if (ua.Address.ToString().StartsWith("169.254.")) continue;
                var net = ToUInt(ua.Address) & Mask(prefix);
                var cidr = $"{FromUInt(net)}/{prefix}";
                if (!list.Contains(cidr)) list.Add(cidr);
            }
        }
        return list;
    }

    /// <summary>Accepts "10.0.0.0/24", "10.0.0.10-10.0.0.50", "10.0.0.10-50" or a single address, comma separated.</summary>
    public static List<IPAddress> ExpandRange(string text)
    {
        var result = new List<IPAddress>();
        foreach (var part in text.Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Contains('/'))
            {
                var bits = part.Split('/');
                var ip = IPAddress.Parse(bits[0]);
                var prefix = int.Parse(bits[1]);
                if (prefix < 16) throw new ArgumentException("Ranges larger than /16 are not supported.");
                var net = ToUInt(ip) & Mask(prefix);
                var count = 1u << (32 - prefix);
                var first = prefix >= 31 ? net : net + 1;
                var last = prefix >= 31 ? net + count - 1 : net + count - 2;
                for (var a = first; a <= last && result.Count < MaxHosts; a++) result.Add(FromUInt(a));
            }
            else if (part.Contains('-'))
            {
                var bits = part.Split('-');
                var start = IPAddress.Parse(bits[0]);
                var endText = bits[1].Contains('.') ? bits[1] : string.Join('.', bits[0].Split('.').Take(3)) + "." + bits[1];
                var s = ToUInt(start);
                var e = ToUInt(IPAddress.Parse(endText));
                for (var a = s; a <= e && result.Count < MaxHosts; a++) result.Add(FromUInt(a));
            }
            else if (IPAddress.TryParse(part, out var single))
            {
                result.Add(single);
            }
            else
            {
                try { result.AddRange(Dns.GetHostAddresses(part).Where(a => a.AddressFamily == AddressFamily.InterNetwork).Take(1)); } catch { }
            }
        }
        return result.Distinct().ToList();
    }

    public static async Task<List<DiscoveredHost>> ScanAsync(IEnumerable<IPAddress> addresses, IProgress<(int done, int total)>? progress, CancellationToken ct)
    {
        var list = addresses.ToList();
        var found = new System.Collections.Concurrent.ConcurrentBag<DiscoveredHost>();
        int done = 0;
        using var gate = new SemaphoreSlim(64);
        var tasks = list.Select(async ip =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var host = await ProbeAsync(ip, ct);
                if (host != null) found.Add(host);
            }
            finally
            {
                gate.Release();
                progress?.Report((Interlocked.Increment(ref done), list.Count));
            }
        });
        await Task.WhenAll(tasks);
        return found.OrderBy(h => ToUInt(IPAddress.Parse(h.Address))).ToList();
    }

    static async Task<DiscoveredHost?> ProbeAsync(IPAddress ip, CancellationToken ct)
    {
        var pingTask = PingAsync(ip);
        var smbTask = TcpOpenAsync(ip, 445, 600, ct);
        await Task.WhenAll(pingTask, smbTask);
        if (!pingTask.Result && !smbTask.Result) return null;

        var host = new DiscoveredHost { Address = ip.ToString(), Responds = pingTask.Result, SmbOpen = smbTask.Result };
        host.Mac = ArpMac(ip);
        try
        {
            var dnsTask = Dns.GetHostEntryAsync(ip);
            if (await Task.WhenAny(dnsTask, Task.Delay(1500, ct)) == dnsTask && dnsTask.IsCompletedSuccessfully)
                host.Hostname = dnsTask.Result.HostName.Split('.')[0].ToUpperInvariant();
        }
        catch { }
        return host;
    }

    public static async Task<bool> PingAsync(IPAddress ip, int timeout = 700)
    {
        try
        {
            using var p = new Ping();
            var r = await p.SendPingAsync(ip, timeout);
            return r.Status == IPStatus.Success;
        }
        catch { return false; }
    }

    public static async Task<bool> TcpOpenAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync(ip, port, cts.Token);
            return client.Connected;
        }
        catch { return false; }
    }

    /// <summary>Computers from Active Directory (enabled computer accounts) via ADSI. Requires a domain-joined machine.</summary>
    public static async Task<List<DiscoveredHost>> QueryActiveDirectoryAsync(IProgress<(int done, int total)>? progress, CancellationToken ct)
    {
        const string script = """
            $s = [adsisearcher]'(&(objectCategory=computer)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))'
            $s.PageSize = 1000
            [void]$s.PropertiesToLoad.Add('name'); [void]$s.PropertiesToLoad.Add('dnshostname'); [void]$s.PropertiesToLoad.Add('operatingsystem')
            foreach ($r in $s.FindAll()) { $os = "$($r.Properties.operatingsystem)"; if ($os -like 'Windows*') { "$($r.Properties.name)|$($r.Properties.dnshostname)" } }
            """;
        var r = await ProcessRunner.RunPowerShellAsync(script, timeout: TimeSpan.FromMinutes(2), ct: ct);
        if (!r.Success && r.Output.Trim().Length == 0) throw new InvalidOperationException("Active Directory query failed. " + r.Error.Trim());

        var names = r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('|')).Where(p => p[0].Length > 0).ToList();
        var results = new System.Collections.Concurrent.ConcurrentBag<DiscoveredHost>();
        int done = 0;
        using var gate = new SemaphoreSlim(32);
        await Task.WhenAll(names.Select(async n =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var h = new DiscoveredHost { Hostname = n[0].ToUpperInvariant(), Source = "Active Directory" };
                try
                {
                    var addr = (await Dns.GetHostAddressesAsync(n.Length > 1 && n[1].Length > 0 ? n[1] : n[0], ct)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (addr != null)
                    {
                        h.Address = addr.ToString();
                        h.Responds = await PingAsync(addr);
                        h.SmbOpen = await TcpOpenAsync(addr, 445, 600, ct);
                        h.Mac = ArpMac(addr);
                    }
                }
                catch { h.Address = "(no DNS record)"; }
                results.Add(h);
            }
            finally
            {
                gate.Release();
                progress?.Report((Interlocked.Increment(ref done), names.Count));
            }
        }));
        return results.OrderBy(h => h.Hostname).ToList();
    }

    static string? ArpMac(IPAddress ip)
    {
        try
        {
            var mac = new byte[6];
            uint len = 6;
            var dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
            if (SendARP(dest, 0, mac, ref len) == 0 && len == 6) return SystemInfo.FormatMac(mac);
        }
        catch { }
        return null;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint physicalAddrLen);

    static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    static IPAddress FromUInt(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
    static uint Mask(int prefix) => prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
}
