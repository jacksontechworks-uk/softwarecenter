using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Security;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

/// <summary>
/// The management server (runs inside the "SoftwareCentreServer" Windows service). HTTPS via Kestrel.
///  /api/info, /api/branding*      — anonymous
///  /api/agent/*                   — agent bearer token ("{agentId}:{token}")
///  /api/admin/*                   — admin key (ServerData\admin.key, readable by Administrators only)
/// </summary>
public sealed class ServerHost : IAsyncDisposable
{
    WebApplication? _app;
    public ServerStore Store { get; } = new();
    public X509Certificate2? Certificate { get; private set; }
    public string Thumbprint { get; private set; } = "";
    public VulnerabilityScanner? Scanner { get; private set; }
    public Repository.LocalRepository? Repo { get; private set; }
    public Repository.UpdateCache? Cache { get; private set; }
    CancellationTokenSource? _scanCts;
    readonly Dictionary<string, (int fails, DateTimeOffset since)> _joinFailures = new();
    string _selfSha = "";
    int _port;
    string? _bind;
    readonly CancellationTokenSource _stop = new();

    public static string AdminKeyPath => Path.Combine(AppPaths.ServerData, "admin.key");
    public static string ConfigPath => Path.Combine(AppPaths.ServerData, "server.json");

    public static ServerConfig LoadConfig() => Json.ReadFile<ServerConfig>(ConfigPath) ?? new ServerConfig();

    public async Task StartAsync(CancellationToken ct = default)
    {
        SelfDeploy.LockDownDirectory(AppPaths.ServerData);
        var config = LoadConfig();
        if (!File.Exists(ConfigPath)) Json.WriteFile(ConfigPath, config);

        if (!File.Exists(AdminKeyPath)) File.WriteAllText(AdminKeyPath, ServerStore.NewSecret());
        var adminKey = File.ReadAllText(AdminKeyPath).Trim();

        Certificate = ServerCertificate.LoadOrCreate();
        Thumbprint = ServerCertificate.Thumbprint(Certificate);
        File.WriteAllText(ServerCertificate.ThumbprintPath, Thumbprint);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppPaths.ServerData });
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = Json.Options.PropertyNamingPolicy;
            foreach (var c in Json.Options.Converters) o.SerializerOptions.Converters.Add(c);
        });
        _port = config.Port;
        _bind = System.Net.IPAddress.TryParse(config.BindAddress, out var bindIp) && SystemInfo.IPv4Addresses().Contains(config.BindAddress!) ? config.BindAddress : null;
        if (config.BindAddress != null && _bind == null)
            AuditLog.Warn("Server", $"The configured network interface {config.BindAddress} is not available; listening on all interfaces instead.");
        var extraPort = config.PreviousPortActive && PortFree(config.PreviousPort!.Value) ? config.PreviousPort : null;
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = 20 * 1024 * 1024;
            void Https(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions l)
            {
                l.Protocols = HttpProtocols.Http1AndHttp2;
                l.UseHttps(Certificate);
            }
            foreach (var port in new[] { (int?)config.Port, extraPort }.Where(p => p != null).Select(p => p!.Value))
            {
                if (_bind == null) k.ListenAnyIP(port, Https);
                else
                {
                    // One interface for agents, plus loopback so the console on this server keeps working.
                    k.Listen(System.Net.IPAddress.Parse(_bind), port, Https);
                    k.Listen(System.Net.IPAddress.Loopback, port, Https);
                }
            }
        });

        try { _selfSha = Updates.AppUpdater.Sha256(AppPaths.ExePath); } catch { }
        Scanner = new VulnerabilityScanner(AppPaths.ServerData, () => Store.NvdApiKey);
        _ = Task.Run(() => DailyScanLoopAsync(_stop.Token));
        Repo = new Repository.LocalRepository(() => Store.RepositorySettings, Store.RepositoryTargets);
        _ = Task.Run(() => Repo.RunPeriodicAsync(_stop.Token));
        Cache = new Repository.UpdateCache(() => Store.UpdateCacheSettings, Store.UpdateTargets);
        _ = Task.Run(() => Cache.RunPeriodicAsync(_stop.Token));
        Store.WritePolicyFiles();
        _ = Task.Run(() => Util.TrayLauncher.RunAsync(_stop.Token));

        var app = builder.Build();
        Map(app, adminKey);
        _app = app;
        await app.StartAsync(ct);
        AuditLog.Success("Server", $"Management server listening on https://{Environment.MachineName}:{config.Port}{(_bind != null ? $" (interface {_bind})" : " (all interfaces)")}{(extraPort != null ? $", and on the previous port {extraPort} until {config.PreviousPortUntil:dd MMM} so agents can move over" : "")} (thumbprint {ServerCertificate.Format(Thumbprint)}).");
    }

    async Task DailyScanLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(10), ct);
            while (!ct.IsCancellationRequested)
            {
                var last = Scanner!.Report.ScannedAt;
                if (last == null || DateTimeOffset.Now - last.Value > TimeSpan.FromHours(24))
                {
                    var inv = Store.AllInventory();
                    if (inv.Count > 0) await Scanner.ScanAsync(inv, ct);
                }
                await Task.Delay(TimeSpan.FromHours(1), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    ServerInfo Info() => new()
    {
        ServerName = Environment.MachineName,
        ProductName = Branding.Current.ProductName,
        Version = SystemInfo.AppVersion,
        Thumbprint = Thumbprint,
        ServerTime = DateTimeOffset.Now,
    };

    static string _brandingStamp = "";

    static BrandingInfo BrandingInfo()
    {
        // Pick up logo/icon changes saved from the console without needing a restart.
        var stamp = Branding.Stamp();
        if (stamp != _brandingStamp) { _brandingStamp = stamp; Branding.Reload(); }
        var b = Branding.Current;
        return new BrandingInfo
        {
            ProductName = b.ProductName, ShortName = b.ShortName, CompanyName = b.CompanyName, AccentColor = b.AccentColor,
            LogoSha256 = Branding.Sha256(b.ResolvedLogoPath), IconSha256 = Branding.Sha256(b.ResolvedIconPath), IconsOnly = true,
        };
    }

    static bool PortFree(int port)
    {
        try
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch { return false; }
    }

    /// <summary>Addresses agents can use: host name, FQDN and IP addresses with the current port.</summary>
    public List<string> Endpoints()
    {
        var hosts = new List<string> { Environment.MachineName };
        var fqdn = SystemInfo.Domain is { Length: > 0 } d && !d.Equals("WORKGROUP", StringComparison.OrdinalIgnoreCase) ? $"{Environment.MachineName}.{d}" : null;
        if (fqdn != null) hosts.Add(fqdn);
        hosts.AddRange(_bind != null ? new[] { _bind } : SystemInfo.IPv4Addresses().Where(a => !a.StartsWith("169.254.")));
        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).Select(h => $"https://{h.ToLowerInvariant()}:{_port}").ToList();
    }

    public string PreferredUrl => $"https://{Environment.MachineName.ToLowerInvariant()}:{_port}";

    public ServerNetworkSettings NetworkSettings()
    {
        var cfg = LoadConfig();
        return new ServerNetworkSettings
        {
            Port = cfg.Port,
            BindAddress = cfg.BindAddress,
            Interfaces = SystemInfo.IPv4Interfaces().Select(i => new NetworkInterfaceInfo { Name = i.Name, Address = i.Address, Description = i.Description }).ToList(),
            Thumbprint = Thumbprint,
            PreferredUrl = $"https://{Environment.MachineName.ToLowerInvariant()}:{cfg.Port}",
            Endpoints = Endpoints(),
            PreviousPort = cfg.PreviousPortActive ? cfg.PreviousPort : null,
            PreviousPortUntil = cfg.PreviousPortActive ? cfg.PreviousPortUntil : null,
            RestartRequired = cfg.Port != _port || !string.Equals(cfg.BindAddress ?? "", _bind ?? "", StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// Saves new port / interface settings and updates the firewall. The certificate (the server's identity) does not
    /// change, so agents keep trusting the server: they are told the new address at check-in, and the old port stays
    /// open for 14 days for agents that are offline in the meantime. Takes effect when the service restarts.
    /// </summary>
    public async Task<string?> SaveNetworkSettingsAsync(ServerNetworkSettings req, string by)
    {
        if (req.Port is < 1 or > 65535) return "Enter a port between 1 and 65535.";
        var bind = string.IsNullOrWhiteSpace(req.BindAddress) ? null : req.BindAddress.Trim();
        if (bind != null && !SystemInfo.IPv4Addresses().Contains(bind)) return $"{bind} is not an address of this server.";
        var cfg = LoadConfig();
        if (req.Port != cfg.Port && req.Port != _port && !PortFree(req.Port)) return $"TCP port {req.Port} is already in use on this server.";
        if (cfg.Port != req.Port)
        {
            cfg.PreviousPort = cfg.Port;
            cfg.PreviousPortUntil = DateTimeOffset.Now.AddDays(14);
        }
        cfg.Port = req.Port;
        cfg.BindAddress = bind;
        Json.WriteFile(ConfigPath, cfg);

        var ports = cfg.PreviousPortActive ? $"{cfg.Port},{cfg.PreviousPort}" : cfg.Port.ToString();
        await ServiceControl.RemoveFirewallRuleAsync(ServerRoleInstaller.FirewallRuleName);
        await ServiceControl.AddFirewallRuleAsync(ServerRoleInstaller.FirewallRuleName, ports);
        AuditLog.Warn("Server", $"Network settings changed by {by}: port {cfg.Port}, {(bind == null ? "all interfaces" : "interface " + bind)}. Firewall updated (TCP {ports}). Agents are moved over automatically; the server identity (certificate {ServerCertificate.Format(Thumbprint)}) is unchanged.");
        return null;
    }

    static byte[]? DefaultLogo()
    {
        try
        {
            using var s = System.Reflection.Assembly.GetEntryAssembly()?.GetManifestResourceStream("SoftwareCentre.Default.logo.png");
            if (s == null) return null;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    static IResult Image(string? path, bool icon)
    {
        if (path != null && File.Exists(path)) return Results.File(File.ReadAllBytes(path), "image/png");
        if (icon && Branding.Current.ResolvedLogoPath is { } logo) return Results.File(File.ReadAllBytes(logo), "image/png");
        return DefaultLogo() is { } d ? Results.File(d, "image/png") : Results.NotFound();
    }

    string LandingPage()
    {
        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        return $$"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{E(Branding.Product)}} — management server</title>
        <link rel="icon" type="image/png" href="/branding/icon.png">
        <style>
          :root { color-scheme: light dark; }
          body { margin:0; font-family: "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif; background:#F4F6FA; color:#1B1F27; display:flex; min-height:100vh; align-items:center; justify-content:center; }
          .card { background:#fff; border:1px solid #E3E7EE; border-radius:14px; padding:34px 38px; max-width:520px; width:calc(100% - 40px); box-shadow:0 8px 28px rgba(17,24,39,.08); }
          .head { display:flex; gap:16px; align-items:center; }
          .tile { width:64px; height:64px; border-radius:14px; background:#fff; border:1px solid #E3E7EE; display:flex; align-items:center; justify-content:center; }
          .tile img { width:52px; height:52px; object-fit:contain; }
          h1 { font-size:22px; margin:0; } .sub { color:#5B6475; margin-top:2px; }
          .ok { margin-top:22px; padding:12px 14px; border-radius:9px; background:#E7F5E7; color:#0E7A0D; font-weight:600; display:flex; gap:10px; align-items:center; }
          .dot { width:10px; height:10px; border-radius:50%; background:#0E7A0D; }
          dl { display:grid; grid-template-columns:150px 1fr; gap:8px 12px; margin:22px 0 0; font-size:14px; }
          dt { color:#5B6475; } dd { margin:0; font-family:Consolas,monospace; word-break:break-all; }
          .icons { display:flex; gap:14px; align-items:flex-end; margin-top:22px; color:#8A93A3; font-size:12px; }
          .icons div { text-align:center; } .icons img { display:block; margin:0 auto 6px; }
          p.note { color:#8A93A3; font-size:12.5px; margin:22px 0 0; line-height:1.5; }
          @media (prefers-color-scheme: dark) {
            body { background:#0F141B; color:#E6E9EF; } .card { background:#171D26; border-color:#2A3341; }
            .sub, dt { color:#A6AFBD; } .ok { background:#14301F; color:#4ADE80; } .dot { background:#4ADE80; }
          }
        </style></head>
        <body><div class="card">
          <div class="head"><div class="tile"><img src="/branding/logo.png" alt=""></div>
            <div><h1>{{E(Branding.Product)}}</h1><div class="sub">Management server</div></div></div>
          <div class="ok"><span class="dot"></span>This server is running and reachable on this port.</div>
          <dl>
            <dt>Server</dt><dd>{{E(Environment.MachineName)}}</dd>
            <dt>Port</dt><dd>{{_port}}</dd>
            <dt>Certificate fingerprint</dt><dd>{{E(ServerCertificate.Format(Thumbprint))}}</dd>
          </dl>
          <div class="icons">
            <div><img src="/branding/icon.png" width="48" height="48" alt="">App icon</div>
            <div><img src="/branding/icon.png" width="32" height="32" alt="">Taskbar</div>
            <div><img src="/branding/icon.png" width="16" height="16" alt="">Tray</div>
            <div><img src="/branding/logo.png" width="48" height="48" alt="">Logo</div>
          </div>
          <p class="note">Software Centre agents connect to this address over HTTPS and check the certificate fingerprint above.
          Your browser warns about the certificate because it is the server's own certificate, not one from a public authority.
          There is nothing else to do on this page.</p>
        </div></body></html>
        """;
    }

    void Map(WebApplication app, string adminKey)
    {
        var s = Store;

        // Landing page so an administrator can check the server is reachable on this port from a browser.
        app.MapGet("/", () => Results.Content(LandingPage(), "text/html; charset=utf-8"));
        app.MapGet("/branding/logo.png", () => Image(Branding.Current.ResolvedLogoPath, icon: false));
        app.MapGet("/branding/icon.png", () => Image(Branding.Current.ResolvedIconPath, icon: true));
        app.MapGet("/favicon.ico", () => Image(Branding.Current.ResolvedIconPath, icon: true));
        app.MapGet("/api/branding/icon", () => Branding.Current.ResolvedIconPath is { } p ? Results.File(File.ReadAllBytes(p), "image/png") : Results.NotFound());
        app.MapGet("/api/info", () => Results.Ok(Info()));
        app.MapGet("/api/branding", () => Results.Ok(BrandingInfo()));
        app.MapGet("/api/branding/logo", () =>
        {
            var p = Branding.Current.ResolvedLogoPath;
            return p != null && File.Exists(p) ? Results.File(File.ReadAllBytes(p), "image/png") : Results.NotFound();
        });

        // ---------------- agent ----------------
        bool Throttled(HttpContext ctx)
        {
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            lock (_joinFailures)
                return _joinFailures.TryGetValue(ip, out var f) && f.fails >= 10 && DateTimeOffset.Now - f.since < TimeSpan.FromMinutes(15);
        }
        void Failed(HttpContext ctx)
        {
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            lock (_joinFailures)
            {
                var f = _joinFailures.GetValueOrDefault(ip);
                _joinFailures[ip] = DateTimeOffset.Now - f.since > TimeSpan.FromMinutes(15) ? (1, DateTimeOffset.Now) : (f.fails + 1, f.since == default ? DateTimeOffset.Now : f.since);
            }
        }

        app.MapPost("/api/agent/register", (HttpContext ctx, RegisterRequest req) =>
        {
            if (Throttled(ctx)) return Results.StatusCode(429);
            var resp = s.Register(req);
            if (resp.Refused)
            {
                Failed(ctx);
                return Results.Json(resp, statusCode: 403);
            }
            return Results.Ok(resp);
        });

        app.MapPost("/api/join/verify", (HttpContext ctx, JoinVerifyRequest req) =>
        {
            if (Throttled(ctx)) return Results.StatusCode(429);
            if (string.IsNullOrWhiteSpace(req.Nonce) || req.Nonce.Length > 128) return Results.BadRequest();
            return Results.Ok(new JoinVerifyResponse { Proof = s.JoinProof(req.Nonce, Thumbprint), ServerName = Environment.MachineName });
        });

        // Installer downloads for agents installing from the local repository (winget fetches these directly;
        // integrity is enforced by the SHA-256 in the manifest the agent received over the pinned connection).
        app.MapGet("/repo/files/{id}/{version}/{file}", (string id, string version, string file) =>
        {
            var path = Repo!.ResolveFile(id, version, file);
            return path == null ? Results.NotFound() : Results.File(path, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: true);
        });
        // Update cache: winget installers are fetched by winget from these URLs (the manifest, with SHA-256, reaches the
        // agent over the authenticated, pinned API); Chocolatey packages are fetched by the agent itself.
        app.MapGet("/cache/files/{source}/{id}/{version}/{file}", (string source, string id, string version, string file) =>
        {
            var path = Cache!.ResolveFile(source, id, version, file);
            return path == null ? Results.NotFound() : Results.File(path, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: true);
        });
        app.MapGet("/api/cache/index", (HttpRequest http) => Agent(http, _ => Results.Ok(Store.UpdateCacheSettings.Enabled ? Cache!.Index() : new List<CacheIndexEntry>())));
        app.MapGet("/api/cache/manifest/{id}/{version}", (HttpRequest http, string id, string version) => Agent(http, _ => Cache!.Manifest(id, version) is { } m ? Results.Ok(m) : Results.NotFound()));
        app.MapGet("/api/cache/nupkg/{id}/{version}", (HttpRequest http, string id, string version) => Agent(http, _ =>
            Cache!.ChocoPackage(id, version) is { } p ? Results.File(p, "application/octet-stream", Path.GetFileName(p)) : Results.NotFound()));
        app.MapGet("/api/repo/index", (HttpRequest http) => Agent(http, _ => Results.Ok(Repo!.Index())));
        app.MapGet("/api/repo/manifest/{id}", (HttpRequest http, string id) => Agent(http, _ => Repo!.Manifest(id) is { } m ? Results.Ok(m) : Results.NotFound()));

        app.MapPost("/api/agent/checkin", (HttpRequest http, CheckInRequest req) =>
            Agent(http, c =>
            {
                var resp = s.CheckIn(c, req, BrandingInfo());
                var policy = Json.Deserialize<AgentPolicy>(Json.Serialize(resp.Policy))!;
                policy.UseUpdateCache = Store.UpdateCacheSettings.Enabled;
                resp.Policy = policy;
                resp.PreferredUrl = PreferredUrl;
                resp.Endpoints = Endpoints();
                if (_selfSha.Length > 0) resp.AgentUpdate = new AgentUpdateInfo { Version = SystemInfo.AppVersion, Sha256 = _selfSha };
                return Results.Ok(resp);
            }, allowPending: true));

        app.MapGet("/api/agent/binary", (HttpRequest http) =>
            Agent(http, _ => Results.File(AppPaths.ExePath, "application/octet-stream", AppPaths.ExeName)));

        app.MapPost("/api/agent/results", (HttpRequest http, ResultReport req) =>
            Agent(http, c => { s.ReportResults(c, req); return Results.Ok(); }));

        app.MapPost("/api/agent/verify", (HttpRequest http, PolicyVerifyReport req) =>
            Agent(http, c => { s.ReportVerification(c, req); return Results.Ok(); }));

        app.MapPost("/api/agent/inventory", (HttpRequest http, InventoryReport req) =>
            Agent(http, c => { s.ReportInventory(c, req); return Results.Ok(); }));

        app.MapPost("/api/agent/request", (HttpRequest http, SelfServiceRequest req) =>
            Agent(http, c => Results.Ok(s.SelfService(c, req)), allowPending: true));

        IResult Agent(HttpRequest http, Func<ClientRecord, IResult> f, bool allowPending = false)
        {
            var c = s.Authenticate(http.Headers.Authorization.ToString());
            if (c == null) return Results.Unauthorized();
            if (c.Status == ClientStatus.Rejected) return Results.StatusCode(403);
            if (!allowPending && c.Status != ClientStatus.Approved) return Results.StatusCode(403);
            return f(c);
        }

        // ---------------- admin ----------------
        bool IsAdmin(HttpRequest http)
        {
            var h = http.Headers["X-Admin-Key"].ToString();
            return h.Length > 0 && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(h), System.Text.Encoding.UTF8.GetBytes(adminKey));
        }
        string By(HttpRequest http) => http.Headers["X-Admin-User"].ToString() is { Length: > 0 } u ? u : "console";
        IResult Admin(HttpRequest http, Func<IResult> f) => IsAdmin(http) ? f() : Results.Unauthorized();
        IResult OkOr404(bool ok) => ok ? Results.Ok() : Results.NotFound();

        app.MapGet("/api/admin/network", (HttpRequest h) => Admin(h, () => Results.Ok(NetworkSettings())));
        app.MapPut("/api/admin/network", async (HttpRequest h, ServerNetworkSettings r) =>
        {
            if (!IsAdmin(h)) return Results.Unauthorized();
            var error = await SaveNetworkSettingsAsync(r, By(h));
            return error == null ? Results.Ok(NetworkSettings()) : Results.BadRequest(error);
        });
        app.MapGet("/api/admin/snapshot", (HttpRequest h) => Admin(h, () =>
        {
            var snap = s.Snapshot(Info());
            snap.Cache = Cache!.Status();
            var repo = Repo!.Status();
            snap.RepositoryEnabled = repo.Settings.Enabled;
            snap.RepositoryBytes = repo.TotalBytes;
            return Results.Ok(snap);
        }));
        app.MapGet("/api/admin/cache", (HttpRequest h) => Admin(h, () => Results.Ok(Cache!.Status())));
        app.MapPut("/api/admin/cache/settings", (HttpRequest h, Repository.UpdateCacheSettings r) => Admin(h, () => { s.SetUpdateCacheSettings(r, By(h)); return Results.Ok(Cache!.Status()); }));
        app.MapPost("/api/admin/cache/scan", (HttpRequest h) => Admin(h, () =>
        {
            AuditLog.Info("Updates", $"Update scan started by {By(h)}.");
            return Cache!.StartScan() ? Results.Ok() : Results.Conflict("A scan is already running.");
        }));
        app.MapPost("/api/admin/cache/stop", (HttpRequest h) => Admin(h, () => { Cache!.Stop(); return Results.Ok(); }));
        app.MapPost("/api/admin/cache/clean", (HttpRequest h) => Admin(h, () =>
        {
            if (!Store.UpdateCacheSettings.Enabled) return Results.BadRequest("The update cache is off.");
            Cache!.Cleanup(log: true);
            AuditLog.Info("Updates", $"Update cache clean-up run by {By(h)}.");
            return Results.Ok(Cache.Status());
        }));
        app.MapPost("/api/admin/cache/clear", (HttpRequest h) => Admin(h, () => { Cache!.Clear(); return Results.Ok(Cache.Status()); }));
        app.MapPost("/api/admin/policies/{id}/rollback", async (HttpRequest h, string id, RollbackRequest r) =>
        {
            if (!IsAdmin(h)) return Results.Unauthorized();
            var key = r.Key.ToLowerInvariant();
            var cached = Cache!.Versions(key).Contains(r.Version);
            // Cache the older version first if the cache is on and doesn't have it yet, so agents get it from here.
            if (!cached && Store.UpdateCacheSettings.Enabled)
            {
                var item = Store.UpdateTargets().FirstOrDefault(t => t.Key == key);
                if (item != null && (item.Source == Packages.PackageSource.Winget || Store.UpdateCacheSettings.IncludeChocolatey))
                    cached = await Cache.DownloadAsync(item.Source, item.Id, item.DisplayName, r.Version, _stop.Token) != null;
            }
            var result = s.Rollback(id, r, cached, By(h));
            return result == null ? Results.NotFound() : Results.Ok(result);
        });
        app.MapPost("/api/admin/clients/{id}/approve", (HttpRequest h, string id) => Admin(h, () => OkOr404(s.ApproveClient(id, By(h)))));
        app.MapPost("/api/admin/clients/{id}/reject", (HttpRequest h, string id) => Admin(h, () => OkOr404(s.RejectClient(id, By(h)))));
        app.MapDelete("/api/admin/clients/{id}", (HttpRequest h, string id) => Admin(h, () => OkOr404(s.DeleteClient(id, By(h)))));
        app.MapPost("/api/admin/clients", (HttpRequest h, PreStageRequest r) => Admin(h, () => Results.Ok(s.PreStage(r, By(h)))));
        app.MapPut("/api/admin/clients/{id}/assignments", (HttpRequest h, string id, AssignmentUpdate u) => Admin(h, () => OkOr404(s.SetAssignments(id, u, By(h)))));
        app.MapPost("/api/admin/clients/{id}/actions", (HttpRequest h, string id, AgentAction a) => Admin(h, () => OkOr404(s.QueueAction(id, a, By(h)))));
        app.MapPut("/api/admin/policies", (HttpRequest h, PolicyTreeUpdate u) => Admin(h, () =>
        {
            var error = s.ApplyPolicyTree(u, By(h));
            return error == null ? Results.Ok() : Results.BadRequest(error);
        }));
        app.MapPost("/api/admin/clients/{id}/replace", (HttpRequest h, string id, ReplaceClientRequest r) => Admin(h, () => OkOr404(s.ReplaceClient(id, r, By(h)))));
        app.MapGet("/api/admin/vulnerabilities", (HttpRequest h) => Admin(h, () => Results.Ok(Scanner!.Report)));
        app.MapPost("/api/admin/vulnerabilities/scan", (HttpRequest h) => Admin(h, () =>
        {
            if (!Scanner!.Report.Running)
            {
                AuditLog.Info("Vulnerabilities", $"Vulnerability scan started by {By(h)}.");
                _scanCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var token = _scanCts.Token;
                _ = Task.Run(() => Scanner.ScanAsync(s.AllInventory(), token));
            }
            return Results.Ok();
        }));
        app.MapGet("/api/admin/policies/export", (HttpRequest h) => Admin(h, () => Results.Ok(s.BuildPolicyFiles())));
        app.MapPost("/api/admin/policies/import", (HttpRequest h, List<PolicyFile> files) => Admin(h, () => Results.Ok(s.ImportPolicies(files, By(h)))));
        app.MapGet("/api/admin/policies/updates", (HttpRequest h) => Admin(h, () => Results.Ok(s.PendingPolicyUpdates())));
        app.MapPost("/api/admin/policies/updates/deploy", (HttpRequest h, DeployUpdatesRequest r) => Admin(h, () => Results.Ok(s.DeployPolicyUpdates(r, By(h)))));
        app.MapPost("/api/admin/policies/verify", (HttpRequest h) => Admin(h, () => Results.Ok(s.QueueVerification(null))));
        app.MapPost("/api/admin/clients/{id}/verify", (HttpRequest h, string id) => Admin(h, () => Results.Ok(s.QueueVerification(id))));
        app.MapPost("/api/admin/clients/{id}/manage", (HttpRequest h, string id, ManageRequest r) => Admin(h, () => OkOr404(s.RequestManage(id, r.Item, By(h)))));
        app.MapPut("/api/admin/join-key", (HttpRequest h, JoinKeyRequest r) => Admin(h, () => { s.SetJoinKey(r.Key, By(h)); return Results.Ok(); }));
        app.MapPost("/api/admin/vulnerabilities/stop", (HttpRequest h) => Admin(h, () => { _scanCts?.Cancel(); AuditLog.Warn("Vulnerabilities", $"Scan stopped by {By(h)}."); return Results.Ok(); }));
        app.MapPost("/api/admin/join-key/regenerate", (HttpRequest h) => Admin(h, () => Results.Ok(new JoinVerifyResponse { Proof = s.RegenerateJoinKey(By(h)) })));
        app.MapGet("/api/admin/repo", (HttpRequest h) => Admin(h, () => Results.Ok(Repo!.Status())));
        app.MapPut("/api/admin/repo/settings", (HttpRequest h, Repository.RepositorySettings r) => Admin(h, () => { s.SetRepositorySettings(r, By(h)); return Results.Ok(); }));
        app.MapPost("/api/admin/repo/estimate", (HttpRequest h) => Admin(h, () => Repo!.StartEstimate() ? Results.Ok() : Results.Conflict("A repository job is already running.")));
        app.MapPost("/api/admin/repo/sync", (HttpRequest h) => Admin(h, () => Repo!.StartSync() ? Results.Ok() : Results.Conflict("A repository job is already running.")));
        app.MapPost("/api/admin/repo/stop", (HttpRequest h) => Admin(h, () => { Repo!.Stop(); return Results.Ok(); }));
        app.MapPost("/api/admin/repo/clear", (HttpRequest h) => Admin(h, () => { Repo!.Clear(); return Results.Ok(); }));
        app.MapPut("/api/admin/nvd-key", (HttpRequest h, NvdKeyRequest r) => Admin(h, () => { s.SetNvdApiKey(r.ApiKey, By(h)); return Results.Ok(); }));
        app.MapPost("/api/admin/reviews/{id}/approve", (HttpRequest h, string id, ApproveReviewRequest r) => Admin(h, () => OkOr404(s.ApproveReview(id, r, By(h)))));
        app.MapPost("/api/admin/reviews/{id}/reject", (HttpRequest h, string id, bool? uninstall, RejectRequest r) => Admin(h, () => OkOr404(s.RejectReview(id, r, uninstall == true, By(h)))));
        app.MapPut("/api/admin/policy", (HttpRequest h, AgentPolicy p) => Admin(h, () => { s.SetPolicy(p, By(h)); return Results.Ok(); }));
        app.MapPost("/api/admin/enrolment-tokens", (HttpRequest h, EnrolmentTokenRequest r) => Admin(h, () => Results.Ok(s.CreateEnrolmentToken(r, By(h)))));
        app.MapPost("/api/admin/branding/reload", (HttpRequest h) => Admin(h, () => { Branding.Reload(); return Results.Ok(BrandingInfo()); }));
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_app != null)
        {
            try { await _app.StopAsync(); } catch { }
            await _app.DisposeAsync();
        }
    }
}
