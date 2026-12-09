using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Compliance;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;

// Automated tests for the 1.0.9 compliance framework. Exit code 0 = all passed.
// Run: dotnet run --project tests/SoftwareCentre.Tests

var failures = 0;
var passed = 0;
void Check(bool ok, string name)
{
    if (ok) { passed++; Console.WriteLine($"  ✓ {name}"); }
    else { failures++; Console.WriteLine($"  ✗ FAILED: {name}"); }
}
void Section(string name) => Console.WriteLine($"\n{name}");

var now = DateTimeOffset.Now;

// ------------------------------------------------------------------ helpers

PolicyNode Policy(string id, string name, bool linux = false, string? parent = null, string? cp = null) =>
    new() { Id = id, Code = "POL-" + id.ToUpperInvariant(), Name = name, Kind = PolicyNodeKind.Policy, Platform = linux ? PolicyPlatform.Linux : PolicyPlatform.Windows, ParentId = parent, CompliancePolicyId = cp };
PolicyNode Folder(string id, string name, string? parent = null) =>
    new() { Id = id, Code = "FLD-" + id.ToUpperInvariant(), Name = name, Kind = PolicyNodeKind.Folder, ParentId = parent, InheritParent = true };
ClientRecord Client(string id, string placement, params InstalledPackage[] inventory) => new()
{
    Id = id, Code = "SC-" + id, Hostname = id.ToUpperInvariant(), Status = ClientStatus.Approved, PolicyNodeId = placement, LastSeen = now, InventoryAt = now.AddHours(-1),
    WingetAvailable = true, Inventory = inventory.ToList(), TokenHash = ServerStore.Hash("token-" + id), AgentVersion = "1.0.9",
};
InstalledPackage Pkg(string id, string version, string? available = null) => new() { Source = PackageSource.Winget, Id = id, Name = id, Version = version, Available = available };
CompliancePolicy Cp(string id, string name, EnforcementMode mode = EnforcementMode.AuditOnly, bool linux = false) => new()
{
    Id = id, Name = name, Mode = mode, IncludeWindows = true, IncludeLinux = linux, Rings = CompliancePolicy.RingTemplate(1),
    Maintenance = new MaintenanceSettings { Install = new TimeWindow { AnyTime = true }, Restart = new TimeWindow { AnyTime = true }, RandomDelayMinutes = 0 },
    Scope = new ComplianceScope { AssignedApps = true, AllInstalled = true, SecurityCritical = false },
};
Dictionary<string, Detection> Detected(params (string key, DateTimeOffset first)[] d) => d.ToDictionary(x => x.key, x => new Detection { Key = x.key, FirstDetected = x.first, LastSeen = now });

string TempDir()
{
    var dir = Path.Combine(Path.GetTempPath(), "sc-tests-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    return dir;
}

(ServerStore store, ComplianceService svc, string dir) Server(ServerState state, ComplianceState? cstate = null)
{
    var dir = TempDir();
    state.SchemaVersion = 3;
    Json.WriteFile(Path.Combine(dir, "state.json"), state);
    if (cstate != null) Json.WriteFile(Path.Combine(dir, "compliance.json"), cstate);
    var store = new ServerStore(Path.Combine(dir, "state.json"));
    var svc = new ComplianceService(store, () => null, null, Path.Combine(dir, "compliance.json"));
    store.Authority = svc;
    return (store, svc, dir);
}

// ------------------------------------------------------------------ version comparison

Section("Provider-specific version comparison");
Check(VersionComparer.Deb("1:1.0", "2.0") > 0, "apt: an epoch beats a higher version");
Check(VersionComparer.Deb("1.0~rc1", "1.0") < 0, "apt: ~ sorts before the release");
Check(VersionComparer.Deb("1.2.10", "1.2.9") > 0, "apt: numbers compare numerically (1.2.10 > 1.2.9)");
Check(VersionComparer.Deb("3.0.13-0ubuntu3.4", "3.0.13-0ubuntu3.10") < 0, "apt: Debian revisions compare numerically");
Check(VersionComparer.Rpm("1.0-1.el9", "1.0-2.el9") < 0, "rpm: release compared after version");
Check(VersionComparer.Rpm("1.10", "1.9") > 0, "rpm: 1.10 > 1.9");
Check(VersionComparer.Rpm("2:1.0-1", "3.0-1") > 0, "rpm: epoch first");
Check(VersionComparer.Compare("10.0.1", "9.9.9", null) > 0, "winget: numeric, not string, comparison (10.0.1 > 9.9.9)");
Check(VersionComparer.Major("1:2.3.4") == 2 && VersionComparer.Major("120.0.6099") == 120, "major version is read past an epoch");

// ------------------------------------------------------------------ policy architecture

Section("Assignment and effective policy resolution");
{
    var nodes = new List<PolicyNode>
    {
        Policy("p1", "Workstations", cp: "cpA"), Folder("f1", "Accounts", "p1"), Policy("p2", "Accounts apps", parent: "f1", cp: "cpB"), Policy("p3", "Linux servers", linux: true, cp: "cpA"),
    };
    nodes.First(n => n.Id == "p2").InheritParent = true;
    Check(ComplianceEngine.Resolve(nodes, "f1", false).CompliancePolicyId == "cpA", "a folder under an Operating Policy inherits its Compliance Policy");
    Check(ComplianceEngine.Resolve(nodes, "p2", false).CompliancePolicyId == "cpB", "the nearest assignment wins (deterministic precedence)");
    Check(ComplianceEngine.Resolve(nodes, "p2", false).OperatingPolicyId == "p2", "the governing Operating Policy is the nearest policy");
    Check(ComplianceEngine.Resolve(nodes, "p3", true).CompliancePolicyId == "cpA", "one Compliance Policy can be assigned to several Operating Policies (Windows and Linux)");
    Check(ComplianceEngine.Resolve(nodes, null, false).CompliancePolicyId == null, "unassigned computers have no Compliance Policy");
}

Section("Compliance assessment");
{
    var nodes = new List<PolicyNode> { Policy("p1", "Workstations", cp: "cp1") };
    var cp = Cp("cp1", "Baseline");
    cp.Deadlines.Standard.Hours = 24 * 14;
    // Minor updates (same major version) use the standard deadline.
    var overdue = Client("c1", "p1", Pkg("Google.Chrome", "120.0", "120.1"));
    var pending = Client("c2", "p1", Pkg("Google.Chrome", "120.0", "120.1"));
    var current = Client("c3", "p1", Pkg("Google.Chrome", "120.1"));
    var offline = Client("c4", "p1", Pkg("Google.Chrome", "120.1"));
    offline.LastSeen = now.AddDays(-10);
    var fresh = Client("c5", "p1");
    fresh.InventoryAt = null;
    var input = new ComplianceInput
    {
        Nodes = nodes, Clients = new[] { overdue, pending, current, offline, fresh }, Policies = new[] { cp }, Now = now,
        Detections = Detected(("c1|winget:google.chrome", now.AddDays(-20)), ("c2|winget:google.chrome", now.AddDays(-2))),
    };
    var a = ComplianceEngine.Assess(cp, input);
    ComplianceStatus S(string id) => a.Endpoints.First(e => e.EndpointId == id).Status;
    Check(S("c1") == ComplianceStatus.NonCompliant, "an update past its deadline is Non-compliant");
    Check(S("c2") == ComplianceStatus.Pending, "an update within its deadline is Pending, not Non-compliant");
    Check(S("c3") == ComplianceStatus.Compliant, "an up-to-date computer is Compliant");
    Check(S("c4") == ComplianceStatus.Unknown, "an offline computer is Unknown, never Compliant");
    Check(S("c5") == ComplianceStatus.NotEvaluated, "a computer without inventory is Not evaluated");
    Check(a.Status == ComplianceStatus.NonCompliant, "one confirmed overdue computer makes the policy fail");
    Check(a.Percent is 20, "percentage = compliant ÷ in-scope (unknown and not-evaluated stay in the denominator)");
    Check(a.Coverage is 60, "coverage excludes unknown and not-evaluated computers");
    Check(a.Endpoints.First(e => e.EndpointId == "c1").Apps[0].Explanation.Contains("non-compliant because"), "human-readable explanation for failures");

    var empty = ComplianceEngine.Assess(Cp("cpX", "Empty"), input);
    Check(empty.Status == ComplianceStatus.NotEvaluated && empty.Percent == null, "an empty or unassigned policy is never 100% compliant");

    var withException = new ComplianceInput
    {
        Nodes = nodes, Clients = new[] { overdue }, Policies = new[] { cp }, Now = now, Detections = input.Detections,
        Exceptions = new[] { new ComplianceException { Scope = ExceptionScope.Application, AppKey = "winget:google.chrome", Reason = "Vendor bug", ExpiresAt = now.AddDays(5) } },
    };
    Check(ComplianceEngine.Assess(cp, withException).Endpoints[0].Status == ComplianceStatus.Compliant
          && ComplianceEngine.Assess(cp, withException).Endpoints[0].Apps[0].Status == ComplianceStatus.Exempt, "an approved app exception exempts the requirement (still listed)");
    var expired = new ComplianceInput
    {
        Nodes = nodes, Clients = new[] { overdue }, Policies = new[] { cp }, Now = now, Detections = input.Detections,
        Exceptions = new[] { new ComplianceException { Scope = ExceptionScope.Application, AppKey = "winget:google.chrome", Reason = "Old", ExpiresAt = now.AddDays(-1) } },
    };
    Check(ComplianceEngine.Assess(cp, expired).Endpoints[0].Status == ComplianceStatus.NonCompliant, "an expired exception no longer applies");

    var observed = new List<Detection>();
    ComplianceEngine.Assess(cp, new ComplianceInput { Nodes = nodes, Clients = new[] { Client("c1", "p1", Pkg("Google.Chrome", "120.0", "120.2")) }, Policies = new[] { cp }, Now = now, Detections = input.Detections }, observed);
    Check(observed.First(o => o.Key == "c1|winget:google.chrome").FirstDetected == now.AddDays(-20), "a newer version doesn't reset the deadline (first detection kept)");

    var linuxCp = Cp("cpL", "Linux", linux: true);
    linuxCp.IncludeWindows = false;
    linuxCp.Scope = new ComplianceScope { SecurityCritical = true, AssignedApps = false };
    var host = new LinuxHost { Id = "h1", Name = "web01", PolicyNodeId = "pl", LastCheck = now, LastContact = now, Os = new LinuxOsInfo { Family = PackageFamily.Apt, PrettyName = "Ubuntu 24.04" },
        Updates = new() { new LinuxUpdate { Name = "openssl", Installed = "3.0.13-0ubuntu3.1", Available = "3.0.13-0ubuntu3.4", Security = true } } };
    var lin = ComplianceEngine.Assess(linuxCp, new ComplianceInput { Nodes = new[] { Policy("pl", "Servers", linux: true, cp: "cpL") }, Hosts = new[] { host }, Policies = new[] { linuxCp }, Now = now,
        Detections = Detected(("h1|linux:openssl", now.AddDays(-20))) });
    Check(lin.Endpoints.Count == 1 && lin.Endpoints[0].Apps[0].Category == UpdateCategory.OperatingSystem, "Linux: core OS packages use the operating-system deadline");
    Check(lin.Endpoints[0].Status == ComplianceStatus.NonCompliant, "Linux: an overdue security/OS update is Non-compliant");
    Check(ComplianceEngine.Assess(linuxCp, new ComplianceInput { Nodes = nodes, Clients = new[] { overdue }, Policies = new[] { linuxCp }, Now = now }).Total == 0, "a Linux-only policy ignores Windows computers");
}

// ------------------------------------------------------------------ gate (eligibility resolver)

Section("Deployment eligibility (audit only, suspended, emergency)");
{
    var nodes = new List<PolicyNode> { Policy("p1", "Workstations", cp: "cp1"), Policy("p2", "Unmanaged"), Policy("pl", "Linux", linux: true) };
    var audit = Cp("cp1", "Baseline", EnforcementMode.AuditOnly);
    var policies = new List<CompliancePolicy> { audit };
    GateResult G(DeploymentKind k, string placement = "p1", bool linux = false, string? app = null, List<EmergencySuspension>? s = null) =>
        DeploymentGate.Check(new GateRequest { Kind = k, PlacementId = placement, EndpointId = "e", Linux = linux, AppKey = app, Now = now }, nodes, policies, s ?? new());
    Check(!G(DeploymentKind.AutomaticUpdate).Allowed, "Audit Only blocks automatic updates (local schedules stay inactive)");
    Check(!G(DeploymentKind.AssignmentChange).Allowed, "Audit Only blocks automatic installs and removals");
    Check(!G(DeploymentKind.AutomaticRestart).Allowed, "Audit Only blocks automatic restarts");
    Check(!G(DeploymentKind.Rollout).Allowed, "Audit Only blocks rollout deployments");
    Check(G(DeploymentKind.Manual).Allowed, "Audit Only still allows an administrator's explicit action");
    Check(G(DeploymentKind.AutomaticUpdate, "p2").Allowed, "policies without compliance keep their own automatic updates");
    audit.Mode = EnforcementMode.Suspended;
    Check(!G(DeploymentKind.Rollout).Allowed, "Temporarily Suspended blocks remediation");
    audit.Mode = EnforcementMode.Automatic;
    Check(G(DeploymentKind.Rollout).Allowed && !G(DeploymentKind.AutomaticUpdate).Allowed, "Automatic Enforcement deploys through rollouts only (no second schedule)");
    audit.Maintenance.Install = new TimeWindow { AnyTime = false, Days = new(), StartHour = 1, EndHour = 2 };
    Check(!G(DeploymentKind.Rollout).Allowed, "a closed maintenance window blocks deployment");
    audit.Enabled = false;
    Check(G(DeploymentKind.AutomaticUpdate).Allowed, "a disabled Compliance Policy hands control back to the Operating Policy");
    audit.Enabled = true;
    audit.Maintenance.Install = new TimeWindow { AnyTime = true };

    var estate = new EmergencySuspension { Scope = SuspensionScope.Estate, Reason = "Incident" };
    var win = new EmergencySuspension { Scope = SuspensionScope.Windows, Reason = "Windows issue" };
    var app = new EmergencySuspension { Scope = SuspensionScope.Application, AppKey = "winget:google.chrome", Reason = "Bad Chrome" };
    Check(!G(DeploymentKind.Manual, s: new() { estate }).Allowed, "emergency suspension blocks manual deployments too");
    Check(!G(DeploymentKind.Rollout, s: new() { win }).Allowed && G(DeploymentKind.Manual, "pl", linux: true, s: new() { win }).Allowed, "a Windows-only suspension doesn't block Linux");
    Check(!G(DeploymentKind.Manual, app: "winget:google.chrome", s: new() { app }).Allowed && G(DeploymentKind.Manual, app: "winget:7zip.7zip", s: new() { app }).Allowed, "an application suspension doesn't block other applications");
    var both = new List<EmergencySuspension> { estate, win };
    estate.State = SuspensionState.Resumed;
    Check(!G(DeploymentKind.Manual, s: both).Allowed, "resuming one of two overlapping suspensions keeps the other in force");
}

// ------------------------------------------------------------------ server-side locking and the store

Section("Operating Policy locking (server side)");
{
    var p1 = Policy("p1", "Workstations");
    var (store, svc, dir) = Server(new ServerState { Policies = new() { p1 } });
    var err = svc.Save(Cp("cp1", "Baseline"), new() { "p1" }, false, "tester", out var cpId);
    Check(err == null && store.PoliciesSnapshot().First().CompliancePolicyId == cpId, "a new policy is created with its assignment in one step");
    var tree = store.PoliciesSnapshot();
    tree[0].Schedule.Timing = UpdateTiming.MaintenanceWindow;
    Check(store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree }, "tester")?.Contains("managed by the Compliance Policy") == true, "changing a locked setting through the API is refused");
    tree = store.PoliciesSnapshot();
    tree[0].Name = "Renamed";
    tree[0].Items.Add(new SoftwareItem { Source = PackageSource.Winget, Id = "7zip.7zip" });
    Check(store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree }, "tester") == null, "operational settings (name, software) stay editable");
    tree = store.PoliciesSnapshot();
    tree[0].CompliancePolicyId = null;
    store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree }, "tester");
    Check(store.PoliciesSnapshot()[0].CompliancePolicyId == cpId, "the tree editor can't unassign a Compliance Policy (only the assignment workflow can)");
    var original = store.PoliciesSnapshot()[0].Schedule.Timing;
    Check(original == UpdateTiming.Immediately, "the original local settings are preserved");
    Check(svc.Unassign("p1", "tester") == null && store.PoliciesSnapshot()[0].CompliancePolicyId == null, "unassigning through the workflow works");
    tree = store.PoliciesSnapshot();
    tree[0].Schedule.Timing = UpdateTiming.MaintenanceWindow;
    Check(store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree }, "tester") == null, "after unassigning, local settings are editable again");
    var linuxNode = Policy("pl", "Linux", linux: true);
    var (store2, svc2, _) = Server(new ServerState { Policies = new() { linuxNode } });
    Check(svc2.Save(Cp("cpW", "Windows only"), new() { "pl" }, false, "t", out _)?.Contains("doesn't include Linux") == true, "incompatible operating systems can't be assigned");
    Check(svc2.PoliciesSnapshot().Count == 0, "a failed create-and-assign leaves nothing behind");
    var auto = Cp("cpA", "Auto", EnforcementMode.Automatic);
    Check(svc2.Save(auto, null, false, "t", out _) != null, "Automatic Enforcement needs explicit confirmation");
    Check(svc2.Save(Cp("cpD", "Default"), null, false, "t", out var defId) == null && svc2.PoliciesSnapshot().First(p => p.Id == defId).Mode == EnforcementMode.AuditOnly, "new Compliance Policies default to Audit Only");
}

Section("Check-in gating (Windows agents) and acknowledgements");
{
    var p1 = Policy("p1", "Workstations");
    p1.Items.Add(new SoftwareItem { Source = PackageSource.Winget, Id = "7zip.7zip", Name = "7-Zip" });
    var c = Client("c1", "p1");
    c.PendingActions.Add(new AgentAction { Type = AgentActionType.Install, Item = new SoftwareItem { Source = PackageSource.Winget, Id = "Mozilla.Firefox" }, Trigger = "Admin" });
    c.PendingActions.Add(new AgentAction { Type = AgentActionType.Uninstall, Item = new SoftwareItem { Source = PackageSource.Winget, Id = "Old.App" }, Trigger = "Removed from policy Workstations" });
    var (store, svc, _) = Server(new ServerState { Policies = new() { p1 }, Clients = new() { c } });
    svc.Save(Cp("cp1", "Baseline"), new() { "p1" }, false, "t", out _);
    var me = store.Authenticate("Bearer c1:token-c1")!;
    var resp = store.CheckIn(me, new CheckInRequest { Capabilities = new() { "restrictions-1" } }, null);
    Check(!resp.Policy.AutoUpdateManaged, "Audit Only switches off the agent's automatic updates (also for older agents)");
    Check(resp.Desired.All(d => d.Id != "7zip.7zip"), "software not yet installed isn't sent for installation in Audit Only");
    Check(resp.Actions.Any(a => a.Item?.Id == "Mozilla.Firefox") && resp.Actions.All(a => a.Item?.Id != "Old.App"), "manual jobs go out; automatic removals are held");
    Check(store.ClientsSnapshot()[0].PendingActions.Any(a => a.Item?.Id == "Old.App"), "held jobs stay queued (not lost)");
    Check(resp.Restrictions?.AutomaticChangesBlocked == true && resp.Restrictions.AuthorisationMinutes == 120, "restrictions are sent with an authorisation window");
    Check(svc.AckStatuses()[0].State == "Awaiting acknowledgement", "not acknowledged until the agent confirms");
    store.CheckIn(me, new CheckInRequest { Capabilities = new() { "restrictions-1" }, RestrictionAck = resp.Restrictions!.Version }, null);
    Check(svc.AckStatuses()[0].State == "Acknowledged", "acknowledged after the agent echoes the version");
    store.CheckIn(me, new CheckInRequest(), null);
    Check(svc.AckStatuses()[0].State.StartsWith("Agent version incompatible"), "older agents are identified, never reported as acknowledging");

    svc.Suspend(new EmergencySuspension { Scope = SuspensionScope.Estate, Reason = "Test incident" }, "t");
    store.QueueAction("c1", new AgentAction { Type = AgentActionType.Install, Item = new SoftwareItem { Source = PackageSource.Winget, Id = "Notepad++.Notepad++" }, Trigger = "Admin" }, "t");
    var r2 = store.CheckIn(me, new CheckInRequest { Capabilities = new() { "restrictions-1" } }, null);
    Check(r2.Actions.All(a => a.Item?.Id != "Notepad++.Notepad++") && r2.Restrictions!.ManualChangesBlocked, "an emergency suspension holds even manual jobs");
}

Section("Emergency suspension persistence");
{
    var (store, svc, dir) = Server(new ServerState { Policies = new() { Policy("p1", "W") } });
    svc.Suspend(new EmergencySuspension { Scope = SuspensionScope.Linux, Reason = "Kernel regression" }, "t");
    var again = new ComplianceService(store, () => null, null, Path.Combine(dir, "compliance.json"));
    Check(again.ActiveSuspensions().Count == 1 && again.ActiveSuspensions()[0].Reason == "Kernel regression", "suspensions survive a server restart");
    Check(svc.Suspend(new EmergencySuspension { Scope = SuspensionScope.Estate, Reason = "" }, "t") != null, "a reason is mandatory");
    var id = again.ActiveSuspensions()[0].Id;
    Check(again.Resume(id, "t", "fixed", 2, 4) == null && again.ActiveSuspensions().Count == 0, "resuming clears only that suspension");
}

// ------------------------------------------------------------------ rollouts

Section("Deployment rings, rollouts and failure protection");
{
    var p1 = Policy("p1", "Workstations");
    var clients = Enumerable.Range(1, 6).Select(i => Client($"c{i}", "p1", Pkg("Google.Chrome", "100.0", "101.0"))).ToList();
    clients.Add(Client("c7", "p1", Pkg("7zip.7zip", "23.0", "24.0")));
    var (store, svc, _) = Server(new ServerState { Policies = new() { p1 }, Clients = clients });
    var cp = Cp("cp1", "Baseline", EnforcementMode.Automatic);
    cp.Rings = new()
    {
        new DeploymentRing { Id = "r0", Name = "Ring 0", DelayHours = 0, MinSuccess = 1, MinSamples = 1 },
        new DeploymentRing { Id = "r1", Name = "Ring 1", DelayHours = 0 },
    };
    cp.DefaultRingId = "r1";
    cp.RingAssignments = new() { new RingAssignment { Kind = RingTargetKind.Endpoint, TargetId = "c1", RingId = "r0" } };
    cp.Failure = new FailureProtection { AutoSuspend = true, MaxFailurePercent = 10, MinSample = 2, MaxFailures = 0 };
    cp.Maintenance.MaxConcurrent = 50;
    Check(svc.Save(cp, new() { "p1" }, true, "t", out _) == null, "an automatically enforced policy is created after explicit confirmation");
    await svc.EvaluateAllAsync("test");
    var snap = svc.Snapshot();
    var chrome = snap.Rollouts.First(r => r.AppId == "Google.Chrome");
    var zip = snap.Rollouts.First(r => r.AppId == "7zip.7zip");
    Check(chrome.TargetVersion == "101.0" && zip.Id != chrome.Id, "each application and version has its own rollout");
    await svc.ProcessRolloutsAsync(CancellationToken.None);
    var queued = store.ClientsSnapshot().Where(c => c.PendingActions.Any(a => a.Item?.Id == "Google.Chrome")).Select(c => c.Id).ToList();
    Check(queued.SequenceEqual(new[] { "c1" }), "only Ring 0 receives the update first");
    // Ring 0 result: success → Ring 1 may start (no observation period configured).
    var me = store.Authenticate("Bearer c1:token-c1")!;
    var resp = store.CheckIn(me, new CheckInRequest { Capabilities = new() { "restrictions-1" } }, null);
    var act = resp.Actions.First(a => a.Item?.Id == "Google.Chrome");
    Check(act.Item!.Version == "101.0", "the rollout's exact target version is deployed (no silent substitution)");
    store.ReportResults(me, new ResultReport { Results = new() { new DeploymentResult { ActionId = act.Id, Source = PackageSource.Winget, Id = "Google.Chrome", Success = true, Action = PackageAction.Upgrade } } });
    await svc.ProcessRolloutsAsync(CancellationToken.None);
    await svc.ProcessRolloutsAsync(CancellationToken.None);
    var ring1 = store.ClientsSnapshot().Where(c => c.PendingActions.Any(a => a.Item?.Id == "Google.Chrome")).Select(c => c.Id).OrderBy(x => x).ToList();
    Check(ring1.Count == 5, "after Ring 0 meets its success criteria, Ring 1 starts");
    // Two failures in Ring 1 out of two completed → 100% > 10% → pause.
    foreach (var id in new[] { "c2", "c3" })
    {
        var cl = store.Authenticate($"Bearer {id}:token-{id}")!;
        var a = store.CheckIn(cl, new CheckInRequest(), null).Actions.First(x => x.Item?.Id == "Google.Chrome");
        store.ReportResults(cl, new ResultReport { Results = new() { new DeploymentResult { ActionId = a.Id, Source = PackageSource.Winget, Id = "Google.Chrome", Success = false, Message = "Installer error 1603" } } });
        store.ReportResults(cl, new ResultReport { Results = new() { new DeploymentResult { ActionId = a.Id, Source = PackageSource.Winget, Id = "Google.Chrome", Success = false, Message = "retry" } } });
    }
    await svc.ProcessRolloutsAsync(CancellationToken.None);
    var paused = svc.Snapshot().Rollouts.First(r => r.Id == chrome.Id);
    Check(paused.Paused && paused.PauseAutomatic, "failure protection pauses the rollout automatically");
    Check(paused.FailedCount == 2, "retries don't inflate failures (distinct computers counted)");
    Check(!svc.Snapshot().Rollouts.First(r => r.Id == zip.Id).Paused, "an unrelated application's rollout is not paused");
    Check(svc.RolloutAction(chrome.Id, "resume", null, "t", "fixed") == null && !svc.Snapshot().Rollouts.First(r => r.Id == chrome.Id).Paused, "an administrator can resume a paused rollout");

    // Audit Only never deploys.
    var (store3, svc3, _) = Server(new ServerState { Policies = new() { Policy("p1", "W") }, Clients = new() { Client("c1", "p1", Pkg("Google.Chrome", "100.0", "101.0")) } });
    svc3.Save(Cp("cpA", "Audit"), new() { "p1" }, false, "t", out _);
    await svc3.EvaluateAllAsync("test");
    await svc3.ProcessRolloutsAsync(CancellationToken.None);
    Check(svc3.Snapshot().Rollouts.Count == 1 && store3.ClientsSnapshot()[0].PendingActions.Count == 0, "Audit Only identifies rollouts but never dispatches them");
    Check(svc3.Snapshot().Assessments[0].Status == ComplianceStatus.Pending, "Audit Only keeps assessing (pending within deadline)");
}

Section("Simulation is read-only and uses the production engine");
{
    var p1 = Policy("p1", "Workstations");
    var (store, svc, dir) = Server(new ServerState { Policies = new() { p1 }, Clients = new() { Client("c1", "p1", Pkg("Google.Chrome", "100.0", "101.0")) } });
    var before = File.ReadAllText(Path.Combine(dir, "state.json"));
    var proposed = Cp("new", "Proposed");
    proposed.Rings = CompliancePolicy.RingTemplate(4);
    var sim = svc.Simulate(proposed, new() { "p1" }, "t");
    Check(sim.Proposed.Total == 1 && sim.Proposed.Simulated, "an unsaved policy and a proposed assignment can be simulated");
    Check(sim.Updates == 1, "estimated remediation actions are calculated");
    Check(File.ReadAllText(Path.Combine(dir, "state.json")) == before, "simulation doesn't change Operating Policies or memberships");
    Check(svc.PoliciesSnapshot().Count == 0 && svc.Snapshot().Assessments.Count == 0 && svc.Snapshot().Rollouts.Count == 0, "simulation creates no policy, assessment or job");
    Check(store.ClientsSnapshot()[0].PendingActions.Count == 0, "simulation queues nothing on agents");
    Check(sim.Rings.Count == 4 && sim.Rings.Any(r => r.Warnings.Any(w => w.Contains("Empty ring"))), "schedule forecast flags empty rings");
    proposed.Rings[3].DelayHours = 24 * 30;
    proposed.Deadlines.Standard.Hours = 24 * 7;
    Check(svc.Simulate(proposed, new() { "p1" }, "t").Rings[3].Warnings.Any(w => w.Contains("longer than the shortest deadline")), "ring delays longer than deadlines are flagged");
}

// ------------------------------------------------------------------ folders under policies (1.0.9.1 bug fix)

Section("Folders under a policy keep their computers in that policy");
{
    // The reported case: a Linux policy with a computer, a folder created at the top level (nothing to inherit there),
    // dragged under the policy, and the computer dragged into the folder.
    var pl = Policy("pl", "Linux servers", linux: true);
    var f = Folder("f", "Web");
    f.InheritParent = false;
    var host = new LinuxHost { Id = "h1", Name = "web01", PolicyNodeId = "pl", Os = new LinuxOsInfo { Family = PackageFamily.Dnf, PrettyName = "Rocky Linux 9" } };
    var (store, _, dir) = Server(new ServerState { Policies = new() { pl, f }, LinuxHosts = new() { host } });
    var tree = store.PoliciesSnapshot();
    tree.First(n => n.Id == "f").ParentId = "pl";
    var err = store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree, Placements = new() { ["h1"] = "f" } }, "tester");
    var nodes = store.PoliciesSnapshot();
    Check(err == null, "moving the folder under the policy and the computer into it is accepted");
    Check(nodes.First(n => n.Id == "f").InheritParent, "the folder inherits the policy above it");
    Check(PolicyTree.GoverningLinuxPolicy(nodes, "f")?.Id == "pl", "a Linux computer in the folder is still governed by the Linux policy");
    Check(PolicyTree.Receives(nodes, "f", "pl"), "the policy counts the computer in its folder (not unassigned)");
    Check(ComplianceEngine.Resolve(nodes, "f", true).OperatingPolicyId == "pl", "compliance resolves the same Operating Policy");

    // Deeper: a sub-folder (also created elsewhere) inside that folder.
    tree = store.PoliciesSnapshot();
    var g = Folder("g", "Databases");
    g.InheritParent = false;
    g.ParentId = "f";
    tree.Add(g);
    store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree, Placements = new() { ["h1"] = "g" } }, "tester");
    nodes = store.PoliciesSnapshot();
    Check(PolicyTree.GoverningLinuxPolicy(nodes, "g")?.Id == "pl" && PolicyTree.Receives(nodes, "g", "pl"), "folders at any depth below the policy keep it");

    // A folder with its own policy inside may deliberately not inherit: left alone.
    tree = store.PoliciesSnapshot();
    var own = Folder("o", "Lab");
    own.InheritParent = false;
    own.ParentId = "pl";
    var inner = Policy("pi", "Lab servers", linux: true, parent: "o");
    tree.Add(own);
    tree.Add(inner);
    store.ApplyPolicyTree(new PolicyTreeUpdate { Nodes = tree }, "tester");
    Check(!store.PoliciesSnapshot().First(n => n.Id == "o").InheritParent, "a folder with its own policy inside keeps 'don't inherit'");

    // Windows, and an empty policy (no software yet) still counts its computers.
    var pw = Policy("pw", "Office");
    var fw = Folder("fw", "Finance");
    fw.InheritParent = false;
    fw.ParentId = "pw";
    PolicyTree.ReattachFolders(new List<PolicyNode> { pw, fw });
    Check(fw.InheritParent && PolicyTree.Receives(new List<PolicyNode> { pw, fw }, "fw", "pw"), "Windows: a computer in a folder under an empty policy is in that policy");

    // Already-broken trees are repaired when the server starts.
    var broken = new ServerState { Policies = new() { Policy("p", "Servers", linux: true), Folder("b", "Sorted", "p") }, SchemaVersion = 3 };
    broken.Policies[1].InheritParent = false;
    var bdir = TempDir();
    Json.WriteFile(Path.Combine(bdir, "state.json"), broken);
    var repaired = new ServerStore(Path.Combine(bdir, "state.json")).PoliciesSnapshot();
    Check(repaired.First(n => n.Id == "b").InheritParent, "a folder cut off from its policy is repaired at start-up");
}

// ------------------------------------------------------------------ troubleshooting, recheck and run modes (1.0.9.1)

Section("Troubleshooting: why a deployment failed");
{
    var vc = Troubleshooter.Diagnose(PackageSource.Winget, unchecked((int)0xC0000135), "winget exited with 0xC0000135.");
    Check(vc.Code == ProblemCode.VcRuntimeMissing && vc.AutoFix && vc.Fix == FixAction.InstallVcRuntime, "0xC0000135 = Visual C++ runtime missing, fixed automatically");
    Check(Troubleshooter.Diagnose(PackageSource.Winget, -1, "winget exited with 0xC0000135.").Code == ProblemCode.VcRuntimeMissing, "recognised from the message of older agents too");
    Check(Troubleshooter.Diagnose(PackageSource.Winget, -1073741515, "").Code == ProblemCode.VcRuntimeMissing, "recognised from the signed exit code");
    Check(Troubleshooter.Diagnose(PackageSource.Winget, unchecked((int)0x8A150014), "No package found matching input criteria.").Code == ProblemCode.PackageNotFound, "package not found");
    Check(Troubleshooter.Diagnose(PackageSource.Winget, 1618, "").Code == ProblemCode.InstallInProgress, "1618 = another installation in progress");
    Check(Troubleshooter.Diagnose(PackageSource.Winget, unchecked((int)0xC0000142), "").Fix == FixAction.UseHybridMode, "0xC0000142 suggests Hybrid run mode");
    Check(Troubleshooter.Diagnose(PackageSource.Winget, 1234567, "something odd").Code == ProblemCode.Unknown, "unknown failures are labelled as such (not guessed)");
    Check(Enum.GetValues<ProblemCode>().All(c => Troubleshooter.Describe(c).Why.Length > 0 && Troubleshooter.Describe(c).WhatToDo.Length > 0), "every cause explains why and what to do");
}

Section("Recheck re-applies policies to computers in folders below");
{
    var p1 = Policy("p1", "Office");
    p1.Items.Add(new SoftwareItem { Source = PackageSource.Winget, Id = "Mozilla.Firefox", Name = "Firefox" });
    var f1 = Folder("f1", "Finance", "p1");
    var oldAgent = Client("c1", "f1");
    oldAgent.AgentVersion = "1.0.9";
    var newAgent = Client("c2", "f1");
    newAgent.Capabilities = new() { "actions-2", "runmode-1" };
    var other = Client("c3", "p9");
    var pl = Policy("pl", "Servers", linux: true);
    var host = new LinuxHost { Id = "h1", Name = "web01", PolicyNodeId = "pl" };
    var (store, _, _) = Server(new ServerState { Policies = new() { p1, f1, pl, Policy("p9", "Other") }, Clients = new() { oldAgent, newAgent, other }, LinuxHosts = new() { host } });
    var outcome = store.Recheck(new[] { "p1" }, Array.Empty<string>(), "tester");
    var clients = store.ClientsSnapshot();
    Check(clients.First(c => c.Id == "c1").PendingActions.Any(a => a.Type == AgentActionType.Install && a.Item?.Id == "Mozilla.Firefox" && a.Trigger == "Recheck by tester"),
        "older agent: the missing app is queued for installation (no need to re-add it to the policy)");
    Check(clients.First(c => c.Id == "c2").PendingActions.Any(a => a.Type == AgentActionType.Recheck), "1.0.9.1 agent: told to re-apply its policy");
    Check(clients.First(c => c.Id == "c3").PendingActions.Count == 0, "computers outside the policy are left alone");
    Check(outcome.Agents == 1 && outcome.OlderAgents == 1 && outcome.LinuxHostIds.Count == 0, "Recheck covers folders at any depth below the policy");
    Check(store.Recheck(new[] { "pl" }, Array.Empty<string>(), "tester").LinuxHostIds.SequenceEqual(new[] { "h1" }), "Linux computers in the policy are checked");

    var me1 = store.Authenticate("Bearer c1:token-c1")!;
    var r1 = store.CheckIn(me1, new CheckInRequest(), null);
    Check(r1.Actions.All(a => a.Type != AgentActionType.Recheck), "new job types are never sent to agents that can't read them");
    var me2 = store.Authenticate("Bearer c2:token-c2")!;
    var r2 = store.CheckIn(me2, new CheckInRequest { Capabilities = new() { "actions-2", "runmode-1" } }, null);
    Check(r2.Actions.Any(a => a.Type == AgentActionType.Recheck), "…and are sent to agents that can");

    // A failure with 0xC0000135: explained, recorded on the computer, with a Fix it suggestion.
    var notes = new List<NotificationItem>();
    store.NotifyItem = notes.Add;
    store.ReportResults(me1, new ResultReport { Results = new() { new DeploymentResult { Source = PackageSource.Winget, Id = "Mozilla.Firefox", Name = "Mozilla Firefox (en-US)", Action = PackageAction.Install, Success = false, ExitCode = -1, Message = "winget exited with 0xC0000135." } } });
    Check(notes.Count == 1 && notes[0].Cause == "VcRuntimeMissing" && notes[0].Fix == "InstallVcRuntime" && notes[0].Body.Contains("Why:") && notes[0].ClientId == "c1",
        "the failure notification says why, what to do, and which computer and package (for Retry and Fix it)");
    Check(store.ClientsSnapshot().First(c => c.Id == "c1").Problems.Any(p => p.Code == "VcRuntimeMissing"), "the problem is recorded on the computer");

    var fixOld = store.QueueFix(new[] { "c1" }, FixAction.InstallVcRuntime, "tester");
    Check(store.ClientsSnapshot().First(c => c.Id == "c1").PendingActions.Any(a => a.Type == AgentActionType.UpdateAgent) && fixOld[0].Contains("updated"),
        "Fix it on an older agent updates the agent (which then fixes it by itself)");
    store.QueueFix(new[] { "c2" }, FixAction.InstallVcRuntime, "tester");
    Check(store.ClientsSnapshot().First(c => c.Id == "c2").PendingActions.Any(a => a.Type == AgentActionType.Remediate && a.Fix == "InstallVcRuntime"), "Fix it on a 1.0.9.1 agent queues the fix");
    Check(store.Retry("c1", PackageSource.Winget, "Mozilla.Firefox", PackageAction.Install, "tester") == null
          && store.ClientsSnapshot().First(c => c.Id == "c1").PendingActions.Count(a => a.Trigger == "Retry by tester") == 1, "Retry queues the failed job again");
}

Section("Agent run mode: server and workstation");
{
    var cfg = new SoftwareCentre.Core.Agent.AgentConfig();
    Check(cfg.EffectiveRunMode() == (AgentRunMode.System, "default"), "System by default");
    cfg.ServerRunMode = AgentRunMode.Hybrid; cfg.ServerRunModeAt = now.AddHours(-1);
    Check(cfg.EffectiveRunMode() == (AgentRunMode.Hybrid, "server"), "the server's choice applies");
    cfg.LocalRunMode = AgentRunMode.UserSession; cfg.LocalRunModeAt = now;
    Check(cfg.EffectiveRunMode() == (AgentRunMode.UserSession, "workstation"), "a newer change on the workstation wins");
    cfg.ServerRunModeAt = now.AddMinutes(1);
    Check(cfg.EffectiveRunMode().Mode == AgentRunMode.Hybrid, "a newer change on the server wins");
    cfg.ServerRunModeAt = now.AddHours(-5); cfg.RunModeLocked = true;
    Check(cfg.EffectiveRunMode() == (AgentRunMode.Hybrid, "server"), "when the server locks it, the workstation can't override it");

    var (store, _, _) = Server(new ServerState { Policies = new() { Policy("p1", "Office") }, Clients = new() { Client("c1", "p1") } });
    store.SetRunMode(new[] { "c1" }, AgentRunMode.Hybrid, true, "tester");
    var resp = store.CheckIn(store.Authenticate("Bearer c1:token-c1")!, new CheckInRequest { RunMode = AgentRunMode.Hybrid, RunModeSource = "server" }, null);
    Check(resp.RunMode == AgentRunMode.Hybrid && resp.RunModeLocked && resp.RunModeSetAt != null, "the server sends its run mode and lock to the agent");
    Check(store.ClientsSnapshot()[0].ReportedRunMode == AgentRunMode.Hybrid && store.ClientsSnapshot()[0].RunModeSource == "server", "the agent's mode in effect is shown on the server");
}

// ------------------------------------------------------------------ the four independent states

Section("Four independent states");
{
    var outcome = new Rollout { State = RolloutState.WaitingForRing };
    var assessment = new EndpointAssessment { Status = ComplianceStatus.NonCompliant };
    var policy = new CompliancePolicy { Mode = EnforcementMode.Automatic };
    var suspension = new EmergencySuspension { Scope = SuspensionScope.Estate, Reason = "x" };
    Check(assessment.Status == ComplianceStatus.NonCompliant && policy.Mode == EnforcementMode.Automatic && outcome.State == RolloutState.WaitingForRing && suspension.IsActive,
        "compliance status, enforcement mode, rollout state and suspension are separate values and can all hold at once");
}

Console.WriteLine($"\n{passed} passed, {failures} failed.");
return failures == 0 ? 0 : 1;
