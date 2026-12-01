using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SoftwareCentre.Core.Server;

/// <summary>
/// Self-signed TLS certificate for the server. Agents pin its SHA-256 thumbprint (trust on first use,
/// confirmed by the person connecting the agent, or passed to the MSI), so no PKI is required.
/// </summary>
public static class ServerCertificate
{
    static string PfxPath => Path.Combine(AppPaths.ServerData, "server.pfx");
    public static string ThumbprintPath => Path.Combine(AppPaths.ServerData, "server.thumbprint");

    public static X509Certificate2 LoadOrCreate()
    {
        if (File.Exists(PfxPath))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(PfxPath, null, X509KeyStorageFlags.MachineKeySet);
                if (existing.NotAfter > DateTime.Now.AddDays(30)) return existing;
            }
            catch { /* regenerate */ }
        }

        using var rsa = RSA.Create(3072);
        var host = Environment.MachineName;
        var fqdn = host;
        try { fqdn = Dns.GetHostEntry(host).HostName; } catch { }

        var req = new CertificateRequest($"CN={host}, O=Software Centre Server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        if (!string.Equals(fqdn, host, StringComparison.OrdinalIgnoreCase)) san.AddDnsName(fqdn);
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in Util.SystemInfo.IPv4Addresses())
            if (IPAddress.TryParse(ip, out var a)) san.AddIpAddress(a);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(10));
        var pfx = cert.Export(X509ContentType.Pfx);
        AppPaths.Ensure(AppPaths.ServerData);
        File.WriteAllBytes(PfxPath, pfx);
        // Re-import with a persisted machine key: SChannel cannot use ephemeral keys.
        var loaded = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
        File.WriteAllText(ThumbprintPath, Thumbprint(loaded));
        AuditLog.Info("Server", $"Generated server certificate for {host}. Thumbprint {Format(Thumbprint(loaded))}");
        return loaded;
    }

    public static string Thumbprint(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    /// <summary>Groups of 4 for display/comparison by humans.</summary>
    public static string Format(string thumbprint) =>
        string.Join(" ", Enumerable.Range(0, (thumbprint.Length + 3) / 4).Select(i => thumbprint.Substring(i * 4, Math.Min(4, thumbprint.Length - i * 4))));

    public static string Normalise(string? thumbprint) =>
        new string((thumbprint ?? "").Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>HttpClient that only trusts the server whose certificate matches <paramref name="pinnedThumbprint"/>.
    /// When null, any certificate is accepted and its thumbprint is reported through <paramref name="observed"/> (first contact).</summary>
    public static HttpClient CreatePinnedClient(string baseUrl, string? pinnedThumbprint, Action<string>? observed = null, TimeSpan? timeout = null)
    {
        var pin = Normalise(pinnedThumbprint);
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert == null) return false;
                    var tp = Thumbprint(cert);
                    observed?.Invoke(tp);
                    return pin.Length == 0 || string.Equals(tp, pin, StringComparison.OrdinalIgnoreCase);
                },
            },
        };
        return new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = timeout ?? TimeSpan.FromSeconds(60) };
    }

    public static string NormaliseServerUrl(string input)
    {
        var s = input.Trim();
        if (!s.Contains("://")) s = "https://" + s;
        var uri = new Uri(s);
        var port = uri.IsDefaultPort ? AppPaths.DefaultServerPort : uri.Port;
        return $"https://{uri.Host}:{port}";
    }
}
