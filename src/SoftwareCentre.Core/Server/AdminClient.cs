using System.Net.Http.Json;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

/// <summary>Used by the console (UI) on the server machine to talk to the local server service.</summary>
public sealed class AdminClient : IDisposable
{
    readonly HttpClient _http;

    AdminClient(HttpClient http) => _http = http;

    public static bool KeyReadable
    {
        get
        {
            try { File.ReadAllText(ServerHost.AdminKeyPath); return true; } catch { return false; }
        }
    }

    public static AdminClient? TryCreate()
    {
        try
        {
            var key = File.ReadAllText(ServerHost.AdminKeyPath).Trim();
            var thumb = File.ReadAllText(ServerCertificate.ThumbprintPath).Trim();
            var port = ServerHost.LoadConfig().Port;
            var http = ServerCertificate.CreatePinnedClient($"https://localhost:{port}", thumb, timeout: TimeSpan.FromSeconds(30));
            http.DefaultRequestHeaders.Add("X-Admin-Key", key);
            http.DefaultRequestHeaders.Add("X-Admin-User", SystemInfo.CurrentUser);
            return new AdminClient(http);
        }
        catch
        {
            return null;
        }
    }

    static async Task Ensure(HttpResponseMessage r)
    {
        if (r.IsSuccessStatusCode) return;
        var body = await r.Content.ReadAsStringAsync();
        throw new InvalidOperationException($"Server returned {(int)r.StatusCode} {r.ReasonPhrase}. {body}".Trim());
    }

    async Task<T> Get<T>(string url)
    {
        var r = await _http.GetAsync(url);
        await Ensure(r);
        return (await r.Content.ReadFromJsonAsync<T>(Json.Options))!;
    }

    async Task<T?> Send<T>(HttpMethod method, string url, object? body)
    {
        using var msg = new HttpRequestMessage(method, url);
        if (body != null) msg.Content = JsonContent.Create(body, body.GetType(), options: Json.Options);
        var r = await _http.SendAsync(msg);
        await Ensure(r);
        if (typeof(T) == typeof(object) || r.Content.Headers.ContentLength == 0) return default;
        return await r.Content.ReadFromJsonAsync<T>(Json.Options);
    }

    Task Post(string url, object? body = null) => Send<object>(HttpMethod.Post, url, body ?? new { });

    public Task<AdminSnapshot> SnapshotAsync() => Get<AdminSnapshot>("api/admin/snapshot");
    public Task ApproveClientAsync(string id) => Post($"api/admin/clients/{id}/approve");
    public Task RejectClientAsync(string id) => Post($"api/admin/clients/{id}/reject");
    public Task DeleteClientAsync(string id) => Send<object>(HttpMethod.Delete, $"api/admin/clients/{id}", null);
    public Task<ClientRecord?> PreStageAsync(PreStageRequest r) => Send<ClientRecord>(HttpMethod.Post, "api/admin/clients", r);
    public Task SetAssignmentsAsync(string id, AssignmentUpdate u) => Send<object>(HttpMethod.Put, $"api/admin/clients/{id}/assignments", u);
    public Task QueueActionAsync(string id, AgentAction a) => Post($"api/admin/clients/{id}/actions", a);
    public Task ApplyPoliciesAsync(PolicyTreeUpdate u) => Send<object>(HttpMethod.Put, "api/admin/policies", u);
    public Task ReplaceClientAsync(string newId, string oldCodeOrId) => Post($"api/admin/clients/{newId}/replace", new ReplaceClientRequest { Old = oldCodeOrId });
    public Task<Security.VulnerabilityReport> VulnerabilitiesAsync() => Get<Security.VulnerabilityReport>("api/admin/vulnerabilities");
    public Task StartVulnerabilityScanAsync() => Post("api/admin/vulnerabilities/scan");
    public Task<List<PolicyFile>> ExportPoliciesAsync() => Get<List<PolicyFile>>("api/admin/policies/export");
    public async Task<PolicyImportResult> ImportPoliciesAsync(List<PolicyFile> files) => (await Send<PolicyImportResult>(HttpMethod.Post, "api/admin/policies/import", files))!;
    public Task<List<PolicyUpdate>> PolicyUpdatesAsync() => Get<List<PolicyUpdate>>("api/admin/policies/updates");
    public Task<DeployUpdatesResult> DeployPolicyUpdatesAsync(DeployUpdatesRequest r) => Send<DeployUpdatesResult>(HttpMethod.Post, "api/admin/policies/updates/deploy", r);
    public Task VerifyPoliciesAsync() => Post("api/admin/policies/verify");
    public Task VerifyClientAsync(string id) => Post($"api/admin/clients/{id}/verify");
    public Task RequestManageAsync(string id, SoftwareItem item) => Post($"api/admin/clients/{id}/manage", new ManageRequest { Item = item });
    public Task SetJoinKeyAsync(string key) => Send<object>(HttpMethod.Put, "api/admin/join-key", new JoinKeyRequest { Key = key });
    public Task StopVulnerabilityScanAsync() => Post("api/admin/vulnerabilities/stop");
    public async Task<string> RegenerateJoinKeyAsync() => (await Send<JoinVerifyResponse>(HttpMethod.Post, "api/admin/join-key/regenerate", new { }))?.Proof ?? "";
    public Task<Repository.RepositoryStatus> RepositoryAsync() => Get<Repository.RepositoryStatus>("api/admin/repo");
    public Task SetRepositorySettingsAsync(Repository.RepositorySettings r) => Send<object>(HttpMethod.Put, "api/admin/repo/settings", r);
    public Task StartRepositoryEstimateAsync() => Post("api/admin/repo/estimate");
    public Task StartRepositorySyncAsync() => Post("api/admin/repo/sync");
    public Task StopRepositoryAsync() => Post("api/admin/repo/stop");
    public Task ClearRepositoryAsync() => Post("api/admin/repo/clear");
    public Task SetNvdKeyAsync(string? key) => Send<object>(HttpMethod.Put, "api/admin/nvd-key", new NvdKeyRequest { ApiKey = key });
    public Task ApproveReviewAsync(string id, ApproveReviewRequest r) => Post($"api/admin/reviews/{id}/approve", r);
    public Task RejectReviewAsync(string id, RejectRequest r, bool uninstall) => Post($"api/admin/reviews/{id}/reject?uninstall={(uninstall ? "true" : "false")}", r);
    public Task SetPolicyAsync(AgentPolicy p) => Send<object>(HttpMethod.Put, "api/admin/policy", p);
    public Task<EnrolmentTokenResponse?> CreateEnrolmentTokenAsync(EnrolmentTokenRequest r) => Send<EnrolmentTokenResponse>(HttpMethod.Post, "api/admin/enrolment-tokens", r);
    public Task ReloadBrandingAsync() => Post("api/admin/branding/reload");

    // Linux
    public Task<Dictionary<string, string>> LinuxActivityAsync() => Get<Dictionary<string, string>>("api/admin/linux/activity");
    public Task<Linux.LinuxProbeResult?> ProbeLinuxAsync(Linux.LinuxHostInput r) => Send<Linux.LinuxProbeResult>(HttpMethod.Post, "api/admin/linux/probe", r);
    public Task AddLinuxHostAsync(Linux.LinuxHostInput r) => Send<object>(HttpMethod.Post, "api/admin/linux/hosts", r);
    public Task EditLinuxHostAsync(Linux.LinuxHostInput r) => Send<object>(HttpMethod.Put, "api/admin/linux/hosts", r);
    public Task RemoveLinuxHostAsync(string id) => Send<object>(HttpMethod.Delete, $"api/admin/linux/hosts/{Uri.EscapeDataString(id)}", null);
    public Task LinuxActionAsync(Linux.LinuxActionRequest r) => Send<object>(HttpMethod.Post, "api/admin/linux/action", r);
    public Task<List<Linux.IpaHost>> IpaHostsAsync(string profileId) => Get<List<Linux.IpaHost>>($"api/admin/linux/ipa-hosts/{Uri.EscapeDataString(profileId)}");
    public Task<string?> SaveCredentialProfileAsync(Linux.CredentialProfileInput r) => Send<string>(HttpMethod.Post, "api/admin/linux/profiles", r);
    public Task DeleteCredentialProfileAsync(string id) => Send<object>(HttpMethod.Delete, $"api/admin/linux/profiles/{Uri.EscapeDataString(id)}", null);
    public Task<string?> TestCredentialProfileAsync(string id) => Send<string>(HttpMethod.Post, $"api/admin/linux/profiles/{Uri.EscapeDataString(id)}/test", new { });
    public Task<List<Linux.LinuxOperationView>> LinuxOpsAsync() => Get<List<Linux.LinuxOperationView>>("api/admin/linux/ops");
    public Task<Linux.LinuxOperationOutput> LinuxOpOutputAsync(string id, int from) => Get<Linux.LinuxOperationOutput>($"api/admin/linux/ops/{Uri.EscapeDataString(id)}?from={from}");
    public Task StopLinuxOpAsync(string id) => Send<object>(HttpMethod.Post, $"api/admin/linux/ops/{Uri.EscapeDataString(id)}/stop", new { });
    public Task<Linux.LinuxPackageSearchResult> SearchLinuxPackagesAsync(string q, IEnumerable<Linux.RepoFamily> families) =>
        Get<Linux.LinuxPackageSearchResult>($"api/admin/linux/packages/search?q={Uri.EscapeDataString(q)}&f={string.Join(",", families.Select(f => (int)f))}");
    public Task<WindowsAccount> WindowsDeployAccountAsync(string profileId) => Get<WindowsAccount>($"api/admin/credentials/{Uri.EscapeDataString(profileId)}/windows");
    public Task EditLinuxHostDetailsAsync(string id, Linux.LinuxHostDetails d) => Send<object>(HttpMethod.Put, $"api/admin/linux/hosts/{Uri.EscapeDataString(id)}/details", d);
    public Task SetClientDetailsAsync(string id, ClientDetails d) => Send<object>(HttpMethod.Put, $"api/admin/clients/{Uri.EscapeDataString(id)}/details", d);
    // ---------------- troubleshooting (1.0.9.1)
    public async Task<List<string>> RecheckAsync(List<string> nodeIds, List<string> clientIds) =>
        (await Send<LinesResponse>(HttpMethod.Post, "api/admin/recheck", new RecheckRequest { NodeIds = nodeIds, ClientIds = clientIds }))?.Lines ?? new();
    public async Task<List<string>> FixAsync(List<string> clientIds, Agent.FixAction fix) =>
        (await Send<LinesResponse>(HttpMethod.Post, "api/admin/clients/fix", new FixRequest { ClientIds = clientIds, Fix = fix }))?.Lines ?? new();
    public Task SetRunModeAsync(List<string> clientIds, Protocol.AgentRunMode? mode, bool locked) =>
        Post("api/admin/clients/runmode", new RunModeRequest { ClientIds = clientIds, Mode = mode, Locked = locked });
    public Task RetryAsync(RetryRequest r) => Post("api/admin/clients/retry", r);

    // ---------------- compliance
    public Task<Compliance.ComplianceSnapshot> ComplianceAsync() => Get<Compliance.ComplianceSnapshot>("api/admin/compliance");
    public async Task<string> SaveCompliancePolicyAsync(ComplianceSaveRequest r) => (await Send<ComplianceIdResponse>(HttpMethod.Post, "api/admin/compliance/policies", r))!.Id;
    public Task DeleteCompliancePolicyAsync(string id) => Send<object>(HttpMethod.Delete, $"api/admin/compliance/policies/{id}", null);
    public Task SetComplianceModeAsync(string id, ModeRequest r) => Post($"api/admin/compliance/policies/{id}/mode", r);
    public Task SetComplianceEnabledAsync(string id, bool enabled) => Post($"api/admin/compliance/policies/{id}/enabled", new EnabledRequest { Enabled = enabled });
    public Task RenameCompliancePolicyAsync(string id, string name) => Post($"api/admin/compliance/policies/{id}/rename", new NameRequest { Name = name });
    public async Task<string> CloneCompliancePolicyAsync(string id, string name) => (await Send<ComplianceIdResponse>(HttpMethod.Post, $"api/admin/compliance/policies/{id}/clone", new NameRequest { Name = name }))!.Id;
    public Task AssignComplianceAsync(string id, AssignRequest r) => Post($"api/admin/compliance/policies/{id}/assign", r);
    public Task SetComplianceRingAsync(string id, RingRequest r) => Post($"api/admin/compliance/policies/{id}/ring", r);
    public Task UnassignComplianceAsync(string nodeId) => Post($"api/admin/compliance/unassign/{nodeId}");
    public async Task<Compliance.ReleaseImpact> ComplianceReleaseImpactAsync(List<string> nodeIds) => (await Send<Compliance.ReleaseImpact>(HttpMethod.Post, "api/admin/compliance/release-impact", new NodeIdsRequest { NodeIds = nodeIds }))!;
    public async Task<Compliance.ComplianceEngine.SimulationResult> SimulateComplianceAsync(SimulateRequest r) => (await Send<Compliance.ComplianceEngine.SimulationResult>(HttpMethod.Post, "api/admin/compliance/simulate", r))!;
    public Task EvaluateComplianceAsync() => Post("api/admin/compliance/evaluate");
    public Task RefreshInventoryAsync(List<string> endpointIds) => Post("api/admin/compliance/refresh-inventory", new InventoryRefreshRequest { EndpointIds = endpointIds });
    public Task RolloutActionAsync(string id, string action, string? ringId = null, string? reason = null) => Post($"api/admin/compliance/rollouts/{id}/{action}", new RolloutActionRequest { RingId = ringId, Reason = reason });
    public Task AddComplianceExceptionAsync(Compliance.ComplianceException x) => Post("api/admin/compliance/exceptions", x);
    public Task RevokeComplianceExceptionAsync(string id) => Send<object>(HttpMethod.Delete, $"api/admin/compliance/exceptions/{id}", null);
    public Task SuspendDeploymentsAsync(Compliance.EmergencySuspension x) => Post("api/admin/compliance/suspensions", x);
    public async Task<Compliance.SuspensionImpact> SuspensionImpactAsync(Compliance.EmergencySuspension x) => (await Send<Compliance.SuspensionImpact>(HttpMethod.Post, "api/admin/compliance/suspensions/impact", x))!;
    public Task ResumeDeploymentsAsync(string id, ResumeRequest r) => Post($"api/admin/compliance/suspensions/{id}/resume", r);
    public Task<List<Linux.LinuxOperationView>> TaskHistoryAsync(int hours) => Get<List<Linux.LinuxOperationView>>($"api/admin/tasks/history?hours={hours}");
    public Task<Linux.LinuxOperationOutput> TaskOutputAsync(string id, int from) => Get<Linux.LinuxOperationOutput>($"api/admin/tasks/{Uri.EscapeDataString(id)}?from={from}");

    public Task SaveLinuxSettingsAsync(Linux.LinuxSettings r) => Send<object>(HttpMethod.Put, "api/admin/linux/settings", r);

    // Notifications
    public Task SaveNotificationSettingsAsync(NotificationSettingsInput r) => Send<object>(HttpMethod.Put, "api/admin/notifications/settings", r);
    public Task TestNotificationAsync(string channel) => Send<object>(HttpMethod.Post, $"api/admin/notifications/test/{channel}", new { });
    public Task MarkNotificationsReadAsync() => Post("api/admin/notifications/read");
    public Task ClearNotificationsAsync() => Post("api/admin/notifications/clear");
    public Task<Repository.UpdateCacheStatus> CacheAsync() => Get<Repository.UpdateCacheStatus>("api/admin/cache");
    public Task<Repository.UpdateCacheStatus?> SaveCacheSettingsAsync(Repository.UpdateCacheSettings s) => Send<Repository.UpdateCacheStatus>(HttpMethod.Put, "api/admin/cache/settings", s);
    public Task ScanUpdatesAsync() => Post("api/admin/cache/scan");
    public Task StopScanAsync() => Post("api/admin/cache/stop");
    public Task<Repository.UpdateCacheStatus?> CleanCacheAsync() => Send<Repository.UpdateCacheStatus>(HttpMethod.Post, "api/admin/cache/clean", new { });
    public Task<Repository.UpdateCacheStatus?> ClearCacheAsync() => Send<Repository.UpdateCacheStatus>(HttpMethod.Post, "api/admin/cache/clear", new { });
    public Task<RollbackResult?> RollbackAsync(string policyId, RollbackRequest r) => Send<RollbackResult>(HttpMethod.Post, $"api/admin/policies/{Uri.EscapeDataString(policyId)}/rollback", r);
    public Task<ServerNetworkSettings> NetworkAsync() => Get<ServerNetworkSettings>("api/admin/network");
    public Task<ServerNetworkSettings?> SaveNetworkAsync(ServerNetworkSettings s) => Send<ServerNetworkSettings>(HttpMethod.Put, "api/admin/network", s);

    public void Dispose() => _http.Dispose();
}

public sealed class WindowsAccount
{
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
}
