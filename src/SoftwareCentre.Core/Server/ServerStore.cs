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
        var changed = false;
        foreach (var c in _state.Clients.Where(c => string.IsNullOrWhiteSpace(c.Code))) { c.Code = NewCode(); changed = true; }
        if (changed) Save();
    }

    const string CodeAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    string NewCode()
    {
        while (true)
        {
            var b = RandomNumberGenerator.GetBytes(8);
            var chars = b.Select(x => CodeAlphabet[x % CodeAlphabet.Length]).ToArray();
            var code = $"SC-{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
            if (_state.Clients.All(c => c.Code != code)) return code;
        }
    }

    ClientRecord? FindByCodeOrId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return _state.Clients.FirstOrDefault(c => string.Equals(c.Code, v, StringComparison.OrdinalIgnoreCase) || c.Id == v
                                                  || string.Equals(c.Code.Replace("-", ""), v.Replace("-", ""), StringComparison.OrdinalIgnoreCase));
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

            ClientRecord? existing = null;
            var how = "new";
            if (!string.IsNullOrWhiteSpace(req.ReplaceCode))
            {
                existing = FindByCodeOrId(req.ReplaceCode);
                if (existing != null) how = "replacement";
            }
            if (existing == null)
            {
                existing = _state.Clients.FirstOrDefault(c => c.Macs.Any(m => macs.Contains(SystemInfo.NormaliseMac(m))));
                if (existing != null) how = "mac";
            }
            if (existing == null)
            {
                existing = _state.Clients.FirstOrDefault(c => c.Hostname.Equals(id.Hostname, StringComparison.OrdinalIgnoreCase));
                if (existing != null) how = "hostname";
            }

            var client = existing ?? new ClientRecord { Code = NewCode() };
            if (existing == null) _state.Clients.Add(client);
            var wasApproved = client.Status == ClientStatus.Approved;
            var previousHost = client.Hostname;

            ApplyIdentity(client, id);
            var token = NewSecret();
            client.TokenHash = Hash(token);
            client.RegisteredAt = DateTimeOffset.Now;

            EnrolmentToken? et = null;
            if (!string.IsNullOrWhiteSpace(req.EnrolmentToken))
            {
                _state.EnrolmentTokens.RemoveAll(t => t.ExpiresAt < DateTimeOffset.Now);
                et = _state.EnrolmentTokens.FirstOrDefault(t => HashEquals(t.TokenHash, req.EnrolmentToken!));
                if (et?.PolicyNodeId != null && client.PolicyNodeId == null && _state.Policies.Any(p => p.Id == et.PolicyNodeId))
                    client.PolicyNodeId = et.PolicyNodeId;
            }
            var autoApprove = et?.AutoApprove == true;

            if (client.Status == ClientStatus.Rejected && !autoApprove)
            {
                Save();
                return new RegisterResponse { AgentId = client.Id, Code = client.Code, Token = token, Status = ClientStatus.Rejected, Message = "This client has been rejected by the administrator." };
            }

            // A re-install on the same hardware (matched by MAC) keeps its approval, so its policy fires straight away.
            if (autoApprove || (how == "mac" && wasApproved))
            {
                client.Status = ClientStatus.Approved;
                client.ApprovedAt ??= DateTimeOffset.Now;
            }
            else
            {
                client.Status = ClientStatus.Pending;
            }
            if (how == "replacement") client.Notes = $"Replaces previous hardware ({previousHost}) since {DateTimeOffset.Now:dd MMM yyyy}.";
            Save();

            var detail = how switch
            {
                "mac" => $"matched existing record {client.Code} by MAC address (re-install)",
                "hostname" => $"matched existing record {client.Code} by hostname",
                "replacement" => $"replaces {client.Code} ({previousHost})",
                _ => $"new identifier {client.Code}",
            };
            AuditLog.Info("Server", $"Agent registered: {client.Hostname} ({client.MacSummary}) — {detail}; status {client.Status}.");
            return new RegisterResponse { AgentId = client.Id, Code = client.Code, Token = token, Status = client.Status };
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
        if (id.DiskTotalGb > 0) { c.DiskTotalGb = id.DiskTotalGb; c.DiskFreeGb = id.DiskFreeGb; }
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

            var resp = new CheckInResponse { Status = client.Status, Policy = _state.Policy, Branding = branding, Code = client.Code, PolicyPath = PolicyPath(client.PolicyNodeId) };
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
        var items = new List<SoftwareItem>(client.Items);
        items.AddRange(NodeItems(client.PolicyNodeId, 0));
        return items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
    }

    /// <summary>A node's software plus its parent's when the node inherits (recursively).</summary>
    IEnumerable<SoftwareItem> NodeItems(string? nodeId, int depth)
    {
        if (nodeId == null || depth > 32) yield break;
        var node = _state.Policies.FirstOrDefault(p => p.Id == nodeId);
        if (node == null) yield break;
        foreach (var i in node.Items) yield return i;
        if (node.ParentId != null && node.InheritParent)
            foreach (var i in NodeItems(node.ParentId, depth + 1)) yield return i;
    }

    public string PolicyPath(string? nodeId)
    {
        lock (_gate) return PolicyPathOf(_state.Policies, nodeId);
    }

    public static string PolicyPathOf(IReadOnlyList<PolicyNode> nodes, string? nodeId)
    {
        var parts = new List<string>();
        var guard = 0;
        while (nodeId != null && guard++ < 32)
        {
            var n = nodes.FirstOrDefault(p => p.Id == nodeId);
            if (n == null) break;
            parts.Insert(0, n.Name);
            nodeId = n.ParentId;
        }
        return parts.Count == 0 ? "Unassigned" : string.Join(" › ", parts);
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
                Policies = Clone(_state.Policies.OrderBy(p => p.Order).ThenBy(p => p.Name).ToList()),
                Reviews = Clone(_state.Reviews.Take(500).ToList()),
                HasNvdApiKey = !string.IsNullOrWhiteSpace(_state.NvdApiKey),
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
                        PolicyPath = PolicyPathOf(_state.Policies, c.PolicyNodeId),
                        OutstandingCount = desired.Count(d => !managed.Contains(d.Key)),
                    };
                }).OrderBy(v => v.Record.Status).ThenBy(v => v.Hostname, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }
    }

    /// <summary>Inventory of every approved client (for vulnerability scanning).</summary>
    public List<(string hostname, InstalledPackage pkg)> AllInventory()
    {
        lock (_gate)
            return _state.Clients.Where(c => c.Status == ClientStatus.Approved)
                .SelectMany(c => c.Inventory.Select(p => (c.Hostname, p))).ToList();
    }

    public string? NvdApiKey => Locked(() => _state.NvdApiKey);

    public void SetNvdApiKey(string? key, string by)
    {
        Mutate(() => _state.NvdApiKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim());
        AuditLog.Info("Server", $"NVD API key {(string.IsNullOrWhiteSpace(key) ? "removed" : "updated")} by {by}.");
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
                Code = NewCode(),
                Hostname = req.Hostname.Trim(),
                Macs = req.Macs.Select(SystemInfo.PrettyMac).Where(m => m.Length > 0).ToList(),
                Notes = req.Notes,
                PolicyNodeId = _state.Policies.Any(p => p.Id == req.PolicyNodeId) ? req.PolicyNodeId : null,
                Status = ClientStatus.PreStaged,
            };
            _state.Clients.Add(c);
            Save();
            AuditLog.Info("Server", $"Pre-staged client {c.Hostname} ({c.MacSummary}) as {c.Code} in {PolicyPathOf(_state.Policies, c.PolicyNodeId)} by {by}.");
            return c;
        }
    }

    public bool SetAssignments(string id, AssignmentUpdate update, string by) => ClientOp(id, c =>
    {
        c.Items = update.Items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
        AuditLog.Info("Server", $"Computer-specific software for {c.Hostname}: {c.Items.Count} item(s) (by {by}).");
    });

    public bool ReplaceClient(string newId, ReplaceClientRequest req, string by)
    {
        lock (_gate)
        {
            var target = _state.Clients.FirstOrDefault(c => c.Id == newId);
            var old = FindByCodeOrId(req.Old);
            if (target == null || old == null || old == target) return false;
            target.Code = old.Code;
            target.PolicyNodeId = old.PolicyNodeId;
            target.Items = old.Items.Concat(target.Items).GroupBy(i => i.Key).Select(g => g.First()).ToList();
            target.History = target.History.Concat(old.History).OrderByDescending(h => h.Timestamp).Take(300).ToList();
            target.Notes = $"Replaces {old.Hostname} ({string.Join(", ", old.Macs)}) since {DateTimeOffset.Now:dd MMM yyyy}.";
            target.Status = ClientStatus.Approved;
            target.ApprovedAt = DateTimeOffset.Now;
            _state.Clients.Remove(old);
            Save();
            AuditLog.Success("Server", $"{target.Hostname} now replaces {old.Hostname} as {target.Code} in {PolicyPathOf(_state.Policies, target.PolicyNodeId)} (by {by}). Its software will be installed.");
            return true;
        }
    }

    /// <summary>"Apply" from the policy editor: replaces the tree and computer placements atomically.</summary>
    public string? ApplyPolicyTree(PolicyTreeUpdate update, string by)
    {
        lock (_gate)
        {
            var nodes = update.Nodes;
            foreach (var n in nodes.Where(n => string.IsNullOrWhiteSpace(n.Id))) n.Id = Guid.NewGuid().ToString("N");
            var ids = nodes.Select(n => n.Id).ToList();
            if (ids.Distinct().Count() != ids.Count) return "Duplicate policy ids.";
            var byId = nodes.ToDictionary(n => n.Id);
            foreach (var n in nodes)
            {
                if (string.IsNullOrWhiteSpace(n.Name)) return "Every policy and folder needs a name.";
                if (n.ParentId != null && !byId.ContainsKey(n.ParentId)) n.ParentId = null;
                var seen = new HashSet<string>();
                var cur = n;
                while (cur?.ParentId != null)
                {
                    if (!seen.Add(cur.Id)) return $"\"{n.Name}\" is inside itself.";
                    cur = byId.GetValueOrDefault(cur.ParentId);
                }
                n.Items = n.Items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
            }

            int moved = 0;
            foreach (var c in _state.Clients)
            {
                string? target = c.PolicyNodeId;
                if (update.Placements.TryGetValue(c.Id, out var placed)) target = string.IsNullOrWhiteSpace(placed) ? null : placed;
                if (target != null && !byId.ContainsKey(target)) target = null;
                if (target != c.PolicyNodeId) { moved++; c.PolicyNodeId = target; }
            }
            _state.Policies = nodes;
            Save();
            AuditLog.Success("Policies", $"Policy changes applied by {by}: {nodes.Count(n => n.IsPolicy)} policies, {nodes.Count(n => !n.IsPolicy)} folders, {moved} computer(s) moved. Agents update at their next check-in.");
            return null;
        }
    }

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

    public bool ApproveReview(string id, ApproveReviewRequest req, string by)
    {
        lock (_gate)
        {
            var review = _state.Reviews.FirstOrDefault(r => r.Id == id);
            if (review == null) return false;
            var targets = new HashSet<string>(req.ClientIds) { review.ClientId };
            var item = review.Item.Clone();
            item.Scope = InstallScope.Machine;

            if (!string.IsNullOrWhiteSpace(req.AddToPolicyNodeId))
            {
                var node = _state.Policies.FirstOrDefault(l => l.Id == req.AddToPolicyNodeId);
                if (node != null && node.Items.All(i => i.Key != item.Key)) node.Items.Add(item);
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
            _state.EnrolmentTokens.Add(new EnrolmentToken { TokenHash = Hash(token), ExpiresAt = expires, AutoApprove = req.AutoApprove, PolicyNodeId = req.PolicyNodeId, CreatedBy = by });
        });
        return new EnrolmentTokenResponse { Token = token, ExpiresAt = expires };
    }
}
