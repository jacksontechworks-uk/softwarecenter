using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using SoftwareCentre.Core.Repository;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Linux;

/// <summary>
/// Caching HTTP proxy for apt on Linux computers (like apt-cacher-ng): packages (.deb, and by-hash index files, which
/// never change) are kept in %ProgramData%\SoftwareCentre\Updates\linux after the first download and served from there
/// to every other computer. Other files pass straight through. Packages keep their distro signatures, which apt checks
/// as usual, so the server can't alter what gets installed. Only added Linux computers may use it.
/// </summary>
public sealed class AptCacheProxy
{
    readonly Func<IReadOnlyCollection<string>> _addresses;
    readonly Func<UpdateCacheSettings> _settings;
    HashSet<IPAddress> _allowed = new();
    DateTimeOffset _allowedAt;
    static readonly HttpClient Upstream = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None, AllowAutoRedirect = true })
    { Timeout = TimeSpan.FromMinutes(30) };
    static readonly Regex Cacheable = new(@"(\.u?deb|\.ddeb|\.rpm)$|/by-hash/", RegexOptions.IgnoreCase);

    public static string Root => Path.Combine(UpdateCache.Root, "linux");

    public AptCacheProxy(Func<IReadOnlyCollection<string>> addresses, Func<UpdateCacheSettings> settings)
    {
        _addresses = addresses;
        _settings = settings;
    }

    async Task<bool> AllowedAsync(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (DateTimeOffset.Now - _allowedAt > TimeSpan.FromMinutes(5) || !_allowed.Contains(ip))
        {
            var set = new HashSet<IPAddress>();
            foreach (var a in _addresses())
            {
                if (IPAddress.TryParse(a, out var direct)) { set.Add(direct); continue; }
                try { foreach (var r in await Dns.GetHostAddressesAsync(a)) set.Add(r.IsIPv4MappedToIPv6 ? r.MapToIPv4() : r); } catch { }
            }
            _allowed = set;
            _allowedAt = DateTimeOffset.Now;
        }
        return _allowed.Contains(ip);
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method))
        {
            ctx.Response.StatusCode = 405;   // no CONNECT: HTTPS sources go direct
            return;
        }
        if (!await AllowedAsync(ctx.Connection.RemoteIpAddress))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsync("This package cache only serves Linux computers added to Software Centre.");
            return;
        }
        var raw = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        Uri? url = raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(raw, UriKind.Absolute, out var u) ? u
            : req.Host.HasValue ? new Uri($"http://{req.Host.Value}{req.Path}{req.QueryString}") : null;
        if (url == null || url.Scheme != "http")
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        var cacheable = Cacheable.IsMatch(url.AbsolutePath);
        var file = cacheable ? CachePath(url) : null;
        if (file != null && File.Exists(file))
        {
            try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch { }
            await SendFileAsync(ctx, file);
            return;
        }

        using var upstream = new HttpRequestMessage(HttpMethods.IsHead(req.Method) ? HttpMethod.Head : HttpMethod.Get, url);
        foreach (var h in new[] { "If-Modified-Since", "If-None-Match", "Range", "Accept" })
            if (req.Headers.TryGetValue(h, out var v) && !(cacheable && h == "Range")) upstream.Headers.TryAddWithoutValidation(h, v.ToArray());
        using var resp = await Upstream.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        ctx.Response.StatusCode = (int)resp.StatusCode;
        foreach (var h in resp.Content.Headers) if (h.Key is "Content-Type" or "Last-Modified" or "Content-Length" or "Content-Range") ctx.Response.Headers[h.Key] = h.Value.ToArray();
        foreach (var h in resp.Headers) if (h.Key is "ETag" or "Accept-Ranges") ctx.Response.Headers[h.Key] = h.Value.ToArray();
        if (HttpMethods.IsHead(req.Method)) return;

        if (file != null && resp.StatusCode == HttpStatusCode.OK)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await using (var fs = File.Create(tmp))
                await using (var body = await resp.Content.ReadAsStreamAsync(ctx.RequestAborted))
                {
                    var buffer = new byte[81920];
                    int n;
                    while ((n = await body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
                        await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
                    }
                }
                File.Move(tmp, file, true);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
            return;
        }
        await (await resp.Content.ReadAsStreamAsync(ctx.RequestAborted)).CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    static async Task SendFileAsync(HttpContext ctx, string file)
    {
        var info = new FileInfo(file);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = file.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase) ? "application/x-rpm" : "application/octet-stream";
        ctx.Response.ContentLength = info.Length;
        ctx.Response.Headers["X-Software-Centre-Cache"] = "HIT";
        if (!HttpMethods.IsHead(ctx.Request.Method)) await ctx.Response.SendFileAsync(file, ctx.RequestAborted);
    }

    static string CachePath(Uri url)
    {
        static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '_' : c));
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => Safe(Uri.UnescapeDataString(p))).Where(p => p is not ("." or "..")).ToArray();
        return Path.Combine(new[] { Root, Safe(url.Host) }.Concat(parts).ToArray());
    }

    /// <summary>Removes files unused for the cache's age limit, then the least recently used ones over the size limit.</summary>
    public void Cleanup()
    {
        var s = _settings();
        if (!Directory.Exists(Root)) return;
        try
        {
            var files = new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.LastWriteTimeUtc).ToList();
            var removed = 0;
            if (s.MaxAgeDays > 0)
                foreach (var f in files.Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(s.MaxAgeDays)).ToList())
                {
                    try { f.Delete(); files.Remove(f); removed++; } catch { }
                }
            var quota = (long)Math.Max(1, s.QuotaGb) * 1024 * 1024 * 1024;
            var total = UpdateCache.FolderBytes();
            foreach (var f in files)
            {
                if (total <= quota) break;
                try { total -= f.Length; f.Delete(); removed++; } catch { }
            }
            if (removed > 0) AuditLog.Info("Linux", $"Linux package cache clean-up removed {removed} file(s).");
        }
        catch { }
    }
}
