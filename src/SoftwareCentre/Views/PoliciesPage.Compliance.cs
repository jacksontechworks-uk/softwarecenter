using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Compliance;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// Policies page, compliance parts: the split navigation (Operating Policies above Compliance Policies), the
/// Compliance Policy view, each Operating Policy's Compliance section (assign, create, simulate, unassign, lock
/// banner) and the compliance markers in the tree.
/// </summary>
public partial class PoliciesPage
{
    /// <summary>"" = clear the selection; null = nothing requested.</summary>
    static string? _pendingCompliance;
    static event Action? ComplianceSelectRequested;

    /// <summary>Opens a Compliance Policy on the Policies page (null clears the selection).</summary>
    public static void RequestSelectCompliance(string? id)
    {
        _pendingCompliance = id ?? "";
        MainWindow.Current?.Navigate("policies");
        ComplianceSelectRequested?.Invoke();
    }

    readonly ListBox _cpList = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(6, 0, 6, 6) };
    readonly TextBlock _opChevron = new() { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    readonly TextBlock _cpChevron = new() { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    readonly TextBlock _opCount = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBlock _cpCount = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    string? _selectedCompliance;
    CompliancePolicyView? _cpView;
    string? _cpViewId;
    bool _cpListRendering;
    string _complianceSignature = "";

    void InitCompliance()
    {
        // Operating Policies header
        var opHead = SectionHeader("OPERATING POLICIES", _opChevron, _opCount, () =>
        {
            AppSettings.Current.PolicyNavOperatingCollapsed = !AppSettings.Current.PolicyNavOperatingCollapsed;
            AppSettings.Current.Save();
            ApplyNavLayout();
        }, null);
        OperatingHeaderHost.Child = opHead;

        // Compliance Policies section
        var add = new Button { Content = "+ New", Padding = new Thickness(8, 1, 8, 1), ToolTip = "Create a Compliance Policy with the wizard (starts in Audit Only)" };
        add.SetResourceReference(StyleProperty, "GhostButton");
        add.Click += async (_, _) =>
        {
            var id = await ComplianceWizard.RunAsync();
            if (id != null) RequestSelectCompliance(id);
        };
        var cpHead = SectionHeader("COMPLIANCE POLICIES", _cpChevron, _cpCount, () =>
        {
            AppSettings.Current.PolicyNavComplianceCollapsed = !AppSettings.Current.PolicyNavComplianceCollapsed;
            AppSettings.Current.Save();
            ApplyNavLayout();
        }, add);
        var dock = new DockPanel();
        DockPanel.SetDock(cpHead, Dock.Top);
        dock.Children.Add(cpHead);
        var help = CUi.Muted("Reusable rules (deadlines, rings, maintenance windows) assigned to Operating Policies.", 11.5, new Thickness(14, 0, 14, 8));
        DockPanel.SetDock(help, Dock.Bottom);
        dock.Children.Add(help);
        ScrollViewer.SetHorizontalScrollBarVisibility(_cpList, ScrollBarVisibility.Disabled);
        dock.Children.Add(_cpList);
        ComplianceNavHost.Child = dock;

        _cpList.SelectionChanged += (_, _) =>
        {
            if (_cpListRendering) return;
            if ((_cpList.SelectedItem as FrameworkElement)?.Tag is string id) SelectCompliance(id);
        };
        NavSplitter.DragCompleted += (_, _) =>
        {
            if (ComplianceRow.ActualHeight > 60) { AppSettings.Current.PolicyNavComplianceHeight = Math.Round(ComplianceRow.ActualHeight); AppSettings.Current.Save(); }
        };
        ApplyNavLayout();

        ComplianceContext.Changed += () => Dispatcher.BeginInvoke(OnComplianceChanged);
        ComplianceSelectRequested += () => Dispatcher.BeginInvoke(ApplyPendingCompliance);
        ComplianceContext.Start();
        RenderComplianceList();
    }

    static Border SectionHeader(string title, TextBlock chevron, TextBlock count, Action toggle, FrameworkElement? right)
    {
        var dock = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand };
        if (right != null) { DockPanel.SetDock(right, Dock.Right); dock.Children.Add(right); }
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        count.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var label = new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        dock.Children.Add(CUi.Row(chevron, label, count));
        dock.MouseLeftButtonUp += (s, e) =>
        {
            if (e.OriginalSource is DependencyObject d && right != null && IsWithin(d, right)) return;
            toggle();
        };
        var b = new Border { Child = dock, Padding = new Thickness(14, 9, 10, 7), BorderThickness = new Thickness(0, 0, 0, 1) };
        b.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return b;
    }

    static bool IsWithin(DependencyObject d, DependencyObject ancestor)
    {
        for (var cur = d; cur != null; cur = cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
            if (cur == ancestor) return true;
        return false;
    }

    /// <summary>Collapsible sections with a splitter between them; the layout is remembered.</summary>
    void ApplyNavLayout()
    {
        var s = AppSettings.Current;
        var op = s.PolicyNavOperatingCollapsed;
        var cp = s.PolicyNavComplianceCollapsed;
        _opChevron.Text = op ? "" : "";
        _cpChevron.Text = cp ? "" : "";
        Tree.Visibility = TreeHelp.Visibility = op ? Visibility.Collapsed : Visibility.Visible;
        _cpList.Visibility = cp ? Visibility.Collapsed : Visibility.Visible;
        if (ComplianceNavHost.Child is DockPanel d) foreach (var c in d.Children.OfType<TextBlock>()) c.Visibility = cp ? Visibility.Collapsed : Visibility.Visible;
        NavSplitter.Visibility = op || cp ? Visibility.Collapsed : Visibility.Visible;
        OperatingRow.Height = op ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ComplianceRow.Height = cp ? GridLength.Auto : op ? new GridLength(1, GridUnitType.Star) : new GridLength(Math.Clamp(s.PolicyNavComplianceHeight, 80, 900));
    }

    // ------------------------------------------------------------------ list and selection

    void OnComplianceChanged()
    {
        RenderComplianceList();
        var sig = ComplianceTreeSignature();
        if (sig != _complianceSignature)
        {
            _complianceSignature = sig;
            // Markers in the tree (and the selected editor's Compliance section) — not while edits are pending.
            if (_changes == 0) BuildTree();
        }
    }

    static string ComplianceTreeSignature()
    {
        var s = ComplianceContext.Snapshot;
        if (s == null) return "";
        return Core.Util.Json.Serialize(new
        {
            p = s.Policies.Select(p => $"{p.Id}{p.Name}{p.Mode}{p.Enabled}"),
            a = s.Assessments.SelectMany(a => a.Endpoints.Select(e => $"{e.EndpointId}{e.Status}")),
            x = s.Suspensions.Where(x => x.IsActive).Select(x => x.Id),
        });
    }

    void RenderComplianceList()
    {
        var policies = ComplianceContext.Policies.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _cpCount.Text = policies.Count > 0 ? $"({policies.Count})" : "";
        _opCount.Text = $"({_nodes.Count(n => n.IsPolicy)})";
        _cpListRendering = true;
        try
        {
            var items = policies.Select(ComplianceItem).ToList();
            if (items.Count == 0)
            {
                var empty = CUi.Muted("None yet. Click + New to create one with the wizard.", 12, new Thickness(8, 6, 8, 6));
                _cpList.ItemsSource = new List<FrameworkElement> { empty };
            }
            else _cpList.ItemsSource = items;
            _cpList.SelectedItem = items.FirstOrDefault(i => (string?)i.Tag == _selectedCompliance);
        }
        finally { _cpListRendering = false; }
    }

    FrameworkElement ComplianceItem(CompliancePolicy p)
    {
        var a = ComplianceContext.Assessment(p.Id);
        var status = a?.Status ?? ComplianceStatus.NotEvaluated;
        var linked = (ServerContext.Snapshot?.Policies ?? _nodes).Count(n => n.CompliancePolicyId == p.Id);
        var suspended = p.Mode == EnforcementMode.Suspended || ComplianceContext.ActiveSuspensions.Any(s => s.Scope is SuspensionScope.Estate
            || (s.Scope == SuspensionScope.Windows && p.IncludeWindows) || (s.Scope == SuspensionScope.Linux && p.IncludeLinux) || (s.Scope is SuspensionScope.CompliancePolicy or SuspensionScope.Ring && s.TargetId == p.Id));
        var dock = new DockPanel { Margin = new Thickness(2, 4, 2, 4), Tag = p.Id, Background = Brushes.Transparent };
        var glyph = CUi.Glyph(ComplianceContext.StatusGlyph(status), ComplianceContext.StatusTone(status), 13);
        glyph.Margin = new Thickness(0, 2, 8, 0);
        glyph.VerticalAlignment = VerticalAlignment.Top;
        glyph.ToolTip = $"Compliance: {ComplianceContext.StatusText(status)}";
        DockPanel.SetDock(glyph, Dock.Left);
        dock.Children.Add(glyph);
        if (suspended)
        {
            var pause = CUi.Glyph("", "warning", 12);
            pause.ToolTip = p.Mode == EnforcementMode.Suspended ? "Temporarily Suspended (mode)" : "Deployments suspended (emergency stop)";
            pause.VerticalAlignment = VerticalAlignment.Top;
            pause.Margin = new Thickness(6, 2, 0, 0);
            DockPanel.SetDock(pause, Dock.Right);
            dock.Children.Add(pause);
        }
        var text = new StackPanel();
        var name = CUi.Text(p.Name, 13, true, wrap: false);
        if (!p.Enabled) name.Opacity = 0.6;
        text.Children.Add(name);
        text.Children.Add(CUi.Muted($"{(p.Enabled ? ComplianceContext.ModeText(p.Mode) : "Disabled")} · {p.Platforms} · {linked} polic{(linked == 1 ? "y" : "ies")}{(a?.Percent is { } pc ? $" · {pc:0}%" : "")}", 11.5));
        dock.Children.Add(text);
        dock.ToolTip = $"{p.Code} · {ComplianceContext.StatusText(status)}{(a != null ? $" · {a.Compliant}/{a.Total} compliant" : "")}";
        return dock;
    }

    void ApplyPendingCompliance()
    {
        if (_pendingCompliance is not { } id) return;
        _pendingCompliance = null;
        if (id.Length == 0) { _selectedCompliance = null; ShowEditor(Selected); RenderComplianceList(); return; }
        SelectCompliance(id);
    }

    void SelectCompliance(string id)
    {
        _selectedCompliance = id;
        // Clear the tree selection without showing its editor.
        _rebuilding = true;
        try
        {
            if (Tree.ItemsSource is IEnumerable<TreeNodeVm> roots) foreach (var vm in Flatten(roots).Where(v => v.IsSelected)) vm.IsSelected = false;
        }
        finally { _rebuilding = false; }
        _selectedId = null;
        TreeShown?.Invoke(_nodes, null);
        ShowCompliance(id);
        RenderComplianceList();
    }

    void ShowCompliance(string id)
    {
        EmptyPanel.Visibility = FolderPanel.Visibility = PolicyPanel.Visibility = ComputerPanel.Visibility = UnassignedPanel.Visibility = UpdatesPanel.Visibility =
            LinuxPolicyPanel.Visibility = LinuxHostPanel.Visibility = Visibility.Collapsed;
        CompliancePanel.Visibility = Visibility.Visible;
        if (_cpViewId != id || _cpView == null)
        {
            _cpView = new CompliancePolicyView(id);
            _cpViewId = id;
            CompliancePanel.Content = _cpView;
        }
    }

    /// <summary>Called by ShowEditor: a tree item was selected (so the Compliance Policy selection is cleared).</summary>
    bool ShowComplianceInstead(TreeNodeVm? vm)
    {
        CompliancePanel.Visibility = Visibility.Collapsed;
        if (vm == null && _selectedCompliance != null && _selectedId == null)
        {
            ShowCompliance(_selectedCompliance);
            return true;
        }
        if (vm != null && _selectedCompliance != null)
        {
            _selectedCompliance = null;
            RenderComplianceList();
        }
        return false;
    }

    // ------------------------------------------------------------------ tree markers

    /// <summary>Lock (assigned), pause (suspended) or the computer's compliance status, for the tree.</summary>
    static (string Glyph, string Tone, string? Tip) PolicyMarker(PolicyNode n)
    {
        if (n.CompliancePolicyId == null || ComplianceContext.Policy(n.CompliancePolicyId) is not { } cp) return ("", "neutral", null);
        var suspended = cp.Mode == EnforcementMode.Suspended || ComplianceContext.ActiveSuspensions.Any(s => s.Scope == SuspensionScope.Estate
            || (s.Scope == SuspensionScope.Windows && !n.IsLinux) || (s.Scope == SuspensionScope.Linux && n.IsLinux)
            || (s.Scope == SuspensionScope.CompliancePolicy && s.TargetId == cp.Id) || (s.Scope == SuspensionScope.OperatingPolicy && s.TargetId == n.Id));
        var tip = $"Compliance Policy \"{cp.Name}\" · {(cp.Enabled ? ComplianceContext.ModeText(cp.Mode) : "disabled")}{(suspended ? " · deployments suspended" : "")}";
        if (suspended) return ("", "warning", tip);
        return ("", cp.Enabled ? ComplianceContext.ModeTone(cp.Mode) : "neutral", tip);
    }

    static (string Glyph, string Tone, string? Tip) EndpointMarker(string endpointId)
    {
        if (ComplianceContext.Endpoint(endpointId) is not { } e) return ("", "neutral", null);
        return (ComplianceContext.StatusGlyph(e.Status), ComplianceContext.StatusTone(e.Status), $"Compliance: {ComplianceContext.StatusText(e.Status)} — {e.Reason}");
    }

    // ------------------------------------------------------------------ editor sections

    /// <summary>The Compliance section of an Operating Policy, a folder's summary, or nothing.</summary>
    void RenderNodeCompliance(PolicyNode node)
    {
        if (node.IsPolicy) RenderPolicyCompliance(node, node.IsLinux ? LxComplianceHost : PolicyComplianceHost);
        else RenderFolderCompliance(node);
    }

    void SetLocked(bool locked, bool linux)
    {
        UpdateSettingsBox.IsEnabled = !locked;
        UpdateSettingsBox.Opacity = locked ? 0.6 : 1;
        UpdateSettingsBox.ToolTip = locked ? "Controlled by the Compliance Policy (unassign it to edit these settings)" : null;
        LxCheckCombo.IsEnabled = LxScopeCombo.IsEnabled = !(locked && linux);
    }

    void RenderPolicyCompliance(PolicyNode node, Panel host)
    {
        host.Children.Clear();
        var (cp, at) = ComplianceContext.Effective(_nodes, node.Id, node.IsLinux);
        var direct = node.CompliancePolicyId != null;
        var box = new StackPanel();
        var head = new DockPanel();
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (cp == null)
        {
            SetLocked(false, node.IsLinux);
            head.Children.Add(CUi.Row(CUi.Glyph("", "neutral", 13), CUi.Text("  Compliance", 13, true), CUi.Muted("  · none", 12.5)));
            box.Children.Add(head);
            box.Children.Add(CUi.Muted("No Compliance Policy controls this Operating Policy: its own update settings below apply. Assign one to manage deadlines, rings and maintenance windows centrally.", 12, new Thickness(0, 4, 0, 0)));
            actions.Children.Add(CUi.Button("Assign Compliance Policy…", async () => await PickAndAssignAsync(node), "PrimaryButton"));
            actions.Children.Add(CUi.Button("Create new…", async () =>
            {
                if (!CanChangeAssignments()) return;
                var id = await ComplianceWizard.RunAsync(null, new[] { node.Id });
                if (id != null) await ServerContext.RefreshAsync();
            }, tip: "Create a Compliance Policy with the wizard and assign it here"));
            box.Children.Add(actions);
            host.Children.Add(CUi.Box(box, margin: new Thickness(0, 10, 0, 0)));
            return;
        }

        var a = ComplianceContext.Assessment(cp.Id);
        var mine = a?.Endpoints.Where(e => e.OperatingPolicyId == node.Id).ToList() ?? new();
        var compliant = mine.Count(e => e.Status == ComplianceStatus.Compliant);
        var status = mine.Count == 0 ? ComplianceStatus.NotEvaluated
            : mine.Any(e => e.Status == ComplianceStatus.NonCompliant) ? ComplianceStatus.NonCompliant
            : mine.Any(e => e.Status == ComplianceStatus.Pending) ? ComplianceStatus.Pending
            : mine.All(e => e.Status is ComplianceStatus.Compliant or ComplianceStatus.Exempt) ? ComplianceStatus.Compliant : ComplianceStatus.Unknown;
        head.Children.Add(CUi.Row(CUi.Glyph("", ComplianceContext.ModeTone(cp.Mode), 13), CUi.Text($"  Compliance: {cp.Name}", 13, true)));
        box.Children.Add(head);
        var badges = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        badges.Children.Add(CUi.Badge(cp.Enabled ? ComplianceContext.ModeText(cp.Mode) : "Disabled", cp.Enabled ? ComplianceContext.ModeTone(cp.Mode) : "neutral"));
        badges.Children.Add(CUi.Badge($"{ComplianceContext.StatusText(status)} · {compliant} of {mine.Count} compliant", ComplianceContext.StatusTone(status), ComplianceContext.StatusGlyph(status)));
        if (!direct && at != null) badges.Children.Add(CUi.Badge($"Inherited from \"{at.Name}\"", "neutral"));
        box.Children.Add(badges);

        var locked = cp.Enabled;
        SetLocked(locked, node.IsLinux);
        if (locked)
            box.Children.Add(CUi.Notice("info", "", CUi.Text(
                $"Update deployment for this Operating Policy is managed by \"{cp.Name}\" ({ComplianceContext.ModeText(cp.Mode)}). These settings are controlled by it and can't be changed here: " +
                string.Join("; ", ComplianceEngine.LockedSettings) + ". The values shown below are this Operating Policy's own settings: they're kept, and apply again if the Compliance Policy is unassigned or disabled." +
                (direct ? "" : " (Assigned to a policy above; assign a different one here to override it.)"), 12)));
        else
            box.Children.Add(CUi.Muted("The Compliance Policy is disabled: this Operating Policy's own update settings apply.", 12, new Thickness(0, 6, 0, 0)));

        actions.Children.Add(CUi.Button("Open", () => RequestSelectCompliance(cp.Id)));
        actions.Children.Add(CUi.Button("Simulate", async () =>
        {
            var sim = await ServerContext.GetAsync(c => c.SimulateComplianceAsync(new SimulateRequest { Policy = cp, AssignTo = null }));
            if (sim != null) SimulationView.Open(sim);
        }));
        actions.Children.Add(CUi.Button(direct ? "Change…" : "Assign a different one here…", async () => await PickAndAssignAsync(node)));
        if (direct) actions.Children.Add(CUi.Button("Unassign…", async () => { if (CanChangeAssignments()) await UnassignAsync(node); }));
        box.Children.Add(actions);
        host.Children.Add(CUi.Box(box, locked ? "AccentSoftBrush" : null, new Thickness(0, 10, 0, 0)));
    }

    void RenderFolderCompliance(PolicyNode folder)
    {
        FolderComplianceHost.Children.Clear();
        var inside = new HashSet<string>(_nodes.Where(n => n.Id == folder.Id || IsDescendant(n.Id, folder.Id)).Select(n => n.Id));
        var endpoints = ComplianceContext.Snapshot?.Assessments.SelectMany(a => a.Endpoints).Where(e => e.PlacementId != null && inside.Contains(e.PlacementId)).ToList() ?? new();
        if (endpoints.Count == 0) return;
        var counts = string.Join(" · ", new[]
        {
            (ComplianceStatus.Compliant, "compliant"), (ComplianceStatus.Pending, "pending"), (ComplianceStatus.NonCompliant, "non-compliant"),
            (ComplianceStatus.Unknown, "unknown"), (ComplianceStatus.NotEvaluated, "not evaluated"), (ComplianceStatus.Exempt, "exempt"),
        }.Select(x => (x.Item2, endpoints.Count(e => e.Status == x.Item1))).Where(x => x.Item2 > 0).Select(x => $"{x.Item2} {x.Item1}"));
        var worst = endpoints.Any(e => e.Status == ComplianceStatus.NonCompliant) ? ComplianceStatus.NonCompliant : endpoints.Any(e => e.Status == ComplianceStatus.Pending) ? ComplianceStatus.Pending : ComplianceStatus.Compliant;
        var policies = endpoints.Select(e => ComplianceContext.Policy(e.CompliancePolicyId)?.Name).Where(n => n != null).Distinct().ToList();
        var content = new StackPanel();
        content.Children.Add(CUi.Text($"Compliance of computers in this folder: {counts}", 12.5, true));
        content.Children.Add(CUi.Muted($"Assessed by {string.Join(", ", policies)}", 11.5));
        FolderComplianceHost.Children.Add(CUi.Notice(ComplianceContext.StatusTone(worst), ComplianceContext.StatusGlyph(worst), content));
    }

    void RenderEndpointCompliance(string endpointId, Panel host)
    {
        host.Children.Clear();
        if (ComplianceContext.Endpoint(endpointId) is not { } e) return;
        var dock = new DockPanel();
        var open = CUi.Button("Details…", () => EndpointComplianceView.Open(endpointId), margin: new Thickness(10, 0, 0, 0));
        open.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(open, Dock.Right);
        dock.Children.Add(open);
        var text = new StackPanel();
        var cp = ComplianceContext.Policy(e.CompliancePolicyId);
        text.Children.Add(CUi.Text($"Compliance: {ComplianceContext.StatusText(e.Status)}{(e.Overdue > 0 ? $" · {e.Overdue} overdue" : "")}{(e.Outstanding - e.Overdue > 0 ? $" · {e.Outstanding - e.Overdue} pending" : "")}", 12.5, true));
        text.Children.Add(CUi.Muted($"{e.Reason} · \"{cp?.Name}\" · ring {e.RingName}", 11.5));
        dock.Children.Add(text);
        host.Children.Add(CUi.Notice(ComplianceContext.StatusTone(e.Status), ComplianceContext.StatusGlyph(e.Status), dock));
    }

    // ------------------------------------------------------------------ assignment workflow (shared with the Compliance Policy view)

    bool CanChangeAssignments()
    {
        if (_changes == 0) return true;
        Ui.Info("Unsaved changes", "Apply or discard your pending policy changes first, then assign or unassign the Compliance Policy.");
        return false;
    }

    async Task PickAndAssignAsync(PolicyNode node)
    {
        if (!CanChangeAssignments()) return;
        await ComplianceContext.RefreshAsync();
        var options = ComplianceContext.Policies.Where(p => p.Supports(node.IsLinux) && p.Id != node.CompliancePolicyId).OrderBy(p => p.Name)
            .Select(p => ($"{p.Name} — {ComplianceContext.ModeText(p.Mode)}{(p.Enabled ? "" : " (disabled)")}", p.Id)).ToList();
        if (options.Count == 0)
        {
            if (Ui.Confirm("Assign Compliance Policy", $"There's no {(node.IsLinux ? "Linux" : "Windows")} Compliance Policy to assign yet. Create one now?", "Create…"))
                await ComplianceWizard.RunAsync(null, new[] { node.Id });
            return;
        }
        var form = new FormDialog(CUi.Owner, "Assign Compliance Policy", $"Choose the Compliance Policy for \"{node.Name}\".", "Continue").Choice("cp", "Compliance Policy", options, options[0].Id);
        if (!form.ShowForm()) return;
        await AssignAsync(node, form.V<string>("cp")!);
    }

    /// <summary>Assigns with a preview (simulation) and an explicit confirmation of what becomes controlled.</summary>
    public static async Task AssignAsync(PolicyNode node, string compliancePolicyId)
    {
        var cp = ComplianceContext.Policy(compliancePolicyId);
        if (cp == null) return;
        var current = (ServerContext.Snapshot?.Policies ?? new()).Where(n => n.CompliancePolicyId == cp.Id).Select(n => n.Id).Append(node.Id).Distinct().ToList();
        var sim = await ServerContext.GetAsync(c => c.SimulateComplianceAsync(new SimulateRequest { Policy = cp, AssignTo = current }));
        var replaced = node.CompliancePolicyId != null ? ComplianceContext.Policy(node.CompliancePolicyId) : null;
        var mine = sim?.Proposed.Endpoints.Where(e => e.OperatingPolicyId == node.Id).ToList() ?? new();
        var msg = $"Assign \"{cp.Name}\" ({ComplianceContext.ModeText(cp.Mode)}) to \"{node.Name}\"?" +
                  (replaced != null ? $"\n\nIt replaces \"{replaced.Name}\"." : "") +
                  $"\n\n{mine.Count} computer(s) would be assessed: {mine.Count(e => e.Status == ComplianceStatus.Compliant)} compliant, {mine.Count(e => e.Status == ComplianceStatus.Pending)} pending, {mine.Count(e => e.Status == ComplianceStatus.NonCompliant)} non-compliant." +
                  (cp.Enabled ? $"\n\nWhile assigned, these settings of \"{node.Name}\" are controlled by the Compliance Policy: {string.Join("; ", ComplianceEngine.LockedSettings)}. Its own values are kept." : "\n\nThe Compliance Policy is disabled, so it won't control anything until enabled.") +
                  (cp.Mode == EnforcementMode.Automatic && cp.Enabled ? $"\n\nAutomatic Enforcement: about {mine.Sum(e => e.Outstanding)} outstanding requirement(s) would be deployed through the rings." : "");
        if (!Ui.Confirm("Assign Compliance Policy", msg, "Assign", danger: cp.Mode == EnforcementMode.Automatic && cp.Enabled)) return;
        await ComplianceContext.RunAsync(c => c.AssignComplianceAsync(cp.Id, new AssignRequest { NodeIds = new List<string> { node.Id }, Replace = false }));
    }

    /// <summary>Unassigns after showing what the Operating Policy's own settings will do again.</summary>
    public static async Task UnassignAsync(PolicyNode node)
    {
        var impact = await ServerContext.GetAsync(c => c.ComplianceReleaseImpactAsync(new List<string> { node.Id }));
        var cp = ComplianceContext.Policy(node.CompliancePolicyId);
        var msg = $"Unassign \"{cp?.Name}\" from \"{node.Name}\"?\n\n" +
                  (impact == null ? "" : $"{impact.Endpoints} computer(s) affected; {impact.ActiveRollouts} active rollout(s) stop for them.\n\n{string.Join("\n", impact.Lines.Select(l => "• " + l))}\n\n") +
                  "The Operating Policy's own update settings apply again straight away.";
        if (!Ui.Confirm("Unassign Compliance Policy", msg, "Unassign", danger: true)) return;
        await ComplianceContext.RunAsync(c => c.UnassignComplianceAsync(node.Id));
    }
}
