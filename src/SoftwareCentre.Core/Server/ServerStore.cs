using System.Security.Cryptography;
using System.Text;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

/// <summary>All server-side state and business rules. Thread-safe; persisted to ServerData\state.json.</summary>
public sealed class ServerStore
{
    readonly object _gate = new();
    readonly string _path;
    ServerState _state;

    public ServerStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.ServerData, "state.json");
        _state = Json.ReadFile<ServerState>(_path) ?? new ServerState();
    }

    void Save() => Json.WriteFile(_path, _state);

    T Locked<T>(Func<T> f) { lock (_gate) return f(); }
    void Mutate(Action a) { lock (_gate) { a(); Save(); } }

    public AgentPolicy Policy => Locked(() => _state.Policy);

    // ------------------------------------------------------------------ security helpers

    public static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    static bool HashEquals(string? storedHex, string secret) =>
        storedHex != null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(storedHex), Encoding.ASCII.GetBytes(Hash(secret)));

    // ------------------------------------------------------------------ agent side

    public RegisterResponse Register(RegisterRequest req)
    {
        lock (_gate)
        {
            var id = req.Identity;
            var macs = id.Macs.Select(SystemInfo.NormaliseMac).Where(m => m.Length == 12).ToHashSet();

            // Re-use a pre-staged or previous record for the same machine (MAC first, then hostname).
            var existing = _state.Clients.FirstOrDefault(c => c.Macs.Any(m => macs.Contains(SystemInfo.NormaliseMac(m))))
                           ?? _state.Clients.FirstOrDefault(c => c.Hostname.Equals(id.Hostname, StringComparison.OrdinalIgnoreCase));

            var client = existing ?? new ClientRecord();
            if (existing == null) _state.Clients.Add(client);

            ApplyIdentity(client, id);
            var token = NewSecret();
            client.TokenHash = Hash(token);
            client.RegisteredAt = DateTimeOffset.Now;

            var autoApprove = false;
            if (!string.IsNullOrWhiteSpace(req.EnrolmentToken))
            {
                _state.EnrolmentTokens.RemoveAll(t => t.ExpiresAt < DateTimeOffset.Now);
                var et = _state.EnrolmentTokens.FirstOrDefault(t => HashEquals(t.TokenHash, req.EnrolmentToken!));
                autoApprove = et?.AutoApprove == true;
            }

            if (client.Status == ClientStatus.Rejected && !autoApprove)
            {
                Save();
                return new RegisterResponse { AgentId = client.Id, Token = token, Status = ClientStatus.Rejected, Message = "This client has been rejected by the administrator." };
            }

            if (autoApprove)
            {
                client.Status = ClientStatus.Approved;
                client.ApprovedAt = DateTimeOffset.Now;
            }
            else
            {
                client.Status = ClientStatus.Pending;
            }
            Save();
            AuditLog.Info("Server", $"Agent registered: {client.Hostname} ({client.MacSummary}) — {(autoApprove ? "auto-approved by enrolment token" : "awaiting approval")}.");
            return new RegisterResponse { AgentId = client.Id, Token = token, Status = client.Status };
        }
    }

    public ClientRecord? Authenticate(string? header)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var value = header[7..].Trim();
        var sep = value.IndexOf(':');
        if (sep <= 0) return null;
        var id = value[..sep];
        var token = value[(sep + 1)..];
        lock (_gate)
        {
            var c = _state.Clients.FirstOrDefault(x => x.Id == id);
            return c != null && HashEquals(c.TokenHash, token) ? c : null;
        }
    }

    static void ApplyIdentity(ClientRecord c, AgentIdentity id)
    {
        if (!string.IsNullOrWhiteSpace(id.Hostname)) c.Hostname = id.Hostname;
        c.Domain = id.Domain;
        if (id.Macs.Count > 0) c.Macs = id.Macs.Select(SystemInfo.PrettyMac).Distinct().ToList();
        c.IpAddresses = id.IpAddresses;
        c.OsVersion = id.OsVersion;
        c.LoggedOnUser = id.LoggedOnUser;
        c.AgentVersion = id.AgentVersion;
    }

    public CheckInResponse CheckIn(ClientRecord client, CheckInRequest req, BrandingInfo? branding)
    {
        lock (_gate)
        {
            ApplyIdentity(client, req.Identity);
            client.LastSeen = DateTimeOffset.Now;
            client.Managed = req.Managed;
            client.WingetAvailable = req.WingetAvailable;
            client.ChocolateyAvailable = req.ChocolateyAvailable;
            client.Busy = req.Busy;

            var resp = new CheckInResponse { Status = client.Status, Policy = _state.Policy, Branding = branding };
            if (client.Status == ClientStatus.Approved)
            {
                resp.Desired = DesiredFor(client);
                resp.Actions = client.PendingActions.ToList();
                client.PendingActions.Clear();
            }
            Save();
            return resp;
        }
    }

    public void ReportResults(ClientRecord client, ResultReport report)
    {
        Mutate(() =>
        {
            foreach (var r in report.Results)
            {
                client.History.Insert(0, r);
                AuditLog.Write(r.Success ? AuditLevel.Success : AuditLevel.Error, "Deployment",
                    $"{client.Hostname}: {r.Action} {r.Name} ({r.Source}) — {(r.Success ? "succeeded" : "failed")}. {r.Message}");
            }
            if (client.History.Count > 300) client.History.RemoveRange(300, client.History.Count - 300);
            client.LastSeen = DateTimeOffset.Now;
        });
    }

    public void ReportInventory(ClientRecord client, InventoryReport report)
    {
        Mutate(() =>
        {
            client.Inventory = report.Packages;
            client.InventoryAt = DateTimeOffset.Now;
            client.LastSeen = DateTimeOffset.Now;
        });
    }

    public SelfServiceResponse SelfService(ClientRecord client, SelfServiceRequest req)
    {
        lock (_gate)
        {
            if (client.Status != ClientStatus.Approved)
                return new SelfServiceResponse { Decision = SelfServiceDecision.NotApproved, Message = "This computer has not been approved by the administrator yet." };

            var desired = DesiredFor(client);
            if (desired.Any(d => d.Key == req.Item.Key))
                return new SelfServiceResponse { Decision = SelfServiceDecision.AlreadyAssigned, Message = "Already approved for this computer — installing now." };

            var pending = _state.Reviews.FirstOrDefault(r => r.ClientId == client.Id && r.Item.Key == req.Item.Key && r.Status == ReviewStatus.Pending);
            var installNow = _state.Policy.SelfServiceMode == SelfServiceMode.InstallThenReview;
            if (pending == null)
            {
                pending = new ReviewItem
                {
                    ClientId = client.Id,
                    Hostname = client.Hostname,
                    Item = req.Item,
                    Action = req.Action,
                    RequestedBy = req.RequestedBy,
                    Reason = req.Reason,
                    InstalledBeforeReview = installNow,
                };
                _state.Reviews.Insert(0, pending);
                Save();
                AuditLog.Info("Review", $"{client.Hostname}: {req.RequestedBy ?? "a user"} requested {req.Action} of {req.Item.DisplayName} ({req.Item.SourceLabel}).");
            }

            return installNow
                ? new SelfServiceResponse { Decision = SelfServiceDecision.InstallNow, ReviewId = pending.Id, Message = "Installing now. Your administrator will review this request." }
                : new SelfServiceResponse { Decision = SelfServiceDecision.PendingReview, ReviewId = pending.Id, Message = "Request sent to your administrator for approval. It will install automatically once approved." };
        }
    }

    // ------------------------------------------------------------------ desired state

    List<SoftwareItem> DesiredFor(ClientRecord client)
    {
        var listIds = new HashSet<string>(client.ListIds);
        foreach (var rule in MatchingRules(client)) listIds.UnionWith(rule.ListIds);

        var items = new List<SoftwareItem>(client.Items);
        foreach (var list in _state.Lists.Where(l => listIds.Contains(l.Id))) items.AddRange(list.Items);
        return items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
    }

    IEnumerable<AssignmentRule> MatchingRules(ClientRecord client)
    {
        foreach (var rule in _state.Rules.Where(r => r.Enabled))
        {
            var patterns = rule.Pattern.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool match = rule.Match switch
            {
                RuleMatch.AllClients => true,
                RuleMatch.Hostname => patterns.Any(p => SystemInfo.MatchesWildcard(client.Hostname, p)),
                RuleMatch.Domain => patterns.Any(p => SystemInfo.MatchesWildcard(client.Domain ?? "", p)),
                RuleMatch.MacAddress => patterns.Select(SystemInfo.NormaliseMac).Any(p => client.Macs.Any(m => SystemInfo.NormaliseMac(m) == p)),
                _ => false,
            };
            if (match) yield return rule;
        }
    }

    public bool IsOnline(ClientRecord c)
    {
        var window = TimeSpan.FromSeconds(Math.Max(180, _state.Policy.CheckInSeconds * 3));
        return c.LastSeen.HasValue && DateTimeOffset.Now - c.LastSeen.Value < window;
    }

    // ------------------------------------------------------------------ admin side

    public AdminSnapshot Snapshot(ServerInfo info)
    {
        lock (_gate)
        {
            return new AdminSnapshot
            {
                Info = info,
                Policy = _state.Policy,
                Lists = Clone(_state.Lists),
                Rules = Clone(_state.Rules),
                Reviews = Clone(_state.Reviews.Take(500).ToList()),
                Clients = _state.Clients.Select(c =>
                {
                    var desired = DesiredFor(c);
                    var managed = c.Managed.Select(m => m.Key).ToHashSet();
                    var copy = Clone(c);
                    copy.TokenHash = null;
                    return new ClientView
                    {
                        Record = copy,
                        Online = IsOnline(c),
                        Desired = desired,
                        MatchedRuleNames = MatchingRules(c).Select(r => r.Name).ToList(),
                        OutstandingCount = desired.Count(d => !managed.Contains(d.Key)),
                    };
                }).OrderBy(v => v.Record.Status).ThenBy(v => v.Hostname, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }
    }

    static T Clone<T>(T value) => Json.Deserialize<T>(Json.Serialize(value))!;

    public bool ApproveClient(string id, string by) => ClientOp(id, c =>
    {
        c.Status = ClientStatus.Approved;
        c.ApprovedAt = DateTimeOffset.Now;
        AuditLog.Success("Server", $"Client approved: {c.Hostname} (by {by}).");
    });

    public bool RejectClient(string id, string by) => ClientOp(id, c =>
    {
        c.Status = ClientStatus.Rejected;
        AuditLog.Warn("Server", $"Client rejected: {c.Hostname} (by {by}).");
    });

    public bool DeleteClient(string id, string by)
    {
        lock (_gate)
        {
            var c = _state.Clients.FirstOrDefault(x => x.Id == id);
            if (c == null) return false;
            _state.Clients.Remove(c);
            Save();
            AuditLog.Warn("Server", $"Client removed: {c.Hostname} (by {by}).");
            return true;
        }
    }

    public ClientRecord PreStage(PreStageRequest req, string by)
    {
        lock (_gate)
        {
            var c = new ClientRecord
            {
                Hostname = req.Hostname.Trim(),
                Macs = req.Macs.Select(SystemInfo.PrettyMac).Where(m => m.Length > 0).ToList(),
                Notes = req.Notes,
                ListIds = req.ListIds,
                Status = ClientStatus.PreStaged,
            };
            _state.Clients.Add(c);
            Save();
            AuditLog.Info("Server", $"Pre-staged client {c.Hostname} ({c.MacSummary}) by {by}.");
            return c;
        }
    }

    public bool SetAssignments(string id, AssignmentUpdate update, string by) => ClientOp(id, c =>
    {
        c.ListIds = update.ListIds.Distinct().ToList();
        c.Items = update.Items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
        AuditLog.Info("Server", $"Assignments updated for {c.Hostname}: {c.ListIds.Count} list(s), {c.Items.Count} item(s) (by {by}).");
    });

    public bool QueueAction(string id, AgentAction action, string by) => ClientOp(id, c =>
    {
        c.PendingActions.Add(action);
        AuditLog.Info("Server", $"Queued {action.Type} {action.Item?.DisplayName} for {c.Hostname} (by {by}).");
    });

    bool ClientOp(string id, Action<ClientRecord> op)
    {
        lock (_gate)
        {
            var c = _state.Clients.FirstOrDefault(x => x.Id == id);
            if (c == null) return false;
            op(c);
            Save();
            return true;
        }
    }

    public SoftwareList UpsertList(SoftwareList list, string by)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(list.Id)) list.Id = Guid.NewGuid().ToString("N");
            list.Items = list.Items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
            var i = _state.Lists.FindIndex(l => l.Id == list.Id);
            if (i >= 0) _state.Lists[i] = list; else _state.Lists.Add(list);
            Save();
            AuditLog.Info("Server", $"Software list saved: {list.Name} ({list.Items.Count} item(s)) by {by}.");
            return list;
        }
    }

    public bool DeleteList(string id, string by)
    {
        lock (_gate)
        {
            var removed = _state.Lists.RemoveAll(l => l.Id == id) > 0;
            foreach (var c in _state.Clients) c.ListIds.Remove(id);
            foreach (var r in _state.Rules) r.ListIds.Remove(id);
            if (removed) { Save(); AuditLog.Warn("Server", $"Software list deleted by {by}."); }
            return removed;
        }
    }

    public AssignmentRule UpsertRule(AssignmentRule rule, string by)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(rule.Id)) rule.Id = Guid.NewGuid().ToString("N");
            var i = _state.Rules.FindIndex(r => r.Id == rule.Id);
            if (i >= 0) _state.Rules[i] = rule; else _state.Rules.Add(rule);
            Save();
            AuditLog.Info("Server", $"Assignment rule saved: {rule.Name} ({rule.Match} = {rule.Pattern}) by {by}.");
            return rule;
        }
    }

    public bool DeleteRule(string id, string by)
    {
        lock (_gate)
        {
            var removed = _state.Rules.RemoveAll(r => r.Id == id) > 0;
            if (removed) { Save(); AuditLog.Warn("Server", $"Assignment rule deleted by {by}."); }
            return removed;
        }
    }

    public bool ApproveReview(string id, ApproveReviewRequest req, string by)
    {
        lock (_gate)
        {
            var review = _state.Reviews.FirstOrDefault(r => r.Id == id);
            if (review == null) return false;
            var targets = new HashSet<string>(req.ClientIds) { review.ClientId };
            var item = review.Item.Clone();
            item.Scope = InstallScope.Machine;

            if (!string.IsNullOrWhiteSpace(req.AddToListId))
            {
                var list = _state.Lists.FirstOrDefault(l => l.Id == req.AddToListId);
                if (list != null && list.Items.All(i => i.Key != item.Key)) list.Items.Add(item);
            }

            foreach (var c in _state.Clients.Where(c => targets.Contains(c.Id)))
            {
                if (review.Action == PackageAction.Upgrade && c.Id == review.ClientId)
                    c.PendingActions.Add(new AgentAction { Type = AgentActionType.Upgrade, Item = item, Trigger = "Review" });
                if (c.Items.All(i => i.Key != item.Key)) c.Items.Add(item);
            }

            review.Status = ReviewStatus.Approved;
            review.DecidedAt = DateTimeOffset.Now;
            review.DecidedBy = by;
            review.DecisionNote = req.Note;
            review.DeployedTo = _state.Clients.Where(c => targets.Contains(c.Id)).Select(c => c.Hostname).ToList();
            Save();
            AuditLog.Success("Review", $"Approved {item.DisplayName} for {string.Join(", ", review.DeployedTo)} (by {by}).");
            return true;
        }
    }

    public bool RejectReview(string id, RejectRequest req, bool uninstall, string by)
    {
        lock (_gate)
        {
            var review = _state.Reviews.FirstOrDefault(r => r.Id == id);
            if (review == null) return false;
            review.Status = ReviewStatus.Rejected;
            review.DecidedAt = DateTimeOffset.Now;
            review.DecidedBy = by;
            review.DecisionNote = req.Note;
            if (uninstall && review.InstalledBeforeReview)
            {
                var c = _state.Clients.FirstOrDefault(x => x.Id == review.ClientId);
                c?.PendingActions.Add(new AgentAction { Type = AgentActionType.Uninstall, Item = review.Item, Trigger = "Review rejected" });
            }
            Save();
            AuditLog.Warn("Review", $"Rejected {review.Item.DisplayName} for {review.Hostname} (by {by}).");
            return true;
        }
    }

    public void SetPolicy(AgentPolicy policy, string by)
    {
        Mutate(() => _state.Policy = policy);
        AuditLog.Info("Server", $"Agent policy updated by {by}: self-service {policy.SelfServiceMode}, check-in {policy.CheckInSeconds}s.");
    }

    public EnrolmentTokenResponse CreateEnrolmentToken(EnrolmentTokenRequest req, string by)
    {
        var token = NewSecret();
        var expires = DateTimeOffset.Now.AddHours(Math.Clamp(req.ValidHours, 1, 24 * 30));
        Mutate(() =>
        {
            _state.EnrolmentTokens.RemoveAll(t => t.ExpiresAt < DateTimeOffset.Now);
            _state.EnrolmentTokens.Add(new EnrolmentToken { TokenHash = Hash(token), ExpiresAt = expires, AutoApprove = req.AutoApprove, CreatedBy = by });
        });
        return new EnrolmentTokenResponse { Token = token, ExpiresAt = expires };
    }
}
