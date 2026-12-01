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
    CancellationTokenSource? _scanCts;
    readonly Dictionary<string, (int fails, DateTimeOffset since)> _joinFailures = new();
    string _selfSha = "";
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
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = 20 * 1024 * 1024;
            k.ListenAnyIP(config.Port, l =>
            {
                l.Protocols = HttpProtocols.Http1AndHttp2;
                l.UseHttps(Certificate);
            });
        });

        try { _selfSha = Updates.AppUpdater.Sha256(AppPaths.ExePath); } catch { }
        Scanner = new VulnerabilityScanner(AppPaths.ServerData, () => Store.NvdApiKey);
        _ = Task.Run(() => DailyScanLoopAsync(_stop.Token));
        Repo = new Repository.LocalRepository(() => Store.RepositorySettings, Store.RepositoryTargets);
        _ = Task.Run(() => Repo.RunPeriodicAsync(_stop.Token));
        Store.WritePolicyFiles();
        _ = Task.Run(() => Util.TrayLauncher.RunAsync(_stop.Token));

        var app = builder.Build();
        Map(app, adminKey);
        _app = app;
        await app.StartAsync(ct);
        AuditLog.Success("Server", $"Management server listening on https://{Environment.MachineName}:{config.Port} (thumbprint {ServerCertificate.Format(Thumbprint)}).");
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

    static BrandingInfo BrandingInfo()
    {
        var b = Branding.Current;
        string? sha = null;
        if (b.ResolvedLogoPath != null && File.Exists(b.ResolvedLogoPath))
            sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(b.ResolvedLogoPath)));
        return new BrandingInfo
        {
            ProductName = b.ProductName, ShortName = b.ShortName, CompanyName = b.CompanyName, AccentColor = b.AccentColor,
            SupportUrl = b.SupportUrl, SupportEmail = b.SupportEmail, LogoSha256 = sha,
        };
    }

    void Map(WebApplication app, string adminKey)
    {
        var s = Store;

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
        app.MapGet("/api/repo/index", (HttpRequest http) => Agent(http, _ => Results.Ok(Repo!.Index())));
        app.MapGet("/api/repo/manifest/{id}", (HttpRequest http, string id) => Agent(http, _ => Repo!.Manifest(id) is { } m ? Results.Ok(m) : Results.NotFound()));

        app.MapPost("/api/agent/checkin", (HttpRequest http, CheckInRequest req) =>
            Agent(http, c =>
            {
                var resp = s.CheckIn(c, req, BrandingInfo());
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

        app.MapGet("/api/admin/snapshot", (HttpRequest h) => Admin(h, () => Results.Ok(s.Snapshot(Info()))));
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
