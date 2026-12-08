using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SoftwareCentre.Core.Compliance;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// One Compliance Policy: its four independent states (compliance, enforcement mode, rollouts, suspension), the
/// computers it assesses, the Operating Policies it's assigned to, rollouts, exceptions and history.
/// </summary>
public sealed class CompliancePolicyView : DockPanel
{
    readonly string _id;
    readonly StackPanel _header = new();
    readonly TabControl _tabs = new() { Margin = new Thickness(0, 12, 0, 0) };
    readonly StackPanel _overview = new();
    readonly DockPanel _computers = new();
    readonly StackPanel _linked = new();
    readonly DockPanel _rollouts = new();
    readonly DockPanel _exceptions = new();
    readonly StackPanel _history = new();
    readonly DataGrid _endpointGrid = CUi.Grid(("Computer", "Name", 150), ("OS", "Os", 70), ("Status", "Status", 105), ("Overdue", "Overdue", 70), ("Outstanding", "Outstanding", 85),
        ("Ring", "Ring", 150), ("Operating Policy", "Policy", 140), ("Last check-in", "CheckIn", 100), ("Why", "Reason", 0));
    readonly ComboBox _endpointFilter = CUi.Combo(new[] { "All computers", "Non-compliant", "Pending", "Unknown or not evaluated", "Compliant", "Exempt" }, 0, 200);
    readonly DataGrid _rolloutGrid = CUi.Grid(("Application", "App", 170), ("Version", "Version", 110), ("Provider", "Provider", 80), ("State", "State", 130), ("Rings", "Rings", 200),
        ("Done", "Done", 90), ("Found", "Found", 95), ("Note", "Note", 0));
    readonly CheckBox _showClosed = new() { Content = "Show finished", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    readonly DataGrid _exceptionGrid = CUi.Grid(("Exception", "What", 220), ("Reason", "Reason", 0), ("Approved by", "By", 120), ("Expires", "Expires", 120), ("Ticket", "Ticket", 90), ("State", "State", 80));
    string _signature = "";

    public sealed record EndpointRow(EndpointAssessment E, string Name, string Os, string Status, int Overdue, int Outstanding, string Ring, string Policy, string CheckIn, string Reason);
    public sealed record RolloutRow(Rollout R, string App, string Version, string Provider, string State, string Rings, string Done, string Found, string Note);
    public sealed record ExceptionRow(ComplianceException X, string What, string Reason, string By, string Expires, string Ticket, string State);

    public CompliancePolicyView(string policyId)
    {
        _id = policyId;
        DockPanel.SetDock(_header, Dock.Top);
        Children.Add(_header);
        _tabs.Items.Add(new TabItem { Header = "Overview", Content = new ScrollViewer { Content = _overview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 10, 6, 0) } });
        _tabs.Items.Add(new TabItem { Header = "Computers", Content = _computers });
        _tabs.Items.Add(new TabItem { Header = "Operating Policies", Content = new ScrollViewer { Content = _linked, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 10, 6, 0) } });
        _tabs.Items.Add(new TabItem { Header = "Rollouts", Content = _rollouts });
        _tabs.Items.Add(new TabItem { Header = "Exceptions", Content = _exceptions });
        _tabs.Items.Add(new TabItem { Header = "History", Content = new ScrollViewer { Content = _history, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 10, 6, 0) } });
        Children.Add(_tabs);
        BuildComputersTab();
        BuildRolloutsTab();
        BuildExceptionsTab();
        ComplianceContext.Changed += OnChanged;
        Unloaded += (_, _) => ComplianceContext.Changed -= OnChanged;
        Loaded += (_, _) => { ComplianceContext.Changed -= OnChanged; ComplianceContext.Changed += OnChanged; };
        Render(force: true);
    }

    CompliancePolicy? Policy => ComplianceContext.Policy(_id);
    PolicyAssessment? Assessment => ComplianceContext.Assessment(_id);
    List<PolicyNode> Nodes => ServerContext.Snapshot?.Policies ?? new();

    void OnChanged() => Dispatcher.BeginInvoke(() => Render());

    void Render(bool force = false)
    {
        var p = Policy;
        var snap = ComplianceContext.Snapshot;
        var sig = Core.Util.Json.Serialize(new { p, a = Assessment?.At, r = snap?.Rollouts.Where(r => r.PolicyId == _id).Select(r => r.State.ToString() + r.Succeeded + r.FailedCount + r.Paused), x = snap?.Exceptions.Count, s = snap?.Suspensions.Count(s => s.IsActive) });
        if (!force && sig == _signature) return;
        _signature = sig;
        if (p == null)
        {
            _header.Children.Clear();
            _header.Children.Add(CUi.Text("This Compliance Policy no longer exists.", 14));
            _tabs.Visibility = Visibility.Collapsed;
            return;
        }
        _tabs.Visibility = Visibility.Visible;
        RenderHeader(p);
        RenderOverview(p);
        RenderComputers();
        RenderLinked(p);
        RenderRollouts();
        RenderExceptions();
        RenderHistory(p);
    }

    /// <summary>Suspensions that cover this policy's computers (estate, platform or this policy).</summary>
    List<EmergencySuspension> Suspensions(CompliancePolicy p) => ComplianceContext.ActiveSuspensions.Where(s => s.Scope switch
    {
        SuspensionScope.Estate => true,
        SuspensionScope.Windows => p.IncludeWindows,
        SuspensionScope.Linux => p.IncludeLinux,
        SuspensionScope.CompliancePolicy or SuspensionScope.Ring => s.TargetId == p.Id,
        _ => false,
    }).ToList();

    // ------------------------------------------------------------------ header

    void RenderHeader(CompliancePolicy p)
    {
        _header.Children.Clear();
        var top = new DockPanel();
        var badge = CUi.Badge("COMPLIANCE POLICY", "info", "");
        DockPanel.SetDock(badge, Dock.Right);
        top.Children.Add(badge);
        top.Children.Add(CUi.Muted($"{p.Code} · {p.Platforms} · revision {p.Revision}{(p.Owner != null ? $" · owner {p.Owner}" : "")}{(p.Reference != null ? $" · {p.Reference}" : "")}", 12));
        _header.Children.Add(top);
        var name = CUi.Text(p.Name, 20, true, margin: new Thickness(0, 6, 0, 2));
        _header.Children.Add(name);
        if (p.Description != null) _header.Children.Add(CUi.Muted(p.Description, 12.5));

        // The four independent states, side by side.
        var a = Assessment;
        var rollouts = ComplianceContext.Snapshot?.Rollouts.Where(r => r.PolicyId == p.Id && !r.IsClosed).ToList() ?? new();
        var suspended = Suspensions(p);
        var states = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var status = a?.Status ?? ComplianceStatus.NotEvaluated;
        states.Children.Add(CUi.Badge($"Compliance: {ComplianceContext.StatusText(status)}{(a?.Percent is { } pc ? $" ({pc:0.#}%)" : "")}", ComplianceContext.StatusTone(status), ComplianceContext.StatusGlyph(status), "Compliance status: whether the computers meet the policy's requirements"));
        states.Children.Add(CUi.Badge($"Mode: {ComplianceContext.ModeText(p.Mode)}{(p.Enabled ? "" : " (policy disabled)")}", p.Enabled ? ComplianceContext.ModeTone(p.Mode) : "neutral", null, "Enforcement mode: what the policy does about what it finds"));
        var paused = rollouts.Count(r => r.Paused);
        states.Children.Add(CUi.Badge(rollouts.Count == 0 ? "Rollouts: none active" : $"Rollouts: {rollouts.Count} active{(paused > 0 ? $", {paused} paused" : "")}", paused > 0 ? "warning" : rollouts.Count > 0 ? "info" : "neutral", null, "Rollout status: updates being deployed through the rings"));
        states.Children.Add(CUi.Badge(suspended.Count == 0 ? "Not suspended" : $"SUSPENDED: {suspended[0].Describe}", suspended.Count == 0 ? "neutral" : "danger", suspended.Count == 0 ? null : "", "Suspension status: emergency suspensions that cover this policy"));
        _header.Children.Add(states);

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(CUi.Button("Edit…", async () => { await ComplianceWizard.RunAsync(Policy); Render(force: true); }, "PrimaryButton", "Change the policy in the wizard (with simulation)"));
        actions.Children.Add(CUi.Button("Simulate", async () =>
        {
            var current = Policy;
            if (current == null) return;
            var sim = await ServerContext.GetAsync(c => c.SimulateComplianceAsync(new SimulateRequest { Policy = current, AssignTo = null }));
            if (sim != null) SimulationView.Open(sim);
        }, tip: "Read-only: what this policy would do now"));
        actions.Children.Add(CUi.Button("Change mode…", async () => await ChangeModeAsync(), tip: "Audit Only, Automatic Enforcement or Temporarily Suspended"));
        actions.Children.Add(CUi.Button(p.Enabled ? "Disable" : "Enable", async () => await SetEnabledAsync(!p.Enabled)));
        actions.Children.Add(CUi.Button("Assess now", async () =>
        {
            await ComplianceContext.RunAsync(c => c.EvaluateComplianceAsync());
            MainWindow.Current?.Activity?.Show();
        }, tip: "Re-run the compliance assessment (it also runs every 10 minutes and after changes)"));
        actions.Children.Add(CUi.Button("Clone…", async () => await CloneAsync()));
        actions.Children.Add(CUi.Button("Rename…", async () => await RenameAsync()));
        actions.Children.Add(CUi.Button("Delete…", async () => await DeleteAsync(), "DangerButton"));
        _header.Children.Add(actions);
    }

    async Task ChangeModeAsync()
    {
        var p = Policy;
        if (p == null) return;
        var form = new FormDialog(CUi.Owner, "Enforcement mode", $"Current mode: {ComplianceContext.ModeText(p.Mode)}. Compliance is assessed and reported in every mode.", "Change mode")
            .Choice("mode", "Mode", new[]
            {
                ("Audit Only — report; deploy nothing automatically", EnforcementMode.AuditOnly),
                ("Automatic Enforcement — deploy through the rings", EnforcementMode.Automatic),
                ("Temporarily Suspended — report; hold remediation", EnforcementMode.Suspended),
            }, p.Mode)
            .Text("reason", "Reason", required: false, help: "Recorded in the policy history and the audit log")
            .Check("confirm", "I understand Automatic Enforcement installs, updates, may remove software and restarts computers on its own.");
        form.Validate(f => f.V<EnforcementMode>("mode") == EnforcementMode.Automatic && !f.B("confirm") ? "Tick the confirmation to switch to Automatic Enforcement." : null);
        if (!form.ShowForm()) return;
        var mode = form.V<EnforcementMode>("mode");
        if (mode == p.Mode) return;
        if (mode == EnforcementMode.Automatic)
        {
            var sim = await ServerContext.GetAsync(c => c.SimulateComplianceAsync(new SimulateRequest { Policy = WithMode(p, mode), AssignTo = null }));
            if (sim != null && !Ui.Confirm("Switch to Automatic Enforcement", $"Simulation: {sim.Proposed.Total} computer(s); about {sim.Updates} update(s), {sim.Installs} install(s) and {sim.Removals} removal(s) would be deployed through the rings, " +
                                                                              $"and up to {sim.Restarts} restart(s).\n\nSwitch \"{p.Name}\" to Automatic Enforcement?", "Switch", danger: true)) return;
        }
        await ComplianceContext.RunAsync(c => c.SetComplianceModeAsync(p.Id, new ModeRequest { Mode = mode, Confirm = form.B("confirm"), Reason = string.IsNullOrWhiteSpace(form.S("reason")) ? null : form.S("reason") }));
        Render(force: true);
    }

    static CompliancePolicy WithMode(CompliancePolicy p, EnforcementMode m) { var c = p.Clone(); c.Mode = m; return c; }

    async Task SetEnabledAsync(bool enabled)
    {
        var p = Policy;
        if (p == null) return;
        if (!enabled && !Ui.Confirm("Disable Compliance Policy", $"Disable \"{p.Name}\"? It stays assigned, but stops controlling its Operating Policies: their own update settings apply again until it's enabled.", "Disable")) return;
        if (enabled && !Ui.Confirm("Enable Compliance Policy", $"Enable \"{p.Name}\"? It takes control of the update settings of the Operating Policies it's assigned to ({ComplianceContext.ModeText(p.Mode)}).", "Enable")) return;
        await ComplianceContext.RunAsync(c => c.SetComplianceEnabledAsync(p.Id, enabled));
        Render(force: true);
    }

    async Task CloneAsync()
    {
        var p = Policy;
        if (p == null) return;
        var form = new FormDialog(CUi.Owner, "Clone Compliance Policy", "The copy starts in Audit Only and isn't assigned to anything.", "Clone").Text("name", "Name", $"{p.Name} (copy)", required: true);
        if (!form.ShowForm()) return;
        string? id = null;
        if (await ComplianceContext.RunAsync(async c => id = await c.CloneCompliancePolicyAsync(p.Id, form.S("name").Trim())) && id != null) PoliciesPage.RequestSelectCompliance(id);
    }

    async Task RenameAsync()
    {
        var p = Policy;
        if (p == null) return;
        var form = new FormDialog(CUi.Owner, "Rename Compliance Policy", null, "Rename").Text("name", "Name", p.Name, required: true);
        if (!form.ShowForm()) return;
        await ComplianceContext.RunAsync(c => c.RenameCompliancePolicyAsync(p.Id, form.S("name").Trim()));
        Render(force: true);
    }

    async Task DeleteAsync()
    {
        var p = Policy;
        if (p == null) return;
        var linked = Nodes.Where(n => n.CompliancePolicyId == p.Id).ToList();
        if (linked.Count > 0)
        {
            Ui.Info("Delete Compliance Policy", $"\"{p.Name}\" is assigned to {string.Join(", ", linked.Select(n => n.Name))}. Unassign it from those Operating Policies first (their own settings then apply again).");
            return;
        }
        if (!Ui.Confirm("Delete Compliance Policy", $"Delete \"{p.Name}\"? Its rollouts are cancelled. Its history and audit records are kept.", "Delete", danger: true)) return;
        if (await ComplianceContext.RunAsync(c => c.DeleteCompliancePolicyAsync(p.Id))) PoliciesPage.RequestSelectCompliance(null);
    }

    // ------------------------------------------------------------------ overview

    void RenderOverview(CompliancePolicy p)
    {
        _overview.Children.Clear();
        var a = Assessment;
        var engine = ComplianceContext.Snapshot;
        if (!p.Enabled)
            _overview.Children.Add(CUi.Notice("warning", "", CUi.Text("This policy is disabled: it's still assessed, but it doesn't control its Operating Policies — their own update settings apply.", 12.5), new Thickness(0, 0, 0, 10)));
        foreach (var s in Suspensions(p))
            _overview.Children.Add(CUi.Notice("danger", "", CUi.Text($"Deployments suspended: {s.Describe} since {s.At:ddd d MMM HH:mm} by {s.By} — {s.Reason}", 12.5), new Thickness(0, 0, 0, 10)));

        var tiles = new UniformGrid { Rows = 1, Margin = new Thickness(0, 0, 0, 12) };
        void Tile(string label, string value, string tone, string tip)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 0), ToolTip = tip };
            sp.Children.Add(CUi.Muted(label, 11.5));
            sp.Children.Add(CUi.Text(value, 22, true, CUi.ToneKeys(tone).Strong));
            tiles.Children.Add(sp);
        }
        Tile("Compliance", ComplianceContext.Percent(a?.Percent), a?.Status is ComplianceStatus.NonCompliant ? "danger" : a?.Status == ComplianceStatus.Compliant ? "success" : "neutral", "Compliant ÷ computers in scope (exempt computers excluded). Unknown and not-evaluated computers count against it.");
        Tile("Coverage", ComplianceContext.Percent(a?.Coverage), "neutral", "Share of computers with current information");
        Tile("Compliant", (a?.Compliant ?? 0).ToString(), "success", "");
        Tile("Pending", (a?.Pending ?? 0).ToString(), "warning", "Outstanding requirements within their deadlines");
        Tile("Non-compliant", (a?.NonCompliant ?? 0).ToString(), "danger", "Past a deadline, or a prohibited or wrong version");
        Tile("Unknown", (a?.Unknown ?? 0).ToString(), "neutral", "Offline or stale information: compliance can't be confirmed");
        Tile("Not evaluated", (a?.NotEvaluated ?? 0).ToString(), "neutral", "No inventory yet");
        Tile("Exempt", (a?.Exempt ?? 0).ToString(), "info", "Covered by an approved exception");
        _overview.Children.Add(tiles);
        _overview.Children.Add(CUi.Muted(a == null
            ? "Not assessed yet. Assessment runs every 10 minutes and after changes; use Assess now to run it immediately."
            : $"Assessed {Ui.Relative(a.At)} (revision {a.Revision}) · engine: {engine?.EngineStatus}{(engine?.LastError != null ? $" · last error: {engine.LastError}" : "")}", 12, new Thickness(0, 0, 0, 10)));

        var settings = new StackPanel();
        void Line(string label, string value) => settings.Children.Add(CUi.Field(label, CUi.Text(value, 12.5), labelWidth: 170));
        Line("Deadlines", string.Join(" · ", new[] { ("Security", p.Deadlines.Security), ("Standard", p.Deadlines.Standard), ("Major", p.Deadlines.Major), ("Operating system", p.Deadlines.OperatingSystem) }
            .Where(x => x.Item2.Enabled).Select(x => $"{x.Item1} {DeadlineRule.Describe(x.Item2.Hours)}")) + $" · from {p.Deadlines.Basis switch { DeadlineBasis.Approval => "approval", DeadlineBasis.PublicationDate => "publication (falls back to first detection)", _ => "first detection" }}");
        Line("Scope", string.Join(", ", new[] { p.Scope.AssignedApps ? "assigned software" : null, p.Scope.AllInstalled ? "all updatable software" : null, p.Scope.SecurityCritical ? "security-critical software" : null, p.Scope.OperatingSystem ? "Linux OS packages" : null }.Where(x => x != null))
                      + (p.Scope.Rules.Count > 0 ? $" · rules: {string.Join(", ", p.Scope.Rules.Take(6).Select(r => $"{r.DisplayName} ({r.Behaviour})"))}{(p.Scope.Rules.Count > 6 ? "…" : "")}" : ""));
        Line("Rings", string.Join(" → ", p.Rings.Select(r => $"{r.Name}{(r.DelayHours > 0 ? $" +{DeadlineRule.Describe(r.DelayHours)}" : "")}{(r.ManualPromotion ? " (manual)" : "")}")));
        Line("Maintenance", $"install {p.Maintenance.Install.Describe()} · restart {p.Maintenance.Restart.Describe()}{(p.IncludeLinux ? $" · download {p.Maintenance.Download.Describe()}" : "")} · {p.Maintenance.MaxConcurrent} at a time · {(p.Maintenance.TimeZoneId ?? "server time")}");
        Line("Failure protection", p.Failure.AutoSuspend ? $"pause a rollout above {p.Failure.MaxFailurePercent:0.#}% failures (after {p.Failure.MinSample}){(p.Failure.MaxFailures > 0 ? $" or {p.Failure.MaxFailures} failed computers" : "")}" : "off");
        Line("Availability", $"offline after {p.Availability.MaxCheckInHours} h · inventory stale after {p.Availability.MaxInventoryHours} h · offline computers are {(p.Availability.Offline == UnavailableHandling.Unknown ? "Unknown" : "Non-compliant")}");
        _overview.Children.Add(CUi.Box(settings, "SurfaceAltBrush"));

        // Overdue requirements across computers, most common first.
        var overdue = a?.Endpoints.SelectMany(e => e.Apps.Where(x => x.Status == ComplianceStatus.NonCompliant)).GroupBy(x => x.Name).OrderByDescending(g => g.Count()).Take(8).ToList() ?? new();
        if (overdue.Count > 0)
        {
            _overview.Children.Add(CUi.Heading("Most common overdue requirements"));
            foreach (var g in overdue) _overview.Children.Add(CUi.Text($"{g.Key} — {g.Count()} computer(s)", 12.5, margin: new Thickness(0, 0, 0, 2)));
        }
    }

    // ------------------------------------------------------------------ computers

    void BuildComputersTab()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 8) };
        bar.Children.Add(_endpointFilter);
        _endpointFilter.Margin = new Thickness(0, 0, 8, 0);
        _endpointFilter.SelectionChanged += (_, _) => RenderComputers();
        bar.Children.Add(CUi.Button("Details…", () => OpenSelectedEndpoint()));
        bar.Children.Add(CUi.Button("Refresh inventory", async () =>
        {
            var ids = SelectedEndpoints().Select(e => e.EndpointId).ToList();
            if (ids.Count == 0) { Ui.Info("Refresh inventory", "Select one or more computers."); return; }
            await ComplianceContext.RunAsync(c => c.RefreshInventoryAsync(ids));
            MainWindow.Current?.Activity?.Show();
        }, tip: "Read-only: Windows agents send their inventory; Linux computers are checked without installing anything"));
        bar.Children.Add(CUi.Button("Set ring…", async () => await SetRingAsync()));
        bar.Children.Add(CUi.Button("Add exception…", async () => await AddExceptionAsync(SelectedEndpoints().FirstOrDefault())));
        bar.Children.Add(CUi.Button("Export CSV…", () => ExportEndpoints()));
        DockPanel.SetDock(bar, Dock.Top);
        _computers.Children.Add(bar);
        _endpointGrid.MouseDoubleClick += (_, _) => OpenSelectedEndpoint();
        _computers.Children.Add(_endpointGrid);
    }

    List<EndpointAssessment> SelectedEndpoints() => _endpointGrid.SelectedItems.OfType<EndpointRow>().Select(r => r.E).ToList();

    void OpenSelectedEndpoint()
    {
        if (_endpointGrid.SelectedItem is EndpointRow r) EndpointComplianceView.Open(r.E.EndpointId);
    }

    void RenderComputers()
    {
        var a = Assessment;
        var list = (a?.Endpoints ?? new()).Where(e => _endpointFilter.SelectedIndex switch
        {
            1 => e.Status == ComplianceStatus.NonCompliant,
            2 => e.Status == ComplianceStatus.Pending,
            3 => e.Status is ComplianceStatus.Unknown or ComplianceStatus.NotEvaluated,
            4 => e.Status == ComplianceStatus.Compliant,
            5 => e.Status == ComplianceStatus.Exempt,
            _ => true,
        }).OrderByDescending(e => e.Status == ComplianceStatus.NonCompliant).ThenByDescending(e => e.Overdue).ThenBy(e => e.Name);
        _endpointGrid.ItemsSource = list.Select(e => new EndpointRow(e, e.Name, e.Linux ? "Linux" : "Windows", ComplianceContext.StatusText(e.Status), e.Overdue, e.Outstanding,
            $"{e.RingName}{(e.RingSource != null ? $" ({e.RingSource})" : "")}", e.OperatingPolicyName ?? "", e.LastCheckIn is { } t ? Ui.Relative(t) : "never", e.Reason)).ToList();
    }

    void ExportEndpoints()
    {
        var a = Assessment;
        var p = Policy;
        if (a == null || p == null) return;
        CUi.ExportCsv($"compliance-{p.Code}-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            "Computer,OS,Status,Overdue,Outstanding,Ring,Operating policy,Last check-in,Last inventory,Reason,Application,Requirement status,Installed,Target,Due,Explanation",
            a.Endpoints.SelectMany(e => (e.Apps.Count == 0 ? new List<AppAssessment?> { null } : e.Apps.Cast<AppAssessment?>().ToList()).Select(x => string.Join(",",
                CUi.Csv(e.Name), e.Linux ? "Linux" : "Windows", ComplianceContext.StatusText(e.Status), e.Overdue, e.Outstanding, CUi.Csv(e.RingName), CUi.Csv(e.OperatingPolicyName),
                e.LastCheckIn?.ToString("O"), e.LastInventory?.ToString("O"), CUi.Csv(e.Reason), CUi.Csv(x?.Name), x == null ? "" : ComplianceContext.StatusText(x.Status), CUi.Csv(x?.Installed), CUi.Csv(x?.Target),
                x?.DueAt?.ToString("O"), CUi.Csv(x?.Explanation)))));
    }

    async Task SetRingAsync()
    {
        var p = Policy;
        var selected = SelectedEndpoints();
        if (p == null || selected.Count == 0) { Ui.Info("Set ring", "Select one or more computers."); return; }
        var options = new List<(string, string?)> { ("Use the folder / policy / default ring", null) };
        options.AddRange(p.Rings.Select(r => (r.Name, (string?)r.Id)));
        var form = new FormDialog(CUi.Owner, "Deployment ring", $"{selected.Count} computer(s). A computer's own ring beats its folder's and Operating Policy's.", "Set ring").Choice("ring", "Ring", options, null);
        if (!form.ShowForm()) return;
        var ring = form.V<string?>("ring");
        foreach (var e in selected)
            if (!await ComplianceContext.RunAsync(c => c.SetComplianceRingAsync(p.Id, new RingRequest { EndpointId = e.EndpointId, RingId = ring }))) break;
    }

    // ------------------------------------------------------------------ linked Operating Policies

    void RenderLinked(CompliancePolicy p)
    {
        _linked.Children.Clear();
        var nodes = Nodes;
        var linked = nodes.Where(n => n.CompliancePolicyId == p.Id).ToList();
        _linked.Children.Add(CUi.Muted(linked.Count == 0
            ? "Not assigned to any Operating Policy: it assesses nothing and controls nothing."
            : $"Assigned to {linked.Count} Operating Polic{(linked.Count == 1 ? "y" : "ies")}. While this policy is enabled it controls their update settings: {string.Join("; ", ComplianceEngine.LockedSettings)}.", 12.5, new Thickness(0, 0, 0, 10)));
        foreach (var n in linked.OrderBy(n => n.Name))
        {
            var row = new DockPanel();
            var buttons = CUi.Row(
                CUi.Button("Open", () => PoliciesPage.RequestSelect(n.Id)),
                CUi.Button("Unassign…", async () => await PoliciesPage.UnassignAsync(n)));
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            var computers = Assessment?.Endpoints.Count(e => e.OperatingPolicyId == n.Id) ?? 0;
            var info = new StackPanel();
            info.Children.Add(CUi.Row(CUi.Text(n.Name, 13, true), new Border { Width = 8 }, CUi.Badge(n.IsLinux ? "Linux" : "Windows", n.IsLinux ? "warning" : "info"), n.Enabled ? new Border() : CUi.Badge("Operating Policy disabled", "neutral")));
            info.Children.Add(CUi.Muted($"{n.Code} · {computers} computer(s) assessed", 11.5));
            row.Children.Add(info);
            _linked.Children.Add(CUi.Box(row));
        }
        var available = nodes.Where(n => n.IsPolicy && n.CompliancePolicyId != p.Id && p.Supports(n.IsLinux)).OrderBy(n => n.Name).ToList();
        if (available.Count > 0)
        {
            var pick = new ComboBox { Width = 320, DisplayMemberPath = "Label", Margin = new Thickness(0, 0, 8, 0) };
            foreach (var n in available)
                pick.Items.Add(new Pick($"{n.Name} ({(n.IsLinux ? "Linux" : "Windows")}){(n.CompliancePolicyId != null ? $" — replaces {ComplianceContext.Policy(n.CompliancePolicyId)?.Name}" : "")}", n.Id, n));
            pick.SelectedIndex = 0;
            var assign = CUi.Button("Assign…", async () =>
            {
                if (pick.SelectedItem is Pick { Item: PolicyNode n }) await PoliciesPage.AssignAsync(n, p.Id);
            }, "PrimaryButton");
            _linked.Children.Add(CUi.Heading("Assign to another Operating Policy"));
            _linked.Children.Add(CUi.Row(pick, assign));
        }
    }

    // ------------------------------------------------------------------ rollouts

    void BuildRolloutsTab()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 8) };
        bar.Children.Add(CUi.Button("Details…", () => { if (_rolloutGrid.SelectedItem is RolloutRow r) RolloutView.Open(r.R.Id); }));
        bar.Children.Add(CUi.Button("Approve", async () => await RolloutActionAsync("approve")));
        bar.Children.Add(CUi.Button("Pause…", async () => await RolloutActionAsync("pause")));
        bar.Children.Add(CUi.Button("Resume…", async () => await RolloutActionAsync("resume")));
        bar.Children.Add(CUi.Button("Promote next ring…", async () => await RolloutActionAsync("promote")));
        bar.Children.Add(CUi.Button("Retry failed", async () => await RolloutActionAsync("retry")));
        bar.Children.Add(CUi.Button("Cancel…", async () => await RolloutActionAsync("cancel"), "DangerButton"));
        bar.Children.Add(_showClosed);
        _showClosed.Click += (_, _) => RenderRollouts();
        DockPanel.SetDock(bar, Dock.Top);
        _rollouts.Children.Add(bar);
        var note = CUi.Muted("Each application and version is rolled out separately through the rings. Rollouts are created and deployed only in Automatic Enforcement (in Audit Only they're listed for information).", 11.5, new Thickness(0, 6, 0, 0));
        DockPanel.SetDock(note, Dock.Bottom);
        _rollouts.Children.Add(note);
        _rolloutGrid.SelectionMode = DataGridSelectionMode.Single;
        _rolloutGrid.MouseDoubleClick += (_, _) => { if (_rolloutGrid.SelectedItem is RolloutRow r) RolloutView.Open(r.R.Id); };
        _rollouts.Children.Add(_rolloutGrid);
    }

    void RenderRollouts()
    {
        var p = Policy;
        var list = ComplianceContext.Snapshot?.Rollouts.Where(r => r.PolicyId == _id && (_showClosed.IsChecked == true || !r.IsClosed)).OrderBy(r => r.IsClosed).ThenByDescending(r => r.DiscoveredAt).ToList() ?? new();
        _rolloutGrid.ItemsSource = list.Select(r => new RolloutRow(r, r.AppName, r.TargetVersion, r.Provider, ComplianceContext.RolloutText(r.State) + (r.Paused ? " (paused)" : ""),
            RolloutView.RingsText(r, p), $"{r.Succeeded} ✓ {r.FailedCount} ✗ / {r.Outcomes.Count}", Ui.Relative(r.DiscoveredAt), r.Paused ? r.PauseReason ?? "" : r.StateNote ?? "")).ToList();
    }

    async Task RolloutActionAsync(string action)
    {
        if (_rolloutGrid.SelectedItem is not RolloutRow row) { Ui.Info("Rollouts", "Select a rollout."); return; }
        await RolloutView.ActAsync(row.R, action);
    }

    // ------------------------------------------------------------------ exceptions

    void BuildExceptionsTab()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 8) };
        bar.Children.Add(CUi.Button("Add exception…", async () => await AddExceptionAsync(null), "PrimaryButton"));
        bar.Children.Add(CUi.Button("Revoke…", async () =>
        {
            if (_exceptionGrid.SelectedItem is not ExceptionRow r) { Ui.Info("Exceptions", "Select an exception."); return; }
            if (!Ui.Confirm("Revoke exception", $"Revoke the exception for {r.What}? The requirement applies again at the next assessment (its deadline counts from when it was first detected).", "Revoke", danger: true)) return;
            await ComplianceContext.RunAsync(c => c.RevokeComplianceExceptionAsync(r.X.Id));
        }));
        DockPanel.SetDock(bar, Dock.Top);
        _exceptions.Children.Add(bar);
        var note = CUi.Muted("Exempt requirements stay visible in reports. Exceptions need a reason and an expiry (or an explicitly approved no-expiry); expiry is logged and the requirement is reassessed.", 11.5, new Thickness(0, 6, 0, 0));
        DockPanel.SetDock(note, Dock.Bottom);
        _exceptions.Children.Add(note);
        _exceptions.Children.Add(_exceptionGrid);
    }

    void RenderExceptions()
    {
        var now = DateTimeOffset.Now;
        var list = ComplianceContext.Snapshot?.Exceptions.Where(x => x.PolicyId == _id || x.PolicyId == null).OrderByDescending(x => x.IsActive(now)).ThenByDescending(x => x.CreatedAt).ToList() ?? new();
        _exceptionGrid.ItemsSource = list.Select(x => new ExceptionRow(x, x.Describe + (x.PolicyId == null ? " (all policies)" : ""), x.Reason, x.By, x.Indefinite ? "no expiry" : x.ExpiresAt?.ToString("d MMM yyyy HH:mm") ?? "—",
            x.Ticket ?? "", x.RevokedAt != null ? "Revoked" : x.IsActive(now) ? "Active" : "Expired")).ToList();
    }

    async Task AddExceptionAsync(EndpointAssessment? endpoint)
    {
        var p = Policy;
        if (p == null) return;
        var a = Assessment;
        var endpoints = (a?.Endpoints ?? new()).OrderBy(e => e.Name).Select(e => ($"{e.Name} ({(e.Linux ? "Linux" : "Windows")})", (string?)e.EndpointId)).ToList();
        var apps = (a?.Endpoints ?? new()).SelectMany(e => e.Apps).GroupBy(x => x.Key).Select(g => ($"{g.First().Name} ({g.Key})", (string?)g.Key)).OrderBy(x => x.Item1).ToList();
        var folders = Nodes.Where(n => !n.IsPolicy).OrderBy(n => n.Name).Select(n => (n.Name, (string?)n.Id)).ToList();
        var form = new FormDialog(CUi.Owner, "Add exception", $"Exempts a requirement from \"{p.Name}\". It stays visible in reports as Exempt.", "Approve exception", 560)
            .Choice("scope", "Exempt", new[] { ("A computer (all its requirements)", ExceptionScope.Endpoint), ("An application", ExceptionScope.Application), ("A specific application version", ExceptionScope.ApplicationVersion), ("A folder", ExceptionScope.Folder) },
                    endpoint != null ? ExceptionScope.Endpoint : ExceptionScope.Application)
            .Choice("endpoint", "Computer (optional for applications: blank = every computer)", new[] { ("(every computer)", (string?)null) }.Concat(endpoints), endpoint?.EndpointId)
            .Choice("app", "Application", new[] { ("(none)", (string?)null) }.Concat(apps), apps.FirstOrDefault().Item2)
            .Text("version", "Version (for a specific version)")
            .Choice("folder", "Folder", new[] { ("(none)", (string?)null) }.Concat(folders), null)
            .Text("reason", "Reason", required: true, multiline: true)
            .Text("ticket", "Ticket or reference")
            .Choice("expiry", "Expires", new[] { ("In 7 days", 7), ("In 30 days", 30), ("In 90 days", 90), ("In 1 year", 365), ("No expiry (explicitly approved)", 0) }, 30);
        if (!form.ShowForm()) return;
        var scope = form.V<ExceptionScope>("scope");
        var days = form.V<int>("expiry");
        var endpointId = form.V<string?>("endpoint");
        var appKey = form.V<string?>("app");
        var folderId = form.V<string?>("folder");
        var x = new ComplianceException
        {
            PolicyId = p.Id, Scope = scope, Reason = form.S("reason").Trim(), Ticket = string.IsNullOrWhiteSpace(form.S("ticket")) ? null : form.S("ticket").Trim(),
            EndpointId = scope == ExceptionScope.Folder ? null : endpointId, EndpointName = a?.Endpoints.FirstOrDefault(e => e.EndpointId == endpointId)?.Name,
            AppKey = scope is ExceptionScope.Application or ExceptionScope.ApplicationVersion ? appKey : null,
            AppName = a?.Endpoints.SelectMany(e => e.Apps).FirstOrDefault(z => z.Key == appKey)?.Name,
            Version = scope == ExceptionScope.ApplicationVersion ? form.S("version").Trim() : null,
            FolderId = scope == ExceptionScope.Folder ? folderId : null, FolderName = Nodes.FirstOrDefault(n => n.Id == folderId)?.Name,
            Indefinite = days == 0, ExpiresAt = days == 0 ? null : DateTimeOffset.Now.AddDays(days),
        };
        if (x.Indefinite && !Ui.Confirm("No expiry", "Approve this exception with no expiry date? It will apply until someone revokes it.", "Approve")) return;
        await ComplianceContext.RunAsync(c => c.AddComplianceExceptionAsync(x));
    }

    // ------------------------------------------------------------------ history

    void RenderHistory(CompliancePolicy p)
    {
        _history.Children.Clear();
        var snap = ComplianceContext.Snapshot;
        var points = snap?.History.Where(h => h.PolicyId == p.Id).OrderBy(h => h.At).ToList() ?? new();
        _history.Children.Add(CUi.Heading("Compliance over time", new Thickness(0, 0, 0, 6)));
        _history.Children.Add(points.Count < 2 ? CUi.Muted("Not enough history yet: a point is recorded each time the compliance figures change.") : Trend(points));
        _history.Children.Add(CUi.Heading("Changes to this policy"));
        var revisions = snap?.Revisions.Where(r => r.PolicyId == p.Id).OrderByDescending(r => r.Revision).Take(50).ToList() ?? new();
        if (revisions.Count == 0) _history.Children.Add(CUi.Muted("No changes recorded."));
        foreach (var r in revisions) _history.Children.Add(CUi.Text($"Revision {r.Revision} · {r.At:d MMM yyyy HH:mm} · {r.By} — {r.Summary}", 12, margin: new Thickness(0, 0, 0, 3)));
        var sims = snap?.Simulations.Where(s => s.PolicyId == p.Id || s.PolicyName == p.Name).OrderByDescending(s => s.At).Take(15).ToList() ?? new();
        if (sims.Count > 0)
        {
            _history.Children.Add(CUi.Heading("Simulations"));
            foreach (var s in sims) _history.Children.Add(CUi.Muted($"{s.At:d MMM HH:mm} · {s.By} — {s.Summary}", 12, new Thickness(0, 0, 0, 3)));
        }
        if (points.Count > 0)
        {
            var export = CUi.Button("Export history CSV…", () => CUi.ExportCsv($"compliance-history-{p.Code}.csv", "Time,Revision,Mode,Status,Total,Compliant,Pending,Non-compliant,Unknown,Exempt,Not evaluated,Percent,Coverage",
                points.Select(h => $"{h.At:O},{h.Revision},{h.Mode},{h.Status},{h.Total},{h.Compliant},{h.Pending},{h.NonCompliant},{h.Unknown},{h.Exempt},{h.NotEvaluated},{h.Percent:0.##},{h.Coverage:0.##}")), margin: new Thickness(0, 12, 0, 0));
            export.HorizontalAlignment = HorizontalAlignment.Left;
            _history.Children.Add(export);
        }
    }

    /// <summary>A small line chart of the compliance percentage (0–100%).</summary>
    static FrameworkElement Trend(List<HistoryPoint> points)
    {
        const double w = 640, h = 140;
        var canvas = new Canvas { Width = w, Height = h, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4) };
        var axis = new Line { X1 = 0, X2 = w, Y1 = h, Y2 = h, StrokeThickness = 1 };
        axis.SetResourceReference(Shape.StrokeProperty, "LineBrush");
        canvas.Children.Add(axis);
        var first = points[0].At;
        var span = Math.Max(1, (points[^1].At - first).TotalSeconds);
        var line = new Polyline { StrokeThickness = 2 };
        line.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        foreach (var pt in points.Where(p => p.Percent != null))
            line.Points.Add(new Point((pt.At - first).TotalSeconds / span * w, h - pt.Percent!.Value / 100 * h));
        canvas.Children.Add(line);
        var panel = new StackPanel();
        panel.Children.Add(canvas);
        panel.Children.Add(CUi.Muted($"{first:d MMM HH:mm} → {points[^1].At:d MMM HH:mm} · now {ComplianceContext.Percent(points[^1].Percent)} compliant ({points[^1].Compliant} of {points[^1].Total})", 11.5));
        return panel;
    }
}

/// <summary>One rollout: ring progress and per-computer results, with the rollout actions.</summary>
public sealed class RolloutView : DockPanel
{
    readonly string _id;
    readonly StackPanel _top = new();
    readonly DataGrid _grid = CUi.Grid(("Computer", "Name", 160), ("Ring", "Ring", 150), ("Result", "State", 100), ("Attempts", "Attempts", 70), ("Last attempt", "Last", 110), ("Message", "Message", 0));

    public sealed record OutcomeRow(RolloutOutcome O, string Name, string Ring, string State, int Attempts, string Last, string Message);

    RolloutView(string id)
    {
        _id = id;
        Margin = new Thickness(20);
        DockPanel.SetDock(_top, Dock.Top);
        Children.Add(_top);
        var retry = CUi.Button("Retry this computer", async () =>
        {
            if (_grid.SelectedItem is OutcomeRow r && R is { } ro) await ComplianceContext.RunAsync(c => c.RolloutActionAsync(ro.Id, "retry", r.O.EndpointId));
        }, margin: new Thickness(0, 8, 0, 0));
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        DockPanel.SetDock(retry, Dock.Bottom);
        Children.Add(retry);
        Children.Add(_grid);
        ComplianceContext.Changed += Render;
        Unloaded += (_, _) => ComplianceContext.Changed -= Render;
        Render();
    }

    Rollout? R => ComplianceContext.Snapshot?.Rollouts.FirstOrDefault(r => r.Id == _id);

    void Render()
    {
        var r = R;
        _top.Children.Clear();
        if (r == null) { _top.Children.Add(CUi.Muted("This rollout no longer exists.")); return; }
        var p = ComplianceContext.Policy(r.PolicyId);
        _top.Children.Add(CUi.Text($"{r.AppName} {r.TargetVersion}", 18, true));
        _top.Children.Add(CUi.Muted($"{r.Id} · {r.Provider} · {p?.Name} · found {r.DiscoveredAt:d MMM HH:mm}{(r.ApprovedAt != null ? $" · approved by {r.ApprovedBy} {r.ApprovedAt:d MMM HH:mm}" : r.ApprovalRequired ? " · needs approval" : "")}", 12));
        var states = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
        states.Children.Add(CUi.Badge(ComplianceContext.RolloutText(r.State), ComplianceContext.RolloutTone(r.State)));
        if (r.Paused) states.Children.Add(CUi.Badge($"Paused{(r.PauseAutomatic ? " by failure protection" : $" by {r.PausedBy}")}: {r.PauseReason}", "warning"));
        states.Children.Add(CUi.Badge($"{r.Succeeded} succeeded · {r.FailedCount} failed ({r.FailurePercent:0.#}%) · {r.Outcomes.Count} computers", r.FailedCount > 0 ? "danger" : "neutral"));
        _top.Children.Add(states);
        foreach (var rp in r.Rings)
        {
            var ring = p?.Rings.FirstOrDefault(x => x.Id == rp.RingId);
            var count = r.Outcomes.Count(o => o.RingId == rp.RingId);
            _top.Children.Add(CUi.Text($"{ring?.Name ?? rp.RingId}: {rp.State} · {count} computer(s){(rp.EligibleAt != null ? $" · eligible {rp.EligibleAt:d MMM HH:mm}" : "")}{(rp.CompletedAt != null ? $" · done {rp.CompletedAt:d MMM HH:mm}" : "")}{(rp.Note != null ? $" · {rp.Note}" : "")}", 12.5, margin: new Thickness(0, 0, 0, 2)));
        }
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
        foreach (var (label, action) in new[] { ("Approve", "approve"), ("Pause…", "pause"), ("Resume…", "resume"), ("Promote next ring…", "promote"), ("Retry failed", "retry"), ("Cancel…", "cancel") })
            actions.Children.Add(CUi.Button(label, async () => await ActAsync(r, action), action == "cancel" ? "DangerButton" : null));
        _top.Children.Add(actions);
        _grid.ItemsSource = r.Outcomes.OrderBy(o => p?.Rings.FindIndex(x => x.Id == o.RingId) ?? 0).ThenBy(o => o.EndpointName).Select(o => new OutcomeRow(o, o.EndpointName,
            p?.Rings.FirstOrDefault(x => x.Id == o.RingId)?.Name ?? "", o.State + (o.Verified ? " ✓" : ""), o.Attempts, o.LastAttemptAt is { } t ? Ui.Relative(t) : "—",
            o.Message ?? (o.Blocked.Count > 0 ? string.Join("; ", o.Blocked) : ""))).ToList();
    }

    public static string RingsText(Rollout r, CompliancePolicy? p) =>
        string.Join(" · ", r.Rings.Select(rp => $"{(p?.Rings.FirstOrDefault(x => x.Id == rp.RingId)?.Name ?? "?").Split('–')[0].Trim()}: {rp.State}"));

    public static async Task ActAsync(Rollout r, string action)
    {
        string? reason = null;
        switch (action)
        {
            case "pause":
            case "cancel":
            case "resume":
                var form = new FormDialog(CUi.Owner, action switch { "pause" => "Pause rollout", "cancel" => "Cancel rollout", _ => "Resume rollout" },
                    action switch
                    {
                        "pause" => $"Stop sending {r.AppName} {r.TargetVersion} to more computers. Other rollouts carry on.",
                        "cancel" => $"Cancel the rollout of {r.AppName} {r.TargetVersion}. Jobs already sent to agents may still run. A newer version will start a new rollout.",
                        _ => $"Resume the rollout of {r.AppName} {r.TargetVersion}. Check the cause of any failures first.",
                    }, action switch { "pause" => "Pause", "cancel" => "Cancel rollout", _ => "Resume" })
                    .Text("reason", "Reason", required: action != "resume");
                if (!form.ShowForm()) return;
                reason = form.S("reason").Trim();
                if (reason.Length == 0) reason = null;
                break;
            case "promote":
                if (!Ui.Confirm("Promote", $"Let the next ring of {r.AppName} {r.TargetVersion} start now, without waiting for the current ring's criteria?", "Promote")) return;
                break;
        }
        await ComplianceContext.RunAsync(c => c.RolloutActionAsync(r.Id, action, null, reason));
    }

    public static void Open(string id) => CUi.Window("Rollout", new RolloutView(id), 1000, 640).Show();
}

/// <summary>One computer's compliance: every requirement with its status, deadline and the reason in plain words.</summary>
public sealed class EndpointComplianceView : DockPanel
{
    readonly string _endpointId;
    readonly StackPanel _top = new();
    readonly DataGrid _grid = CUi.Grid(("Application", "Name", 180), ("Status", "Status", 105), ("Installed", "Installed", 110), ("Required", "Target", 110), ("Category", "Category", 110),
        ("Due", "Due", 120), ("Rollout", "Rollout", 120), ("Explanation", "Explanation", 0));

    public sealed record AppRow(string Name, string Status, string Installed, string Target, string Category, string Due, string Rollout, string Explanation);

    public EndpointComplianceView(string endpointId)
    {
        _endpointId = endpointId;
        Margin = new Thickness(20);
        DockPanel.SetDock(_top, Dock.Top);
        Children.Add(_top);
        Children.Add(_grid);
        ComplianceContext.Changed += Render;
        Unloaded += (_, _) => ComplianceContext.Changed -= Render;
        Render();
    }

    void Render()
    {
        _top.Children.Clear();
        var e = ComplianceContext.Endpoint(_endpointId);
        if (e == null)
        {
            _top.Children.Add(CUi.Muted("This computer isn't covered by a Compliance Policy (or hasn't been assessed yet). Assign a Compliance Policy to its Operating Policy to assess it."));
            _grid.ItemsSource = null;
            return;
        }
        var p = ComplianceContext.Policy(e.CompliancePolicyId);
        _top.Children.Add(CUi.Text(e.Name, 18, true));
        _top.Children.Add(CUi.Muted($"{(e.Linux ? "Linux" : "Windows")}{(e.Os != null ? $" · {e.Os}" : "")} · {e.OperatingPolicyName} · Compliance Policy \"{p?.Name}\" ({(p != null ? ComplianceContext.ModeText(p.Mode) : "")}) · ring {e.RingName}{(e.RingSource != null ? $" ({e.RingSource})" : "")}", 12));
        var states = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        states.Children.Add(CUi.Badge(ComplianceContext.StatusText(e.Status), ComplianceContext.StatusTone(e.Status), ComplianceContext.StatusGlyph(e.Status)));
        states.Children.Add(CUi.Badge(e.Online ? "Online" : "Offline", e.Online ? "success" : "danger"));
        if (e.PendingRestart) states.Children.Add(CUi.Badge("Restart pending", "warning"));
        if (e.Updating) states.Children.Add(CUi.Badge("Updating now", "info"));
        _top.Children.Add(states);
        _top.Children.Add(CUi.Text(e.Reason, 12.5, margin: new Thickness(0, 4, 0, 4)));
        _top.Children.Add(CUi.Muted($"Last check-in {(e.LastCheckIn is { } c ? Ui.Relative(c) : "never")} · inventory {(e.LastInventory is { } i ? Ui.Relative(i) : "never")} · assessed {Ui.Relative(e.AssessedAt)}", 11.5, new Thickness(0, 0, 0, 8)));
        var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        buttons.Children.Add(CUi.Button("Refresh inventory", async () => { await ComplianceContext.RunAsync(cl => cl.RefreshInventoryAsync(new List<string> { _endpointId })); MainWindow.Current?.Activity?.Show(); }));
        buttons.Children.Add(CUi.Button("Export CSV…", () => CUi.ExportCsv($"compliance-{e.Name}-{DateTime.Now:yyyyMMdd-HHmm}.csv", "Application,Status,Installed,Required,Category,Due,Explanation",
            e.Apps.Select(x => string.Join(",", CUi.Csv(x.Name), ComplianceContext.StatusText(x.Status), CUi.Csv(x.Installed), CUi.Csv(x.Target), x.Category, x.DueAt?.ToString("O"), CUi.Csv(x.Explanation))))));
        _top.Children.Add(buttons);
        _grid.ItemsSource = e.Apps.OrderByDescending(x => x.Status == ComplianceStatus.NonCompliant).ThenBy(x => x.DueAt ?? DateTimeOffset.MaxValue).Select(x => new AppRow(x.Name,
            ComplianceContext.StatusText(x.Status) + (x.Failed ? " (failed)" : ""), x.Installed ?? "not installed", x.Target ?? "", x.Category.ToString(), x.DueAt?.ToString("d MMM HH:mm") ?? "",
            x.Rollout is { } rs ? ComplianceContext.RolloutText(rs) : "", x.Explanation + (x.FailureReason != null ? $" Last failure: {x.FailureReason}" : ""))).ToList();
    }

    public static void Open(string endpointId) => CUi.Window("Computer compliance", new EndpointComplianceView(endpointId), 1100, 640).Show();
}
