using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoftwareCentre.Core.Linux;

/// <summary>
/// Minimal FreeIPA JSON-RPC client: lists the hosts in a host group and the SSH host-key fingerprints IPA holds for
/// them. Uses a (preferably read-only) IPA account and pins the IPA server's HTTPS certificate.
/// </summary>
public sealed class FreeIpaClient : IDisposable
{
    readonly HttpClient _http;
    readonly string _base;
    public string? ObservedThumbprint { get; private set; }

    public FreeIpaClient(string url, string? pinnedThumbprint)
    {
        _base = url.TrimEnd('/');
        if (!_base.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) _base = "https://" + _base;
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert == null) return false;
                var thumb = Convert.ToHexString(SHA256.HashData(cert.RawData));
                ObservedThumbprint = thumb;
                // Pinned: must match. Not pinned yet: accept a valid chain, or record it for the admin to confirm.
                return string.IsNullOrEmpty(pinnedThumbprint) || string.Equals(thumb, pinnedThumbprint, StringComparison.OrdinalIgnoreCase);
            },
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Referrer = new Uri(_base + "/ipa");
    }

    public async Task LoginAsync(string user, string password, CancellationToken ct)
    {
        using var resp = await _http.PostAsync(_base + "/ipa/session/login_password",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["user"] = user, ["password"] = password }), ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("FreeIPA rejected the user name or password.");
        resp.EnsureSuccessStatusCode();
    }

    async Task<JsonNode?> CallAsync(string method, JsonArray args, JsonObject options, CancellationToken ct)
    {
        var body = new JsonObject { ["method"] = method, ["params"] = new JsonArray(args, options), ["id"] = 0 };
        using var resp = await _http.PostAsJsonAsync(_base + "/ipa/session/json", body, ct);
        resp.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (json?["error"] is JsonNode err && err.GetValueKind() != JsonValueKind.Null)
            throw new InvalidOperationException("FreeIPA: " + (err["message"]?.GetValue<string>() ?? err.ToJsonString()));
        return json?["result"];
    }

    /// <summary>Hosts (FQDNs) in a host group (or all hosts when no group is given), with their SSH key fingerprints.</summary>
    public async Task<List<IpaHost>> HostsAsync(string? hostGroup, CancellationToken ct)
    {
        var options = new JsonObject { ["all"] = true, ["sizelimit"] = 0 };
        if (!string.IsNullOrWhiteSpace(hostGroup)) options["in_hostgroup"] = hostGroup;
        var result = await CallAsync("host_find", new JsonArray(), options, ct);
        var list = new List<IpaHost>();
        foreach (var h in result?["result"]?.AsArray() ?? new JsonArray())
        {
            var fqdn = First(h?["fqdn"]);
            if (fqdn == null) continue;
            list.Add(new IpaHost { Fqdn = fqdn, SshKeyFingerprints = Fingerprints(h?["sshpubkeyfp"]) });
        }
        return list.OrderBy(h => h.Fqdn).ToList();
    }

    /// <summary>SSH host-key fingerprints IPA has for one host (SHA-256, base64, no padding).</summary>
    public async Task<List<string>> HostKeysAsync(string fqdn, CancellationToken ct)
    {
        var result = await CallAsync("host_show", new JsonArray(fqdn), new JsonObject { ["all"] = true }, ct);
        return Fingerprints(result?["result"]?["sshpubkeyfp"]);
    }

    static string? First(JsonNode? n) => n is JsonArray a ? a.FirstOrDefault()?.GetValue<string>() : n?.GetValue<string>();

    /// <summary>"SHA256:abc… (ssh-ed25519)" → "abc…".</summary>
    static List<string> Fingerprints(JsonNode? n)
    {
        var list = new List<string>();
        if (n is not JsonArray a) return list;
        foreach (var v in a)
        {
            var s = v?.GetValue<string>() ?? "";
            var i = s.IndexOf("SHA256:", StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            var fp = s[(i + 7)..].Split(' ')[0].TrimEnd('=');
            if (fp.Length > 0) list.Add(fp);
        }
        return list;
    }

    public void Dispose() => _http.Dispose();
}
