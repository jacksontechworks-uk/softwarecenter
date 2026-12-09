using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public enum TreeKind { Unassigned, Policy, Folder, Computer, LinuxComputer }

public sealed class TreeNodeVm : ObservableObject
{
    bool _expanded, _selected, _dropTarget;
    public TreeKind Kind { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public string StatusTone { get; init; } = "neutral";
    public string Tip { get; init; } = "";
    /// <summary>Folder that receives software from a policy above (shown with a different icon).</summary>
    public bool Inherits { get; init; }
    /// <summary>Policy switched off (deploys nothing).</summary>
    public bool Disabled { get; init; }
    public TreeNodeVm? Parent { get; init; }
    /// <summary>Compliance marker: lock (managed by a Compliance Policy), pause (suspended) or a computer's compliance status.</summary>
    public string ComplianceGlyph { get; init; } = "";
    public string ComplianceTone { get; init; } = "neutral";
    public string? ComplianceTip { get; init; }
    public ObservableCollection<TreeNodeVm> Children { get; } = new();

    public bool IsComputer => Kind is TreeKind.Computer or TreeKind.LinuxComputer;
    /// <summary>Linux policy (badge in the tree).</summary>
    public bool IsLinux { get; init; }
    public string Glyph => Kind switch
    {
        TreeKind.Unassigned => "",
        TreeKind.Policy => "",
        TreeKind.Folder => Inherits ? "" : "",
        TreeKind.LinuxComputer => "\uE756",
        _ => "",
    };
    public string GlyphTone => Kind switch { TreeKind.Policy => Disabled ? "neutral" : IsLinux ? "warning" : "accent", TreeKind.LinuxComputer => "warning", TreeKind.Unassigned => "warning", TreeKind.Folder => Inherits ? "accent" : "neutral", _ => "neutral" };
    public FontWeight Weight => Kind is TreeKind.Policy or TreeKind.Unassigned or TreeKind.Folder ? FontWeights.SemiBold : FontWeights.Normal;

    public bool IsExpanded { get => _expanded; set => Set(ref _expanded, value); }
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
    public bool IsDropTarget { get => _dropTarget; set => Set(ref _dropTarget, value); }

    /// <summary>Policy-node id this item represents or sits in (null = Unassigned).</summary>
    public string? NodeId => Kind switch
    {
        TreeKind.Policy or TreeKind.Folder => Id,
        TreeKind.Computer or TreeKind.LinuxComputer => Parent?.NodeId,
        _ => null,
    };
}

/// <summary>
/// Policy editor (server). The tree holds two kinds of node:
///  • Policies carry software (and keep it updated). They can sit at the top level, in a folder or in a sub-folder,
///    and a nested policy can also inherit the software of the policy above it.
///  • Folders only organise. A top-level folder (e.g. "Art Department") has no software unless it is set to inherit a
///    top-level policy; a sub-folder (e.g. "Student Computers" under a policy) inherits the policy above by default.
/// Computers, folders and policies can be dragged anywhere. Edits are staged and sent with "Apply changes".
/// </summary>
public partial class PoliciesPage : UserControl, IPage
{
    /// <summary>Raised by the sidebar to open a node in the editor (handled when the page is shown).</summary>
    public static string? PendingSelect { get; set; }
    public static event Action? SelectRequested;
    /// <summary>The tree as shown on the page (including unapplied changes) and the selected node, for the sidebar.</summary>
    public static event Action<IReadOnlyList<PolicyNode>, string?>? TreeShown;
    public static IReadOnlyList<PolicyNode>? StagedNodes { get; private set; }
    public static void RequestSelect(string nodeId)
    {
        PendingSelect = nodeId;
        SelectRequested?.Invoke();
    }

    List<PolicyNode> _nodes = new();
    Dictionary<string, string?> _placements = new();
    List<ClientView> _clients = new();
    List<Core.Linux.LinuxHost> _linux = new();
    readonly HashSet<string> _expanded = new();
    bool _firstBuild = true;
    int _changes;
    string? _selectedId;
    bool _loadingEditor;
    List<PolicyItemRow> _ownRows = new();
    const string UpdatesId = "__updates";
    readonly DispatcherTimer _appliedTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    Point _dragStart;
    TreeNodeVm? _dragItem;
    TreeNodeVm? _dropHighlight;

    public string Title => "Policies";
    public string Subtitle => "Policies hold software; folders organise them. Drag computers, policies and folders anywhere, then click Apply changes.";

    sealed record SoftwareLine(string Name, string Source, string From);
    public sealed record OverviewTile(string Glyph, string Label, string Value, string Detail, string Tone, string Tip);

    /// <summary>A row in a policy's software list (edits go straight to the staged item).</summary>
    public sealed class PolicyItemRow
    {
        public SoftwareItem Item { get; }
        public string UpdateText { get; }
        public PolicyItemRow(SoftwareItem item, string updateText) { Item = item; UpdateText = updateText; }
        public string Name { get => Item.Name; set => Item.Name = value; }
        public string Id => Item.Id;
        public string SourceLabel => Item.SourceLabel;
        public string? Version { get => Item.Version; set => Item.Version = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
        public bool Hold { get => Item.HoldUpdates; set => Item.HoldUpdates = value; }
        public bool AutoApprove { get => Item.AutoApproveUpdates; set => Item.AutoApproveUpdates = value; }
        public string ExcludedText => string.Join(", ", Item.ExcludedVersions);
    }

    /// <summary>A row in "Updates for software in this policy".</summary>
    public sealed class PolicyUpdateRow
    {
        public SoftwareItem Item { get; init; } = new();
        public PolicyUpdate? U { get; init; }
        public string Software => Item.DisplayName;
        public string Installed { get; init; } = "";
        public string Available { get; init; } = "";
        public string CachedText { get; init; } = "";
        public string ComputersText { get; init; } = "";
        public string Status { get; init; } = "";
        public bool Excluded => Item.ExcludedVersions.Contains(Available, StringComparer.OrdinalIgnoreCase);
    }

    public sealed class UpdateRow
    {
        public PolicyUpdate U { get; init; } = new();
        public bool Selected { get; set; }
        public bool HeldNow { get; init; }
        public bool ExcludedNow { get; init; }
        public bool CanDeploy => !HeldNow && !ExcludedNow;
        public string PolicyId => U.PolicyId;
        public string PolicyPath => U.PolicyPath;
        public string Code => U.PolicyCode;
        public string Software => U.Item.DisplayName;
        public string Versions => $"{string.Join(", ", U.Computers.Select(c => c.Installed ?? "?").Distinct().Take(3))} → {U.Available}";
        public string ComputersText => U.Computers.Count == 1 ? U.Computers[0].Hostname : $"{U.Computers.Count} computers";
        public string Status => HeldNow ? "On hold" : ExcludedNow ? "Version excluded" : U.AutoApproved ? "Auto-approved" : U.Mode == PolicyUpdateMode.Manual ? "Waiting for approval" : $"Automatic ({U.ScheduleText})";
    }
    sealed record ComputerLine(string Id, string Label) { public override string ToString() => Label; }
    sealed record NodeLine(string? Id, string Label) { public override string ToString() => Label; }

    bool _rebuilding;
    string _signature = "";

    public PoliciesPage()
    {
        InitializeComponent();
        InitCompliance();
        _appliedTimer.Tick += (_, _) => { _appliedTimer.Stop(); AppliedBadge.Visibility = Visibility.Collapsed; };
        // Background refreshes only rebuild the tree when something actually changed, and never while you have unsaved edits.
        ServerContext.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_changes == 0) { if (Signature() != _signature) LoadFromServer(); }
            else RefreshLinuxData();   // pending edits: keep them, but still show fresh Linux results
        });
        LinuxOpsMonitor.Changed += () => Dispatcher.BeginInvoke(UpdateLinuxLive);
        SelectRequested += () => Dispatcher.BeginInvoke(ApplyPendingSelect);
    }

    static string Signature()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return "";
        return Core.Util.Json.Serialize(new
        {
            p = s.Policies,
            c = s.Clients.Select(c => new { c.Id, c.Record.Hostname, c.Record.DisplayName, ip = string.Join(",", c.Record.IpAddresses), c.Record.PolicyNodeId, c.Record.Status, c.Online, c.Record.Code, v = c.Record.Verification?.Detail, c.Record.InventoryAt }),
            l = s.LinuxHosts.Select(h => new { h.Id, h.Name, h.Address, h.Port, h.PolicyNodeId, h.LastCheck, h.LastError, u = h.Updates.Count, h.RebootRequired, h.History.Count, h.AuthProfileId, h.RestartScheduledFor, p = string.Join(",", h.Packages.Select(x => x.Name + x.Version)) }),
            cp = s.CredentialProfiles.Select(p => p.Id + p.Name),
        });
    }

    public async Task OnShownAsync()
    {
        if (_changes == 0) LoadFromServer();
        ApplyPendingSelect();
        ApplyPendingCompliance();
        await ServerContext.RefreshAsync();
    }

    void ApplyPendingSelect()
    {
        if (PendingSelect is not { } id || Tree.ItemsSource == null) return;
        PendingSelect = null;
        Select(id);
    }

    void Select(string id)
    {
        // Expand the path to the node so it is visible.
        var cur = Node(id);
        var guard = 0;
        while (cur?.ParentId != null && guard++ < 64) { _expanded.Add(cur.ParentId); cur = Node(cur.ParentId); }
        _selectedId = id;
        BuildTree();
    }

    // ------------------------------------------------------------------ state

    void LoadFromServer()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        _signature = Signature();
        _nodes = s.Policies.Select(p => p.Clone()).ToList();
        // The server itself is never placed in a policy.
        _clients = s.Clients.Where(c => c.Record.Status != ClientStatus.Rejected && !c.IsServer).ToList();
        _placements = _clients.ToDictionary(c => c.Id, c => c.Record.PolicyNodeId);
        _linux = s.LinuxHosts.ToList();
        foreach (var h in _linux) _placements[h.Id] = h.PolicyNodeId;
        SetChanges(0);
        BuildTree();
    }

    void MarkChanged()
    {
        _appliedTimer.Stop();
        AppliedBadge.Visibility = Visibility.Collapsed;
        SetChanges(_changes + 1);
    }

    void SetChanges(int n)
    {
        _changes = n;
        PendingBadge.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingText.Text = "Unsaved changes — click Apply to update agents";
        ApplyButton.IsEnabled = DiscardButton.IsEnabled = n > 0;
    }

    PolicyNode? Node(string? id) => id == null ? null : _nodes.FirstOrDefault(n => n.Id == id);
    IEnumerable<PolicyNode> ChildrenOf(string? parentId) => _nodes.Where(n => n.ParentId == parentId)
        .OrderBy(n => n.IsPolicy ? 1 : 0).ThenBy(n => n.Order).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase);

    bool IsDescendant(string candidateId, string ancestorId)
    {
        var cur = Node(candidateId);
        var guard = 0;
        while (cur != null && guard++ < 64)
        {
            if (cur.Id == ancestorId) return true;
            cur = Node(cur.ParentId);
        }
        return false;
    }

    string Path(string? nodeId) => ServerStore.PolicyPathOf(_nodes, nodeId);
    string KindLabel(PolicyNode n) => n.IsPolicy ? "policy" : n.ParentId == null ? "folder" : "sub-folder";

    List<SoftwareLine> Effective(string? nodeId) =>
        PolicyTree.EffectiveItems(_nodes, nodeId).Select(e => new SoftwareLine(e.Item.DisplayName, e.Item.SourceLabel, Path(e.FromNodeId))).ToList();

    // ------------------------------------------------------------------ tree

    void BuildTree()
    {
        var roots = new ObservableCollection<TreeNodeVm>();

        var unassignedClients = _clients.Where(c => _placements.GetValueOrDefault(c.Id) == null).ToList();
        var unassignedLinux = _linux.Where(h => _placements.GetValueOrDefault(h.Id) == null).ToList();
        var unassigned = new TreeNodeVm { Kind = TreeKind.Unassigned, Id = "__unassigned", Name = "Unassigned computers", Detail = (unassignedClients.Count + unassignedLinux.Count).ToString(), Tip = "Computers not yet placed in a policy or folder" };
        AddComputers(unassigned, unassignedClients);
        AddLinuxComputers(unassigned, unassignedLinux);
        roots.Add(unassigned);

        foreach (var p in ChildrenOf(null)) roots.Add(BuildNode(p, null));

        if (_firstBuild)
        {
            foreach (var r in roots) _expanded.Add(r.Id);
            foreach (var n in _nodes) _expanded.Add(n.Id);
            _firstBuild = false;
        }
        _rebuilding = true;
        foreach (var vm in Flatten(roots))
        {
            vm.IsExpanded = _expanded.Contains(vm.Id);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TreeNodeVm.IsExpanded))
                {
                    if (vm.IsExpanded) _expanded.Add(vm.Id); else _expanded.Remove(vm.Id);
                }
            };
        }
        var keep = _selectedId;
        Tree.ItemsSource = roots;
        _rebuilding = false;
        _selectedId = keep;
        var sel = Flatten(roots).FirstOrDefault(v => v.Id == _selectedId);
        if (sel != null)
        {
            sel.IsSelected = true;
            ShowEditor(sel);
        }
        else ShowEditor(null);
        StagedNodes = _nodes;
        TreeShown?.Invoke(_nodes, _selectedId);
        RenderOverview();
    }

    /// <summary>The overview banner: policies, computers, software, updates and the update cache at a glance.</summary>
    void RenderOverview()
    {
        var policies = _nodes.Where(n => n.IsPolicy).ToList();
        var enabled = policies.Count(p => p.Enabled);
        var folders = _nodes.Count(n => n.IsFolder);
        var placed = _clients.Count(c => _placements.GetValueOrDefault(c.Id) != null);
        var unassigned = _clients.Count - placed;
        var waiting = _clients.Count(c => c.Record.AwaitingPolicyCode != null);
        var apps = policies.Where(p => p.Enabled).SelectMany(p => p.Items).Select(i => i.Key).Distinct().Count();
        var manualPolicies = policies.Count(p => p.Enabled && p.UpdateMode == PolicyUpdateMode.Manual);
        var updates = CurrentUpdates().Where(u => !HeldNow(u) && !ExcludedNow(u)).ToList();
        var needApproval = updates.Count(u => u.Mode == PolicyUpdateMode.Manual && !u.AutoApproved);
        var cache = ServerContext.Snapshot?.Cache;
        var online = _clients.Count(c => c.Online && c.Record.Status == ClientStatus.Approved);
        OverviewTiles.ItemsSource = new List<OverviewTile>
        {
            new("\uEA18", "Policies", policies.Count.ToString(), policies.Count == enabled ? "all enabled" : $"{enabled} enabled · {policies.Count - enabled} disabled", policies.Count > enabled ? "warning" : "accent",
                $"{policies.Count} policies, {folders} folder(s). {manualPolicies} policy(ies) deploy updates manually."),
            new("\uE8B7", "Folders", folders.ToString(), "for organising", "neutral", "Folders organise policies; they hold no software of their own."),
            new("\uE756", "Linux", _linux.Count.ToString(), _linux.Count == 0 ? "add with + Linux computer" : $"{_linux.Count(h => h.Updates.Count > 0)} need updates · {_linux.Count(h => h.RebootRequired)} need restart",
                _linux.Any(h => h.LastError != null) ? "danger" : _linux.Any(h => h.Updates.Count > 0) ? "warning" : "success",
                $"{_linux.Count} Linux computer(s) managed over SSH. {_linux.Count(h => h.LastError != null)} can't be reached."),
            new("\uE7F4", "Windows", placed.ToString(), unassigned > 0 ? $"{unassigned} unassigned" : $"{online} online", unassigned > 0 ? "warning" : "success",
                $"{placed} placed in a policy or folder, {unassigned} unassigned, {online} online now." + (waiting > 0 ? $" {waiting} waiting for their policy to be imported." : "")),
            new("\uE71D", "Apps managed", apps.ToString(), "in enabled policies", "accent", "Distinct apps deployed by enabled policies."),
            new("\uE896", "Updates", updates.Count.ToString(), needApproval > 0 ? $"{needApproval} need approval" : updates.Count > 0 ? "installing on schedule" : "all up to date",
                needApproval > 0 ? "warning" : updates.Count > 0 ? "accent" : "success", "Updates found on agents for policy software (held and excluded versions not counted). Click Updates to review."),
            cache is { Settings.Enabled: true }
                ? new OverviewTile("\uE8B7", "Update cache", Core.Repository.LocalRepository.Gb(cache.TotalBytes), $"of {cache.Settings.QuotaGb} GB · {cache.Packages.Count} version(s)", cache.TotalBytes > cache.QuotaBytes * 0.9 ? "warning" : "neutral",
                    $"{cache.Folder}. Last scan: {(cache.LastScan == null ? "never" : Ui.Relative(cache.LastScan))}.")
                : new OverviewTile("\uE8B7", "Update cache", "Off", cache?.LastScan != null ? $"last scan {Ui.Relative(cache.LastScan)}" : "Settings → Update cache", "neutral", "Turn on in Settings to keep updates on the server for agents and roll-backs."),
        };
    }

    TreeNodeVm BuildNode(PolicyNode n, TreeNodeVm? parent)
    {
        var computers = _clients.Where(c => _placements.GetValueOrDefault(c.Id) == n.Id).ToList();
        var linuxHere = _linux.Where(h => _placements.GetValueOrDefault(h.Id) == n.Id).ToList();
        var inherits = PolicyTree.Inherits(_nodes, n);
        var pcs = computers.Count + linuxHere.Count > 0 ? $"{computers.Count + linuxHere.Count} computer(s)" : "";
        string detail, tip;
        if (n.IsPolicy)
        {
            detail = string.Join(" · ", new[] { n.IsLinux ? "Linux" : "Windows", n.Enabled ? "" : "DISABLED", n.IsLinux ? $"{n.Items.Count} package(s)" : $"{n.Items.Count} app(s)", inherits ? "+ inherited" : "", pcs }.Where(s => s.Length > 0));
            tip = (n.IsLinux ? "Linux policy" : "Windows policy") + (inherits ? $" · also inherits from \"{Path(PolicyTree.NearestPolicyAbove(_nodes, n))}\"" : "");
        }
        else
        {
            var policies = _nodes.Count(x => x.IsPolicy && x.Id != n.Id && IsDescendant(x.Id, n.Id));
            detail = string.Join(" · ", new[] { policies > 0 ? $"{policies} polic{(policies == 1 ? "y" : "ies")}" : "", pcs }.Where(s => s.Length > 0));
            var from = n.ParentId == null ? n.InheritFromPolicyId : PolicyTree.NearestPolicyAbove(_nodes, n);
            tip = inherits ? $"{(n.ParentId == null ? "Folder" : "Sub-folder")} · inherits software from \"{Path(from)}\"" : $"{(n.ParentId == null ? "Folder" : "Sub-folder")} · no inherited software";
        }
        var (cg, ct, ctip) = PolicyMarker(n);
        var vm = new TreeNodeVm { Kind = n.IsPolicy ? TreeKind.Policy : TreeKind.Folder, Id = n.Id, Name = n.Name, Detail = detail, Tip = n.Enabled ? tip : tip + " · disabled", Inherits = inherits, Disabled = n.IsPolicy && !n.Enabled, IsLinux = n.IsLinux, Parent = parent,
            ComplianceGlyph = cg, ComplianceTone = ct, ComplianceTip = ctip };
        foreach (var child in ChildrenOf(n.Id)) vm.Children.Add(BuildNode(child, vm));
        AddComputers(vm, computers);
        AddLinuxComputers(vm, linuxHere);
        return vm;
    }

    static void AddComputers(TreeNodeVm parent, IEnumerable<ClientView> clients)
    {
        foreach (var c in clients.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            var tone = c.Record.Status switch
            {
                ClientStatus.Pending => "warning",
                ClientStatus.PreStaged => "neutral",
                _ => c.Online ? "success" : "danger",
            };
            var (cg, ct, ctip) = EndpointMarker(c.Id);
            parent.Children.Add(new TreeNodeVm { Kind = TreeKind.Computer, Id = c.Id, Name = c.Name, Detail = c.Record.Code, StatusTone = tone, Tip = $"{c.Hostname} · {string.Join(", ", c.Record.IpAddresses)} · {c.StatusText}", Parent = parent,
                ComplianceGlyph = cg, ComplianceTone = ct, ComplianceTip = ctip });
        }
    }

    void AddLinuxComputers(TreeNodeVm parent, IEnumerable<Core.Linux.LinuxHost> hosts)
    {
        foreach (var h in hosts.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
        {
            var busy = LinuxBusy(h.Id);
            var tone = h.IdentityMismatch ? "danger" : h.LastError != null ? "danger" : h.LastContact == null ? "neutral" : h.Updates.Count > 0 || h.RebootRequired ? "warning" : "success";
            var detail = h.Updates.Count > 0 ? $"{h.Code} · {h.Updates.Count} update(s)" : h.Code;
            parent.Children.Add(new TreeNodeVm
            {
                Kind = TreeKind.LinuxComputer, Id = h.Id, Name = h.Name, Detail = detail, StatusTone = tone, Parent = parent,
                Tip = $"{h.Os.PrettyName} · {h.Address}" + (busy != null ? $" · {busy}" : h.LastError != null ? $" · {h.LastError}" : h.RebootRequired ? " · restart needed" : ""),
                ComplianceGlyph = EndpointMarker(h.Id).Glyph, ComplianceTone = EndpointMarker(h.Id).Tone, ComplianceTip = EndpointMarker(h.Id).Tip,
            });
        }
    }

    static IEnumerable<TreeNodeVm> Flatten(IEnumerable<TreeNodeVm> items)
    {
        foreach (var i in items)
        {
            yield return i;
            foreach (var c in Flatten(i.Children)) yield return c;
        }
    }

    TreeNodeVm? Selected => Tree.SelectedItem as TreeNodeVm;

    void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_rebuilding) return;
        var vm = e.NewValue as TreeNodeVm;
        _selectedId = vm?.Id;
        ShowEditor(vm);
        TreeShown?.Invoke(_nodes, _selectedId);
    }

    // ------------------------------------------------------------------ context menu

    void Tree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var vm = ItemAt(e.OriginalSource as DependencyObject);
        var menu = new ContextMenu();
        MenuItem Item(string text, Action act, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
            return mi;
        }

        if (vm == null)
        {
            Item("New policy", () => CreateNode(null, PolicyNodeKind.Policy));
            Item("New folder", () => CreateNode(null, PolicyNodeKind.Folder));
        }
        else
        {
            vm.IsSelected = true;
            switch (vm.Kind)
            {
                case TreeKind.Folder:
                case TreeKind.Policy:
                    Item("Recheck now", () => _ = RecheckNodeAsync(vm.Id));
                    menu.Items.Add(new Separator());
                    Item("New policy here", () => CreateNode(vm.Id, PolicyNodeKind.Policy));
                    Item("New sub-folder here", () => CreateNode(vm.Id, PolicyNodeKind.Folder));
                    menu.Items.Add(new Separator());
                    Item("Rename…", () => Rename(vm.Id));
                    if (vm.Kind == TreeKind.Policy && Node(vm.Id) is { } pn)
                        Item(pn.Enabled ? "Disable policy" : "Enable policy", () => SetEnabled(pn, !pn.Enabled));
                    Item("Move to top level", () => MoveNode(vm.Id, null), Node(vm.Id)?.ParentId != null);
                    if (Node(vm.Id) is { } ln && (ln.IsLinux || ln.IsFolder))
                    {
                        menu.Items.Add(new Separator());
                        Item("Add Linux computer here…", () => _ = AddLinuxAsync(vm.Id));
                    }
                    menu.Items.Add(new Separator());
                    Item(vm.Kind == TreeKind.Policy ? "Delete policy" : "Delete folder", () => DeleteNode(vm.Id));
                    break;
                case TreeKind.LinuxComputer:
                    Item("Check now", () => _ = LinuxActionAsync("check", new List<string> { vm.Id }));
                    Item("Install updates now", () => _ = LinuxActionAsync("update", new List<string> { vm.Id }));
                    Item("Restart", () => _ = LinuxActionAsync("restart", new List<string> { vm.Id }));
                    menu.Items.Add(new Separator());
                    Item("Move to…", () => MoveComputers(new List<string> { vm.Id }));
                    Item("Remove from Software Centre", () => _ = RemoveLinuxAsync(vm.Id));
                    break;
                case TreeKind.Computer:
                    Item("Recheck now", () => _ = TroubleshootUi.RecheckAsync(new(), new List<string> { vm.Id }));
                    Item("Troubleshoot…", () => TroubleshootUi.Open(vm.Id));
                    menu.Items.Add(new Separator());
                    Item("Move to…", () => MoveComputers(new List<string> { vm.Id }));
                    Item("Verify policy", () => VerifyThis_Click(this, new RoutedEventArgs()));
                    Item("Reinstall agent…", () => Reinstall_Click(this, new RoutedEventArgs()));
                    break;
                case TreeKind.Unassigned:
                    Item("New policy", () => CreateNode(null, PolicyNodeKind.Policy));
                    Item("New folder", () => CreateNode(null, PolicyNodeKind.Folder));
                    break;
            }
        }
        menu.PlacementTarget = Tree;
        menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>
    /// "Recheck now" on a policy or folder: every computer in it, at any depth, re-applies its policy straight away —
    /// failed installs are retried and anything newly added is installed (no need to re-add an app to kick it).
    /// </summary>
    async Task RecheckNodeAsync(string nodeId)
    {
        if (_changes > 0)
        {
            Ui.Info("Recheck", "Apply (or discard) your pending policy changes first, so the computers recheck against what you see here.");
            return;
        }
        var node = Node(nodeId);
        var count = _clients.Count(c => PolicyTree.Receives(_nodes, _placements.GetValueOrDefault(c.Id), nodeId) || IsAtOrUnder(_placements.GetValueOrDefault(c.Id), nodeId))
                    + _linux.Count(h => IsAtOrUnder(_placements.GetValueOrDefault(h.Id), nodeId));
        if (!Ui.Confirm("Recheck now", $"Re-apply \"{node?.Name}\" on its {count} computer(s) now? Failed installs are retried and anything missing is installed. " +
                                       "It counts as a manual deployment: Compliance Policies in Audit Only don't hold it, emergency suspensions do.", "Recheck")) return;
        await TroubleshootUi.RecheckAsync(new List<string> { nodeId }, new());
    }

    bool IsAtOrUnder(string? placement, string nodeId)
    {
        var guard = 0;
        for (var cur = placement; cur != null && guard++ < 64; cur = Node(cur)?.ParentId)
            if (cur == nodeId) return true;
        return false;
    }

    // ------------------------------------------------------------------ drag & drop

    static TreeNodeVm? ItemAt(DependencyObject? d)
    {
        while (d != null && d is not TreeViewItem && d is not TreeView) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return (d as TreeViewItem)?.DataContext as TreeNodeVm;
    }

    void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(Tree);
        _dragItem = ItemAt(e.OriginalSource as DependencyObject);
    }

    void Tree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null) return;
        if (_dragItem.Kind is not (TreeKind.Computer or TreeKind.LinuxComputer or TreeKind.Folder or TreeKind.Policy)) return;
        var pos = e.GetPosition(Tree);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = _dragItem;
        _dragItem = null;
        DragDrop.DoDragDrop(Tree, new DataObject(typeof(TreeNodeVm), item), DragDropEffects.Move);
        ClearHighlight();
    }

    /// <summary>
    /// Where a dragged item would land: a node id, "" for Unassigned (computers) / top level (policies and folders),
    /// or null if the drop isn't allowed.
    /// </summary>
    string? DropTarget(TreeNodeVm dragged, TreeNodeVm? target)
    {
        if (dragged.IsComputer)
        {
            if (target == null) return null;
            var where = target.Kind switch
            {
                TreeKind.Unassigned => "",
                TreeKind.Policy or TreeKind.Folder => target.Id,
                TreeKind.Computer or TreeKind.LinuxComputer => target.NodeId ?? "",
                _ => null,
            };
            // Windows computers only go in Windows policies, Linux computers only in Linux policies (folders take both).
            if (where is { Length: > 0 } && Node(where) is { IsPolicy: true } p && p.IsLinux != (dragged.Kind == TreeKind.LinuxComputer)) return null;
            return where;
        }
        // Policies and folders keep their kind wherever they go. Empty space / Unassigned = top level.
        var into = target == null || target.Kind == TreeKind.Unassigned ? "" : target.IsComputer ? target.NodeId ?? "" : target.Id;
        if (into.Length > 0 && (into == dragged.Id || IsDescendant(into, dragged.Id))) return null;
        // A policy can't sit directly inside a policy of the other platform.
        if (into.Length > 0 && Node(dragged.Id) is { IsPolicy: true } d && Node(into) is { IsPolicy: true } t && t.IsLinux != d.IsLinux) return null;
        return into;
    }

    void Tree_DragOver(object sender, DragEventArgs e)
    {
        var dragged = e.Data.GetData(typeof(TreeNodeVm)) as TreeNodeVm;
        var target = ItemAt(e.OriginalSource as DependencyObject);
        var into = dragged == null ? null : DropTarget(dragged, target);
        e.Effects = into != null ? DragDropEffects.Move : DragDropEffects.None;
        var highlight = into is { Length: > 0 } ? (target!.IsComputer ? target.Parent : target)
            : into == "" && target?.Kind == TreeKind.Unassigned ? target : null;
        if (highlight != _dropHighlight)
        {
            ClearHighlight();
            if (highlight != null) { highlight.IsDropTarget = true; _dropHighlight = highlight; }
        }
        e.Handled = true;
    }

    void Tree_DragLeave(object sender, DragEventArgs e) => ClearHighlight();

    void ClearHighlight()
    {
        if (_dropHighlight != null) _dropHighlight.IsDropTarget = false;
        _dropHighlight = null;
    }

    void Tree_Drop(object sender, DragEventArgs e)
    {
        ClearHighlight();
        if (e.Data.GetData(typeof(TreeNodeVm)) is not TreeNodeVm dragged) return;
        var target = DropTarget(dragged, ItemAt(e.OriginalSource as DependencyObject));
        if (target == null) return;
        var nodeId = target.Length == 0 ? null : target;
        e.Handled = true;

        if (dragged.IsComputer)
        {
            if (_placements.GetValueOrDefault(dragged.Id) == nodeId) return;
            _placements[dragged.Id] = nodeId;
            _expanded.Add(nodeId ?? "__unassigned");
            _selectedId = dragged.Id;
            MarkChanged();
            BuildTree();
        }
        else MoveNode(dragged.Id, nodeId);
    }

    void MoveNode(string id, string? newParent)
    {
        var node = Node(id);
        if (node == null || node.ParentId == newParent) return;
        if (newParent != null && (newParent == id || IsDescendant(newParent, id))) return;
        if (node.IsFolder && NameClash(node, node.Name, newParent, useParent: true) is { } clash)
        {
            Ui.Info("Duplicate name", clash + " Rename one of them first.");
            return;
        }
        node.ParentId = newParent;
        node.Order = ChildrenOf(newParent).Count();
        if (newParent != null) node.InheritFromPolicyId = null;          // only top-level folders pick a policy to inherit
        _nodes.Where(n => n.ParentId == null && n.InheritFromPolicyId == id && node.ParentId != null).ToList()
              .ForEach(n => n.InheritFromPolicyId = null);              // that policy is no longer top-level
        // A folder moved under a policy sorts computers: they keep the policy above (unless it has policies of its own).
        PolicyTree.ReattachFolders(_nodes);
        if (newParent != null) _expanded.Add(newParent);
        _selectedId = id;
        MarkChanged();
        BuildTree();
    }

    // ------------------------------------------------------------------ editor

    void ShowEditor(TreeNodeVm? vm)
    {
        EmptyPanel.Visibility = FolderPanel.Visibility = PolicyPanel.Visibility = ComputerPanel.Visibility = UnassignedPanel.Visibility = UpdatesPanel.Visibility =
            LinuxPolicyPanel.Visibility = LinuxHostPanel.Visibility = Visibility.Collapsed;
        RenderUpdatesButton();
        if (ShowComplianceInstead(vm)) return;

        if (vm == null && _selectedId == UpdatesId) { ShowUpdates(); return; }
        if (vm == null || vm.Kind == TreeKind.Unassigned)
        {
            if (vm?.Kind == TreeKind.Unassigned) ShowUnassigned();
            else EmptyPanel.Visibility = Visibility.Visible;
            return;
        }
        if (vm.Kind == TreeKind.Computer) { ShowComputer(vm); RenderEndpointCompliance(vm.Id, CompComplianceHost); return; }
        if (vm.Kind == TreeKind.LinuxComputer) { ShowLinuxHost(vm.Id); RenderEndpointCompliance(vm.Id, LhComplianceHost); return; }

        var node = Node(vm.Id);
        if (node == null) { EmptyPanel.Visibility = Visibility.Visible; return; }
        _loadingEditor = true;
        try
        {
            if (node.IsLinux) ShowLinuxPolicy(node);
            else if (node.IsPolicy) ShowPolicy(node);
            else ShowFolder(node);
        }
        finally { _loadingEditor = false; }
        RenderNodeCompliance(node);
    }

    void ShowFolder(PolicyNode node)
    {
        FolderPanel.Visibility = Visibility.Visible;
        var isRoot = node.ParentId == null;
        FolderKindText.Text = isRoot ? "FOLDER" : "SUB-FOLDER";
        FolderPathText.Text = $"{(string.IsNullOrEmpty(node.Code) ? "New" : node.Code)}   ·   {Path(node.Id)}";
        FolderNameError.Visibility = Visibility.Collapsed;
        FolderName.Text = node.Name;
        FolderDesc.Text = node.Description ?? "";

        // Sub-folder: inherit the policy above (on by default). Top-level folder: optionally inherit a top-level policy.
        var above = isRoot ? null : PolicyTree.NearestPolicyAbove(_nodes, new PolicyNode { ParentId = node.ParentId });
        FolderInherit.Visibility = !isRoot && above != null ? Visibility.Visible : Visibility.Collapsed;
        FolderInherit.Content = $"Inherit software from the policy above (\"{Node(above)?.Name}\")";
        FolderInherit.IsChecked = node.InheritParent;

        RootInheritPanel.Visibility = isRoot ? Visibility.Visible : Visibility.Collapsed;
        if (isRoot)
        {
            var options = new List<NodeLine> { new(null, "None — this folder's software comes from the policies inside it") };
            options.AddRange(_nodes.Where(n => n.IsPolicy && n.ParentId == null).OrderBy(n => n.Name).Select(n => new NodeLine(n.Id, n.Name)));
            RootInheritCombo.ItemsSource = options;
            RootInheritCombo.SelectedItem = options.FirstOrDefault(o => o.Id == node.InheritFromPolicyId) ?? options[0];
        }

        var policies = _nodes.Where(n => n.IsPolicy && IsDescendant(n.Id, node.Id))
            .Select(n => new NodeLine(n.Id, $"{RelativePath(n.Id, node.Id)}   ·   {n.Items.Count} app(s)")).OrderBy(l => l.Label).ToList();
        FolderPolicies.ItemsSource = policies;
        FolderPoliciesHeader.Text = $"Policies in this folder ({policies.Count})";

        var effective = Effective(node.Id);
        FolderSoftware.ItemsSource = effective;
        FolderSoftwareHeader.Text = effective.Count > 0
            ? $"Software computers placed directly here receive ({effective.Count})"
            : "Computers placed directly here receive no software — folders only organise. Add a policy inside, or turn on inheritance.";

        var here = ComputersAt(node.Id);
        FolderComputers.ItemsSource = here;
        FolderComputersHeader.Text = $"Computers here ({here.Count})";
    }

    string RelativePath(string nodeId, string ancestorId)
    {
        var parts = new List<string>();
        var cur = Node(nodeId);
        var guard = 0;
        while (cur != null && cur.Id != ancestorId && guard++ < 64) { parts.Insert(0, cur.Name); cur = Node(cur.ParentId); }
        return string.Join(" › ", parts);
    }

    /// <summary>The update-settings box is shared by Windows and Linux policy editors; move it to the one shown.</summary>
    void PlaceUpdateSettings(Panel host)
    {
        if (UpdateSettingsBox.Parent == host) return;
        (UpdateSettingsBox.Parent as Panel)?.Children.Remove(UpdateSettingsBox);
        host.Children.Add(UpdateSettingsBox);
    }

    void ShowPolicy(PolicyNode node)
    {
        PolicyPanel.Visibility = Visibility.Visible;
        PlaceUpdateSettings(WinSettingsHost);
        FillWinDeploy(node);
        PolicyPathText.Text = $"{(string.IsNullOrEmpty(node.Code) ? "New" : node.Code)}   ·   {Path(node.Id)}";
        PolicyNameError.Visibility = Visibility.Collapsed;
        PolicyEnabled.IsChecked = node.Enabled;
        DisabledBanner.Visibility = node.Enabled ? Visibility.Collapsed : Visibility.Visible;
        var modes = new List<NodeLine>
        {
            new("0", "Automatic — agents install updates on the schedule below"),
            new("1", "Manual — updates install only when you approve and deploy them"),
        };
        UpdateModeCombo.ItemsSource = modes;
        UpdateModeCombo.SelectedIndex = (int)node.UpdateMode;
        ShowSchedule(node);
        PolicyName.Text = node.Name;
        PolicyDesc.Text = node.Description ?? "";
        var above = node.ParentId == null ? null : PolicyTree.NearestPolicyAbove(_nodes, node);
        PolicyInherit.Visibility = above != null ? Visibility.Visible : Visibility.Collapsed;
        PolicyInherit.Content = $"Also give computers here the software from the policy above (\"{Node(above)?.Name}\")";
        PolicyInherit.IsChecked = node.InheritParent;
        var updates = UpdatesFor(node.Id);
        _ownRows = node.Items.Select(i =>
        {
            var u = updates.FirstOrDefault(x => x.Item.Key == i.Key);
            return new PolicyItemRow(i, u == null ? "" : $"{u.Available} · {u.Computers.Count} PC(s)");
        }).ToList();
        OwnItems.ItemsSource = _ownRows;
        var deployable = updates.Count(u => !HeldNow(u) && !ExcludedNow(u));
        PolicyDeployButton.Content = deployable > 0 ? $"Deploy all ({deployable})" : "No updates";
        PolicyDeployButton.IsEnabled = deployable > 0;
        RenderPolicyUpdates(node, updates);
        RenderInherited(node);
        // Computers placed in the policy and in folders below it (folders only sort them).
        var here = ComputersIn(node.Id);
        PolicyComputers.ItemsSource = here;
        var below = here.Count(c => _placements.GetValueOrDefault(c.Id) != node.Id);
        PolicyComputersHeader.Text = below > 0 ? $"Computers in this policy ({here.Count}, {below} in folders below)" : $"Computers in this policy ({here.Count})";
    }

    /// <summary>Updates found by agents (and by the server's scan) for the software in this policy, with their status.</summary>
    void RenderPolicyUpdates(PolicyNode node, List<PolicyUpdate> updates)
    {
        var snap = ServerContext.Snapshot;
        var cache = snap?.Cache;
        var receiving = _clients.Where(c => c.Record.Status == ClientStatus.Approved && PolicyTree.EffectiveItems(_nodes, c.Record.PolicyNodeId).Any(e => e.FromNodeId == node.Id)).ToList();
        var rows = new List<PolicyUpdateRow>();
        foreach (var item in node.Items)
        {
            var u = updates.FirstOrDefault(x => x.Item.Key == item.Key);
            var latest = cache?.Latest.FirstOrDefault(l => l.Key == item.Key)?.Latest;
            var installed = receiving.Select(c => c.Record.Inventory.FirstOrDefault(p => Core.Packages.PackageInfo.MakeKey(p.Source, p.Id) == item.Key)?.Version)
                .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct().ToList();
            var available = u?.Available ?? latest;
            if (available == null) continue;
            if (u == null && (installed.Count == 0 || installed.All(v => !Core.Util.SemVer.IsNewer(available, v)))) continue;
            if (u != null && latest != null && Core.Util.SemVer.IsNewer(latest, available)) available = latest;
            var cached = cache == null || !cache.Settings.Enabled ? "Off"
                : cache.Packages.Any(p => p.Key == item.Key && p.Version == available) ? "Yes" : "No";
            var status = item.HoldUpdates ? "On hold"
                : item.ExcludedVersions.Contains(available, StringComparer.OrdinalIgnoreCase) ? "Version excluded"
                : !string.IsNullOrWhiteSpace(item.Version) ? $"Pinned to {item.Version}"
                : !node.Enabled ? "Policy disabled"
                : item.AutoApproveUpdates ? "Auto-approved"
                : node.UpdateMode == PolicyUpdateMode.Manual ? "Waiting for approval"
                : $"Automatic ({(node.Schedule ?? new UpdateSchedule()).Describe()})";
            rows.Add(new PolicyUpdateRow
            {
                Item = item, U = u, Installed = installed.Count == 0 ? "—" : string.Join(", ", installed.Take(3)) + (installed.Count > 3 ? "…" : ""),
                Available = available, CachedText = cached,
                ComputersText = u == null ? "not reported yet" : u.Computers.Count == 1 ? u.Computers[0].Hostname : $"{u.Computers.Count} computers",
                Status = status,
            });
        }
        PolicyUpdatesGrid.ItemsSource = rows;
        PolicyUpdatesHeader.Text = $"Updates for software in this policy ({rows.Count})";
        PolicyUpdatesEmpty.Text = rows.Count > 0 ? "" : node.Items.Count == 0 ? "Add software to see its updates here." : "Everything in this policy is up to date.";
        PolicyUpdatesEmpty.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    async void ApprovePolicyUpdates_Click(object sender, RoutedEventArgs e)
    {
        var rows = PolicyUpdatesGrid.SelectedItems.OfType<PolicyUpdateRow>().ToList();
        if (rows.Count == 0) { Ui.Info("Nothing selected", "Select the updates to approve (Ctrl/Shift for several)."); return; }
        var blocked = rows.Where(r => r.Item.HoldUpdates || r.Excluded).Select(r => r.Software).ToList();
        if (blocked.Count > 0) { Ui.Info("Can't approve", $"Untick Hold or allow the excluded version first: {string.Join(", ", blocked)}."); return; }
        var notReported = rows.Where(r => r.U == null).Select(r => r.Software).ToList();
        if (notReported.Count > 0 && rows.All(r => r.U == null))
        {
            Ui.Info("Not reported by agents yet", $"No computer in this policy has reported this update yet ({string.Join(", ", notReported)}). Agents report updates with their inventory; approve it once they do.");
            return;
        }
        await DeployAsync(rows.Where(r => r.U != null).Select(r => r.U!).ToList());
    }

    void ExcludeVersions_Click(object sender, RoutedEventArgs e)
    {
        var rows = PolicyUpdatesGrid.SelectedItems.OfType<PolicyUpdateRow>().ToList();
        if (rows.Count == 0) { Ui.Info("Nothing selected", "Select the update versions to exclude."); return; }
        foreach (var r in rows.Where(r => !r.Excluded)) r.Item.ExcludedVersions.Add(r.Available);
        MarkChanged();
        if (SelectedNode is { IsPolicy: true } n) { _loadingEditor = true; try { ShowPolicy(n); } finally { _loadingEditor = false; } }
    }

    void AllowExcluded_Click(object sender, RoutedEventArgs e)
    {
        var items = PolicyUpdatesGrid.SelectedItems.OfType<PolicyUpdateRow>().Select(r => r.Item)
            .Concat(OwnItems.SelectedItems.OfType<PolicyItemRow>().Select(r => r.Item)).Where(i => i.ExcludedVersions.Count > 0).Distinct().ToList();
        if (items.Count == 0) { Ui.Info("Nothing to allow", "Select an app (in either list) that has excluded versions."); return; }
        foreach (var i in items) i.ExcludedVersions.Clear();
        MarkChanged();
        if (SelectedNode is { IsPolicy: true } n) { _loadingEditor = true; try { ShowPolicy(n); } finally { _loadingEditor = false; } }
    }

    void PolicyEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true } node) return;
        SetEnabled(node, PolicyEnabled.IsChecked == true);
    }

    void SetEnabled(PolicyNode node, bool enabled)
    {
        if (node.Enabled == enabled) return;
        node.Enabled = enabled;
        MarkChanged();
        BuildTree();
    }

    async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true } node) return;
        if (OwnItems.SelectedItems.OfType<PolicyItemRow>().ToList() is not { Count: 1 } sel) { Ui.Info("Select one app", "Select the app to roll back in “Software in this policy”."); return; }
        var item = sel[0].Item;
        if (_changes > 0) { Ui.Info("Apply changes first", "Apply (or discard) your unsaved policy changes before rolling back."); return; }
        var cache = ServerContext.Snapshot?.Cache;
        var cachedVersions = cache?.Packages.Where(p => p.Key == item.Key).OrderByDescending(p => p.Version, Comparer<string>.Create((a, b) => Core.Util.SemVer.Compare(a, b))).Select(p => p.Version).ToList() ?? new();
        var installed = _clients.Select(c => c.Record.Inventory.FirstOrDefault(p => Core.Packages.PackageInfo.MakeKey(p.Source, p.Id) == item.Key)?.Version).Where(v => v != null).Distinct().ToList();
        var form = new FormDialog(Window.GetWindow(this), $"Roll back {item.DisplayName}",
            $"Every computer that gets {item.DisplayName} from “{node.Name}” reinstalls the version you choose, and the policy is pinned to it so it isn't updated again until you clear the pinned version.\n\nInstalled now: {(installed.Count == 0 ? "unknown" : string.Join(", ", installed))}.", "Roll back");
        if (cachedVersions.Count > 0)
            form.Choice("cached", "Versions in the server's update cache", cachedVersions.Select(v => ($"{v}  (cached on the server)", v)).Prepend(("Another version (type it below)", "")), cachedVersions.Count > 1 ? cachedVersions[1] : cachedVersions[0]);
        else
            form.Note(cache?.Settings.Enabled == true ? "The update cache has no versions of this app yet. Type a version; the server downloads it into the cache first if it can." : "The update cache is off (Settings → Update cache). Agents download the version you type from the internet.");
        form.Text("version", "Version", "", "e.g. 1.2.3 — leave empty to use the cached version selected above.");
        form.Validate(f => (cachedVersions.Count > 0 ? f.V<string>("cached") : "") is { Length: > 0 } || f.S("version").Length > 0 ? null : "Choose a cached version or type one.");
        if (!form.ShowForm()) return;
        var version = form.S("version").Length > 0 ? form.S("version") : form.V<string>("cached")!;
        var result = await ServerContext.GetAsync(c => c.RollbackAsync(node.Id, new RollbackRequest { Key = item.Key, Version = version }));
        if (result == null) return;
        await ServerContext.RefreshAsync();
        LoadFromServer();
        ShowApplied($"✓ Rolling back to {version} on {result.Computers} computer(s){(result.FromCache ? " from the update cache" : "")}");
    }

    void RenderInherited(PolicyNode node)
    {
        var inherited = PolicyTree.EffectiveItems(_nodes, node.Id).Where(x => x.FromNodeId != node.Id)
            .Select(x => new SoftwareLine(x.Item.DisplayName, x.Item.SourceLabel, Path(x.FromNodeId))).ToList();
        InheritedItems.ItemsSource = inherited;
        InheritedHeader.Text = inherited.Count > 0 ? $"Inherited from above ({inherited.Count})" : "Inherited from above: nothing";
    }

    List<ComputerLine> ComputersAt(string? nodeId) =>
        _clients.Where(c => _placements.GetValueOrDefault(c.Id) == nodeId).OrderBy(c => c.Name)
            .Select(c => new ComputerLine(c.Id, $"{c.Name}   ·   {c.Record.Code}   ·   {c.StatusText}"))
            .Concat(_linux.Where(h => _placements.GetValueOrDefault(h.Id) == nodeId).OrderBy(h => h.Name)
                .Select(h => new ComputerLine(h.Id, $"{h.Name}   ·   {h.Code}   ·   Linux ({h.Os.PrettyName})"))).ToList();

    /// <summary>Windows computers that get this (Windows) policy: placed in it, or in folders (at any depth) below it.</summary>
    List<ComputerLine> ComputersIn(string policyId)
    {
        string Where(string id)
        {
            var placed = _placements.GetValueOrDefault(id);
            return placed == null || placed == policyId ? "" : $"   ·   in {RelativePath(placed, policyId)}";
        }
        return _clients.Where(c => PolicyTree.Receives(_nodes, _placements.GetValueOrDefault(c.Id), policyId)).OrderBy(c => c.Name)
            .Select(c => new ComputerLine(c.Id, $"{c.Name}   ·   {c.Record.Code}   ·   {c.StatusText}{Where(c.Id)}")).ToList();
    }

    void ShowUnassigned()
    {
        UnassignedPanel.Visibility = Visibility.Visible;
        var here = ComputersAt(null);
        UnassignedList.ItemsSource = here;
        UnassignedHeader.Text = $"Unassigned computers ({here.Count})";
    }

    void ShowComputer(TreeNodeVm vm)
    {
        var c = _clients.FirstOrDefault(x => x.Id == vm.Id);
        if (c == null) return;
        ComputerPanel.Visibility = Visibility.Visible;
        var r = c.Record;
        var nodeId = _placements.GetValueOrDefault(c.Id);
        CompName.Text = r.Name;
        CompEditor.ShowWindows(r);
        CompInfo.Text = $"Identifier: {r.Code}\nStatus: {c.StatusText}\nPlaced in: {Path(nodeId)}{(nodeId != r.PolicyNodeId ? "  (not applied yet)" : "")}\n" +
                        $"IP: {string.Join(", ", r.IpAddresses)} · MAC: {string.Join(", ", r.Macs)}\n{r.OsVersion}";
        var lines = Effective(nodeId);
        lines.AddRange(r.Items.Select(i => new SoftwareLine(i.DisplayName, i.SourceLabel, "This computer only")));
        CompSoftware.ItemsSource = lines;

        var v = r.Verification;
        var tone = v?.Ok == true ? "Success" : v?.Ok == false ? "Danger" : "Neutral";
        VerifyBorder.SetResourceReference(Border.BackgroundProperty, tone == "Neutral" ? "NeutralSoftBrush" : tone + "SoftBrush");
        VerifyText.Text = v == null ? "Policy not verified yet. Click Verify policy to ask the agent to confirm."
            : v.At == null ? $"Verification requested {Ui.Relative(v.RequestedAt)}: waiting for the agent to check in."
            : $"{v.Detail} ({Ui.Relative(v.At)})";
    }

    async void VerifyThis_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Kind: TreeKind.Computer } vm) return;
        if (await ServerContext.RunAsync(c => c.VerifyClientAsync(vm.Id)))
            ShowApplied("✓ Verification requested — result appears at the agent's next check-in");
    }

    async void VerifyAll_Click(object sender, RoutedEventArgs e)
    {
        if (await ServerContext.RunAsync(c => c.VerifyPoliciesAsync()))
            ShowApplied("✓ Verification requested from every agent");
    }

    async void Reinstall_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Kind: TreeKind.Computer } vm) return;
        var c = _clients.FirstOrDefault(x => x.Id == vm.Id);
        if (c == null) return;
        await AgentDeployFlow.DeployAsync(Window.GetWindow(this), new[] { c.Hostname }, reinstall: true);
    }

    PolicyNode? SelectedNode => Node(Selected?.Id);

    void RefreshTreeLabelsSoon()
    {
        // Rebuild after typing settles so names/details in the tree stay current without stealing focus on every key.
        _labelTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _labelTimer.Stop();
        _labelTimer.Tick -= LabelTick;
        _labelTimer.Tick += LabelTick;
        _labelTimer.Start();
    }
    DispatcherTimer? _labelTimer;
    void LabelTick(object? s, EventArgs e)
    {
        _labelTimer!.Stop();
        if (Keyboard.FocusedElement is TextBox tb)
        {
            var caret = tb.CaretIndex;
            BuildTree();
            tb = tb.Name switch
            {
                nameof(FolderName) => FolderName, nameof(PolicyName) => PolicyName, nameof(FolderDesc) => FolderDesc,
                nameof(LxName) => LxName, nameof(LxDesc) => LxDesc, _ => PolicyDesc,
            };
            tb.Focus();
            tb.CaretIndex = Math.Min(caret, tb.Text.Length);
        }
        else BuildTree();
    }

    void FolderName_TextChanged(object sender, TextChangedEventArgs e) => SetName(FolderName.Text);
    void PolicyName_TextChanged(object sender, TextChangedEventArgs e) => SetName(PolicyName.Text);
    void FolderDesc_TextChanged(object sender, TextChangedEventArgs e) => SetDesc(FolderDesc.Text);
    void PolicyDesc_TextChanged(object sender, TextChangedEventArgs e) => SetDesc(PolicyDesc.Text);

    void SetName(string text)
    {
        if (_loadingEditor || SelectedNode is not { } node || node.Name == text) return;
        node.Name = text;
        var error = NameClash(node, text);
        var box = node.IsLinux ? LxNameError : node.IsPolicy ? PolicyNameError : FolderNameError;
        box.Text = error ?? "";
        box.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        MarkChanged();
        RefreshTreeLabelsSoon();
    }

    /// <summary>Policy names are unique everywhere; folder names are unique among their siblings.</summary>
    string? NameClash(PolicyNode node, string name, string? parentId = null, bool useParent = false)
    {
        name = name.Trim();
        if (name.Length == 0) return "A name is required.";
        var parent = useParent ? parentId : node.ParentId;
        var clash = node.IsPolicy
            ? _nodes.FirstOrDefault(n => n != node && n.IsPolicy && n.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            : _nodes.FirstOrDefault(n => n != node && n.IsFolder && n.ParentId == parent && n.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        if (clash == null) return null;
        return node.IsPolicy ? $"A policy called \"{clash.Name}\" already exists ({Path(clash.Id)}). Policy names must be unique."
                             : $"There is already a folder called \"{clash.Name}\" here.";
    }

    void SetDesc(string text)
    {
        if (_loadingEditor || SelectedNode is not { } node || (node.Description ?? "") == text) return;
        node.Description = text;
        MarkChanged();
    }

    void FolderInherit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { } node) return;
        if (FolderInherit.IsChecked != true && !PolicyTree.HasPolicyInside(_nodes, node.Id))
        {
            // With no policy of its own inside, a folder that doesn't inherit leaves its computers with no policy at all.
            FolderInherit.IsChecked = true;
            Ui.Info("Folder inheritance", "This folder has no policy inside it, so its computers get their software from the policy above. " +
                                          "To give them different software, add a policy inside the folder first, then you can turn inheritance off.");
            return;
        }
        node.InheritParent = FolderInherit.IsChecked == true;
        MarkChanged();
        BuildTree();
    }

    void PolicyInherit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { } node) return;
        node.InheritParent = PolicyInherit.IsChecked == true;
        MarkChanged();
        BuildTree();
    }

    void RootInherit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingEditor || SelectedNode is not { ParentId: null, IsFolder: true } node || RootInheritCombo.SelectedItem is not NodeLine line) return;
        if (node.InheritFromPolicyId == line.Id) return;
        node.InheritFromPolicyId = line.Id;
        MarkChanged();
        Dispatcher.BeginInvoke(BuildTree);
    }

    void FolderPolicies_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FolderPolicies.SelectedItem is NodeLine { Id: { } id }) Select(id);
    }

    void OwnItems_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (!_loadingEditor) Dispatcher.BeginInvoke(MarkChanged);
    }

    void Hold_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingEditor) return;
        MarkChanged();
        Dispatcher.BeginInvoke(() => { if (SelectedNode is { IsPolicy: true } n) { _loadingEditor = true; try { ShowPolicy(n); } finally { _loadingEditor = false; } } });
    }

    void UpdateMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingEditor || SelectedNode is not { IsPolicy: true } node || UpdateModeCombo.SelectedIndex < 0) return;
        var mode = (PolicyUpdateMode)UpdateModeCombo.SelectedIndex;
        if (node.UpdateMode == mode) return;
        node.UpdateMode = mode;
        MarkChanged();
        _loadingEditor = true;
        try { ShowSchedule(node); } finally { _loadingEditor = false; }
    }

    // ------------------------------------------------------------------ update schedule (maintenance window + restart)

    static readonly DayOfWeek[] WeekOrder = { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };

    static List<NodeLine> MinuteOptions(params int[] minutes) =>
        minutes.Select(m => new NodeLine(m.ToString(), m < 60 ? $"{m} min" : m % 60 == 0 ? $"{m / 60} hour{(m >= 120 ? "s" : "")}" : $"{m / 60} h {m % 60} min")).ToList();

    static void SelectMinutes(ComboBox combo, List<NodeLine> options, int minutes) =>
        combo.SelectedItem = options.FirstOrDefault(o => o.Id == minutes.ToString())
                             ?? options.OrderBy(o => Math.Abs(int.Parse(o.Id!) - minutes)).First();

    static int MinutesOf(ComboBox combo, int fallback) => combo.SelectedItem is NodeLine { Id: { } id } && int.TryParse(id, out var m) ? m : fallback;

    void ShowSchedule(PolicyNode node)
    {
        node.Schedule ??= new UpdateSchedule();
        var sc = node.Schedule;
        var automatic = node.UpdateMode == PolicyUpdateMode.Automatic;

        TimingCombo.ItemsSource = new List<NodeLine>
        {
            new("0", "As soon as an update is found"),
            new("1", "During a maintenance window (days and hours)"),
            new("2", "On set days at a set time"),
        };
        TimingCombo.SelectedIndex = (int)sc.Timing;
        TimingPanel.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
        WindowPanel.Visibility = sc.Timing == UpdateTiming.Immediately ? Visibility.Collapsed : Visibility.Visible;
        FromToRow.Visibility = sc.Timing == UpdateTiming.MaintenanceWindow ? Visibility.Visible : Visibility.Collapsed;
        AtRow.Visibility = sc.Timing == UpdateTiming.Scheduled ? Visibility.Visible : Visibility.Collapsed;

        if (DayChecks.Children.Count == 0)
            foreach (var d in WeekOrder)
            {
                var cb = new CheckBox { Content = d.ToString()[..3], Tag = d, Margin = new Thickness(0, 0, 14, 0) };
                cb.Click += (_, _) => Schedule_Changed(cb, null!);
                DayChecks.Children.Add(cb);
            }
        foreach (CheckBox cb in DayChecks.Children) cb.IsChecked = sc.Days.Contains((DayOfWeek)cb.Tag);

        var hours = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToList();
        StartHourCombo.ItemsSource = hours;
        EndHourCombo.ItemsSource = hours;
        StartHourCombo.SelectedIndex = Math.Clamp(sc.StartHour, 0, 23);
        EndHourCombo.SelectedIndex = Math.Clamp(sc.EndHour, 0, 23);
        AtHourCombo.ItemsSource = Enumerable.Range(0, 24).Select(h => h.ToString("00")).ToList();
        AtHourCombo.SelectedIndex = Math.Clamp(sc.StartHour, 0, 23);
        var minutes = new[] { 0, 15, 30, 45 };
        AtMinuteCombo.ItemsSource = minutes.Select(m => m.ToString("00")).ToList();
        AtMinuteCombo.SelectedIndex = Array.IndexOf(minutes, minutes.OrderBy(m => Math.Abs(m - sc.StartMinute)).First());

        // Open apps
        CloseAppsCombo.ItemsSource = new List<NodeLine>
        {
            new("0", "Ask the user to close the app and update"),
            new("1", "Close the app automatically and update"),
            new("2", "Don't close open apps (update when closed)"),
        };
        CloseAppsCombo.SelectedIndex = (int)sc.CloseApps;
        PromptPanel.Visibility = sc.CloseApps == CloseAppsBehaviour.Prompt ? Visibility.Visible : Visibility.Collapsed;
        PromptCountCombo.ItemsSource = Enumerable.Range(1, 10).ToList();
        PromptCountCombo.SelectedItem = Math.Clamp(sc.PromptCount, 1, 10);
        var intervals = MinuteOptions(15, 30, 60, 120, 240, 480, 1440);
        PromptIntervalCombo.ItemsSource = intervals;
        SelectMinutes(PromptIntervalCombo, intervals, sc.PromptIntervalMinutes);
        ForceAfterCheck.IsChecked = sc.ForceAfterPrompts;
        var finals = MinuteOptions(1, 2, 5, 10, 15, 30, 60);
        FinalPromptCombo.ItemsSource = finals;
        SelectMinutes(FinalPromptCombo, finals, sc.FinalPromptMinutes);
        FinalPromptCombo.IsEnabled = sc.ForceAfterPrompts;

        // Restart
        RebootCombo.ItemsSource = new List<NodeLine>
        {
            new("0", "Never restart automatically"),
            new("1", "Restart only if an update needs it"),
            new("2", "Always restart after updates are installed"),
        };
        RebootCombo.SelectedIndex = (int)sc.Reboot;
        RestartPanel.Visibility = sc.Reboot == RebootBehaviour.Never ? Visibility.Collapsed : Visibility.Visible;
        RestartTimingCombo.ItemsSource = new List<NodeLine>
        {
            new("0", "Automatically, after a warning"),
            new("1", "Automatically, at a set time (e.g. overnight)"),
            new("2", "Ask the user (they can postpone)"),
        };
        if (node.IsLinux)
        {
            // Linux: no open-app prompts; restarts are announced with wall and scheduled with shutdown.
            ((List<NodeLine>)RestartTimingCombo.ItemsSource).RemoveAt(2);
            if (sc.RestartTiming == RestartTiming.AskUser) sc.RestartTiming = RestartTiming.AfterWarning;
        }
        OpenAppsSection.Visibility = node.IsLinux ? Visibility.Collapsed : Visibility.Visible;
        RestartTimingCombo.SelectedIndex = (int)sc.RestartTiming;
        RestartWarnRow.Visibility = sc.RestartTiming is RestartTiming.AfterWarning or RestartTiming.AskUser ? Visibility.Visible : Visibility.Collapsed;
        RebootDelayLabel.Text = sc.RestartTiming == RestartTiming.AskUser ? "Final warning" : "Warn users";
        RestartAtRow.Visibility = sc.RestartTiming == RestartTiming.AtTime ? Visibility.Visible : Visibility.Collapsed;
        RestartAskRow.Visibility = sc.RestartTiming == RestartTiming.AskUser ? Visibility.Visible : Visibility.Collapsed;
        var delays = MinuteOptions(1, 5, 10, 15, 30, 60, 120);
        RebootDelayCombo.ItemsSource = delays;
        SelectMinutes(RebootDelayCombo, delays, sc.RebootDelayMinutes);
        RestartAtCombo.ItemsSource = hours;
        RestartAtCombo.SelectedIndex = Math.Clamp(sc.RestartAtHour, 0, 23);
        PostponeCountCombo.ItemsSource = Enumerable.Range(0, 11).ToList();
        PostponeCountCombo.SelectedItem = Math.Clamp(sc.RestartMaxPostpones, 0, 10);
        var postpones = MinuteOptions(15, 30, 60, 120, 240);
        PostponeIntervalCombo.ItemsSource = postpones;
        SelectMinutes(PostponeIntervalCombo, postpones, sc.RestartPostponeMinutes);

        ScheduleSummary.Text = ScheduleText(node);
    }

    static string ScheduleText(PolicyNode node)
    {
        var sc = node.Schedule ?? new UpdateSchedule();
        var lines = new List<string>();
        lines.Add(node.UpdateMode == PolicyUpdateMode.Manual
            ? "Updates install when you approve and deploy them (apps set to auto-approve update on their own)."
            : sc.Timing switch
            {
                UpdateTiming.MaintenanceWindow => $"Updates install {sc.DaysText().ToLowerInvariant()} between {sc.StartHour:00}:00 and {sc.EndHour:00}:00." + (sc.Days.Count == 0 ? " Pick at least one day." : ""),
                UpdateTiming.Scheduled => $"Updates install {sc.DaysText().ToLowerInvariant()} at {sc.StartHour:00}:{sc.StartMinute:00} (or later that day if the computer was off)." + (sc.Days.Count == 0 ? " Pick at least one day." : ""),
                _ => "Updates install as soon as agents find them.",
            });
        if (!node.IsLinux) lines.Add(sc.CloseApps switch
        {
            CloseAppsBehaviour.CloseAutomatically => "Open apps are closed automatically to update.",
            CloseAppsBehaviour.DoNotClose => "Open apps are never closed; they update once the user closes them.",
            _ => $"If an app is open, the user is asked {sc.PromptCount} time(s), every {MinutesText(sc.PromptIntervalMinutes)}."
                 + (sc.ForceAfterPrompts ? $" Then a final prompt is shown for {MinutesText(sc.FinalPromptMinutes)} before the app is closed and updated." : " It isn't forced closed."),
        });
        if (sc.Reboot != RebootBehaviour.Never)
            lines.Add((sc.Reboot == RebootBehaviour.Always ? "After updates the computer restarts " : "If an update needs it, the computer restarts ") + sc.RestartTiming switch
            {
                RestartTiming.AtTime => $"at {sc.RestartAtHour:00}:00.",
                RestartTiming.AskUser => $"when the user agrees (they can postpone {sc.RestartMaxPostpones} time(s) by {MinutesText(sc.RestartPostponeMinutes)}), then after a {MinutesText(sc.RebootDelayMinutes)} warning.",
                _ => $"after a {MinutesText(sc.RebootDelayMinutes)} warning.",
            });
        else lines.Add("Computers are never restarted automatically.");
        return string.Join("\n", lines);
    }

    static string MinutesText(int m) => m < 60 ? $"{m} min" : m % 60 == 0 ? $"{m / 60} hour{(m >= 120 ? "s" : "")}" : $"{m / 60} h {m % 60} min";

    void ScheduleCheck_Click(object sender, RoutedEventArgs e) => Schedule_Changed(sender, null!);

    void Schedule_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingEditor || SelectedNode is not { IsPolicy: true } node) return;
        var sc = node.Schedule ??= new UpdateSchedule();
        if (TimingCombo.SelectedIndex >= 0) sc.Timing = (UpdateTiming)TimingCombo.SelectedIndex;
        sc.Days = DayChecks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (DayOfWeek)c.Tag).ToList();
        if (sc.Timing == UpdateTiming.Scheduled)
        {
            if (AtHourCombo.SelectedIndex >= 0) sc.StartHour = AtHourCombo.SelectedIndex;
            if (AtMinuteCombo.SelectedIndex >= 0) sc.StartMinute = AtMinuteCombo.SelectedIndex * 15;
        }
        else
        {
            if (StartHourCombo.SelectedIndex >= 0) sc.StartHour = StartHourCombo.SelectedIndex;
            if (EndHourCombo.SelectedIndex >= 0) sc.EndHour = EndHourCombo.SelectedIndex;
            sc.StartMinute = 0;
        }
        if (CloseAppsCombo.SelectedIndex >= 0) sc.CloseApps = (CloseAppsBehaviour)CloseAppsCombo.SelectedIndex;
        if (PromptCountCombo.SelectedItem is int pc) sc.PromptCount = pc;
        sc.PromptIntervalMinutes = MinutesOf(PromptIntervalCombo, sc.PromptIntervalMinutes);
        sc.ForceAfterPrompts = ForceAfterCheck.IsChecked == true;
        sc.FinalPromptMinutes = MinutesOf(FinalPromptCombo, sc.FinalPromptMinutes);
        if (RebootCombo.SelectedIndex >= 0) sc.Reboot = (RebootBehaviour)RebootCombo.SelectedIndex;
        if (RestartTimingCombo.SelectedIndex >= 0) sc.RestartTiming = (RestartTiming)RestartTimingCombo.SelectedIndex;
        sc.RebootDelayMinutes = MinutesOf(RebootDelayCombo, sc.RebootDelayMinutes);
        if (RestartAtCombo.SelectedIndex >= 0) sc.RestartAtHour = RestartAtCombo.SelectedIndex;
        if (PostponeCountCombo.SelectedItem is int mp) sc.RestartMaxPostpones = mp;
        sc.RestartPostponeMinutes = MinutesOf(PostponeIntervalCombo, sc.RestartPostponeMinutes);
        MarkChanged();
        _loadingEditor = true;
        try { ShowSchedule(node); } finally { _loadingEditor = false; }
    }

    void AddSoftware_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true } node) return;
        var picker = new PackagePickerDialog(Window.GetWindow(this));
        if (picker.ShowDialog() != true) return;
        foreach (var i in picker.Selected.Where(i => node.Items.All(x => x.Key != i.Key))) node.Items.Add(i);
        MarkChanged();
        BuildTree();
    }

    void RemoveSoftware_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true } node) return;
        var rows = OwnItems.SelectedItems.OfType<PolicyItemRow>().ToList();
        if (rows.Count == 0) { Ui.Info("Nothing selected", "Select the software to remove."); return; }
        var names = string.Join(", ", rows.Select(r => r.Item.DisplayName));
        if (!Ui.Confirm("Remove software", $"Remove {names} from \"{node.Name}\"? When you apply, it is uninstalled from the computers that get it from this policy (unless they also get it from another policy or individually).", "Remove", danger: true)) return;
        foreach (var r in rows) node.Items.Remove(r.Item);
        MarkChanged();
        BuildTree();
    }

    string? ChooseNode(string title)
    {
        var options = new List<(string, string)> { ("Unassigned", "") };
        options.AddRange(_nodes.Select(n => ($"{Path(n.Id)}  ({KindLabel(n)})", n.Id)).OrderBy(o => o.Item1));
        var form = new FormDialog(Window.GetWindow(this), title, ok: "Move").Choice("node", "Destination", options, "");
        return form.ShowForm() ? form.V<string>("node") ?? "" : null;
    }

    void MoveUnassigned_Click(object sender, RoutedEventArgs e) => MoveSelectedFrom(UnassignedList);
    void MoveFolderComputers_Click(object sender, RoutedEventArgs e) => MoveSelectedFrom(FolderComputers);
    void MovePolicyComputers_Click(object sender, RoutedEventArgs e) => MoveSelectedFrom(PolicyComputers);

    void MoveSelectedFrom(ListBox list)
    {
        var ids = list.SelectedItems.OfType<ComputerLine>().Select(c => c.Id).ToList();
        if (ids.Count == 0) { Ui.Info("Nothing selected", "Select computers in the list (Ctrl/Shift for several)."); return; }
        MoveComputers(ids);
    }

    void MoveThisComputer_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { IsComputer: true } vm) MoveComputers(new List<string> { vm.Id });
    }

    void MoveComputers(List<string> ids)
    {
        var target = ChooseNode(ids.Count == 1 ? "Move computer" : $"Move {ids.Count} computers");
        if (target == null) return;
        foreach (var id in ids) _placements[id] = target.Length == 0 ? null : target;
        MarkChanged();
        BuildTree();
    }

    // ------------------------------------------------------------------ create / rename / delete

    void NewRootPolicy_Click(object sender, RoutedEventArgs e) => CreateNode(null, PolicyNodeKind.Policy);
    void NewRootFolder_Click(object sender, RoutedEventArgs e) => CreateNode(null, PolicyNodeKind.Folder);
    void NewPolicyHere_Click(object sender, RoutedEventArgs e) { if (SelectedNode is { } n) CreateNode(n.Id, PolicyNodeKind.Policy); }
    void NewSubFolderHere_Click(object sender, RoutedEventArgs e) { if (SelectedNode is { } n) CreateNode(n.Id, PolicyNodeKind.Folder); }

    void CreateNode(string? parentId, PolicyNodeKind kind)
    {
        var parent = Node(parentId);
        var isPolicy = kind == PolicyNodeKind.Policy;
        string title, intro, example;
        if (isPolicy)
        {
            title = "New policy";
            intro = parent == null ? "A policy holds the software (and updates) for the computers in it." : $"Creates a policy inside \"{Path(parent.Id)}\".";
            example = "e.g. Art Room 1, Finance, Kiosks";
        }
        else if (parent == null)
        {
            title = "New folder";
            intro = "A top-level folder organises policies, e.g. a department or site. It starts with no policy and no software.";
            example = "e.g. Art Department, Head Office";
        }
        else
        {
            title = "New sub-folder";
            intro = $"Creates a sub-folder inside \"{Path(parent.Id)}\", e.g. to split student and teacher computers.";
            example = "e.g. Student Computers, Teacher Computer";
        }

        var probe = new PolicyNode { Kind = kind, ParentId = parentId };
        var form = new FormDialog(Window.GetWindow(this), title, intro, "Create").Text("name", "Name", "", example, required: true);
        form.Validate(f => NameClash(probe, f.S("name")));
        // Policies are Windows or Linux, chosen now and never changed. Inside a policy, a new policy matches it.
        var fixedPlatform = parent is { IsPolicy: true } ? parent.Platform : (Core.Linux.PolicyPlatform?)null;
        if (isPolicy && fixedPlatform == null)
            form.Choice("platform", "Platform", new[]
            {
                ("Windows — apps from winget / Chocolatey, managed by the agent", Core.Linux.PolicyPlatform.Windows),
                ("Linux — packages from apt / dnf / zypper, managed over SSH", Core.Linux.PolicyPlatform.Linux),
            }, Core.Linux.PolicyPlatform.Windows, "Can't be changed later. Windows computers only go in Windows policies and Linux computers in Linux policies; folders can hold both.");
        var above = parent == null ? null : parent.IsPolicy ? parent.Id : PolicyTree.NearestPolicyAbove(_nodes, new PolicyNode { ParentId = parent.Id });
        if (above != null)
            form.Check("inherit", isPolicy ? $"Also inherit software from \"{Node(above)?.Name}\"" : $"Inherit software from \"{Node(above)?.Name}\"",
                !isPolicy, isPolicy ? "Computers here get this policy's software plus the policy above." : "Untick if computers here should only get software from policies you add inside this folder.");
        if (!form.ShowForm()) return;

        var n = new PolicyNode
        {
            Kind = kind,
            Name = form.S("name"),
            ParentId = parentId,
            InheritParent = above != null && form.B("inherit"),
            Order = ChildrenOf(parentId).Count(),
            Platform = isPolicy ? fixedPlatform ?? form.V<Core.Linux.PolicyPlatform>("platform") : Core.Linux.PolicyPlatform.Windows,
        };
        n.Code = PolicyTree.NewCode(n, _nodes);
        _nodes.Add(n);
        if (parentId != null) _expanded.Add(parentId);
        _expanded.Add(n.Id);
        _selectedId = n.Id;
        MarkChanged();
        BuildTree();
    }

    void Rename(string id)
    {
        if (Node(id) is not { } node) return;
        var form = new FormDialog(Window.GetWindow(this), $"Rename {KindLabel(node)}", ok: "Rename").Text("name", "Name", node.Name, required: true);
        form.Validate(f => NameClash(node, f.S("name")));
        if (!form.ShowForm() || form.S("name") == node.Name) return;
        node.Name = form.S("name");
        MarkChanged();
        BuildTree();
    }

    void DeleteNode(string id)
    {
        if (Node(id) is not { } node) return;
        var doomed = _nodes.Where(n => IsDescendant(n.Id, node.Id)).Select(n => n.Id).ToHashSet();
        var pcs = _placements.Count(p => p.Value != null && doomed.Contains(p.Value));
        var inner = doomed.Count > 1 ? $" and the {doomed.Count - 1} polic(ies)/folder(s) inside it" : "";
        if (!Ui.Confirm($"Delete {KindLabel(node)}", $"Delete \"{node.Name}\"{inner}? {pcs} computer(s) inside move to Unassigned. Installed software is not removed.", "Delete", danger: true)) return;
        _nodes.RemoveAll(n => doomed.Contains(n.Id));
        foreach (var n in _nodes.Where(n => n.InheritFromPolicyId != null && doomed.Contains(n.InheritFromPolicyId))) n.InheritFromPolicyId = null;
        foreach (var k in _placements.Where(p => p.Value != null && doomed.Contains(p.Value)).Select(p => p.Key).ToList()) _placements[k] = null;
        _selectedId = node.ParentId;
        MarkChanged();
        BuildTree();
    }

    // ------------------------------------------------------------------ updates (patching)

    /// <summary>Updates agents have found for software the applied policies deploy.</summary>
    static List<PolicyUpdate> CurrentUpdates()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return new();
        return PolicyTree.PendingUpdates(s.Policies, s.Clients.Where(c => !c.IsServer).Select(c => c.Record));
    }

    List<PolicyUpdate> UpdatesFor(string policyId) => CurrentUpdates().Where(u => u.PolicyId == policyId).ToList();

    /// <summary>Hold state as currently edited (staged), falling back to what the server has.</summary>
    bool HeldNow(PolicyUpdate u) => Node(u.PolicyId)?.Items.FirstOrDefault(i => i.Key == u.Item.Key)?.HoldUpdates ?? u.Hold;
    bool ExcludedNow(PolicyUpdate u) => Node(u.PolicyId)?.Items.FirstOrDefault(i => i.Key == u.Item.Key)?.ExcludedVersions.Contains(u.Available, StringComparer.OrdinalIgnoreCase) ?? u.Excluded;

    void RenderUpdatesButton()
    {
        var n = CurrentUpdates().Count(u => !HeldNow(u) && !ExcludedNow(u));
        UpdatesButton.Content = n > 0 ? $"\u2B06  Updates ({n})" : "Updates";
        UpdatesButton.SetResourceReference(StyleProperty, n > 0 ? "PrimaryButton" : typeof(Button));
    }

    void ShowUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } sel) sel.IsSelected = false;
        _selectedId = UpdatesId;
        ShowEditor(null);
    }

    void ShowUpdates()
    {
        UpdatesPanel.Visibility = Visibility.Visible;
        var all = CurrentUpdates();
        var keep = (UpdatesFilter.SelectedItem as NodeLine)?.Id;
        var options = new List<NodeLine> { new(null, "All policies") };
        options.AddRange(all.Select(u => (u.PolicyId, u.PolicyPath)).Distinct().OrderBy(x => x.PolicyPath).Select(x => new NodeLine(x.PolicyId, x.PolicyPath)));
        _loadingEditor = true;
        UpdatesFilter.ItemsSource = options;
        UpdatesFilter.SelectedItem = options.FirstOrDefault(o => o.Id == keep) ?? options[0];
        _loadingEditor = false;
        RenderUpdateRows();
    }

    void RenderUpdateRows()
    {
        var filter = (UpdatesFilter.SelectedItem as NodeLine)?.Id;
        var rows = CurrentUpdates().Where(u => filter == null || u.PolicyId == filter)
            .Select(u => new UpdateRow { U = u, HeldNow = HeldNow(u), ExcludedNow = ExcludedNow(u) }).ToList();
        UpdatesGrid.ItemsSource = rows;
        UpdatesEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var deployable = rows.Count(r => r.CanDeploy);
        DeployAllButton.Content = filter == null ? $"Deploy all to all policies ({deployable})" : $"Deploy all to this policy ({deployable})";
        DeployAllButton.IsEnabled = deployable > 0;
    }

    void UpdatesFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingEditor) RenderUpdateRows();
    }

    void OpenPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Documents.Hyperlink { Tag: string id }) Select(id);
    }

    void HoldSelected_Click(object sender, RoutedEventArgs e)
    {
        var rows = (UpdatesGrid.ItemsSource as List<UpdateRow> ?? new()).Where(r => r.Selected).ToList();
        if (rows.Count == 0) { Ui.Info("Nothing selected", "Tick the updates to hold."); return; }
        foreach (var r in rows)
        {
            var item = Node(r.PolicyId)?.Items.FirstOrDefault(i => i.Key == r.U.Item.Key);
            if (item != null) item.HoldUpdates = true;
        }
        MarkChanged();
        RenderUpdateRows();
        RenderUpdatesButton();
    }

    async void DeploySelected_Click(object sender, RoutedEventArgs e)
    {
        var rows = (UpdatesGrid.ItemsSource as List<UpdateRow> ?? new()).Where(r => r.Selected && r.CanDeploy).ToList();
        if (rows.Count == 0) { Ui.Info("Nothing selected", "Tick the updates to deploy."); return; }
        await DeployAsync(rows.Select(r => r.U).ToList());
    }

    async void DeployAllShown_Click(object sender, RoutedEventArgs e)
    {
        var rows = (UpdatesGrid.ItemsSource as List<UpdateRow> ?? new()).Where(r => r.CanDeploy).ToList();
        await DeployAsync(rows.Select(r => r.U).ToList());
    }

    async void DeployPolicyUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true } node) return;
        await DeployAsync(UpdatesFor(node.Id).Where(u => !HeldNow(u) && !ExcludedNow(u)).ToList());
    }

    async Task DeployAsync(List<PolicyUpdate> updates)
    {
        if (updates.Count == 0) return;
        if (_changes > 0 && !Ui.Confirm("Unsaved changes", "You have unsaved policy changes (such as apps put on hold). Updates are deployed using the policies as they are on the server now. Apply your changes first if they matter. Deploy anyway?", "Deploy anyway")) return;
        var policies = updates.Select(u => u.PolicyPath).Distinct().ToList();
        var pcs = updates.SelectMany(u => u.Computers.Select(c => c.ClientId)).Distinct().Count();
        var summary = string.Join("\n", updates.Take(12).Select(u => $"• {u.Item.DisplayName} {u.Available} → {u.PolicyPath} ({u.Computers.Count} PC(s))")) + (updates.Count > 12 ? $"\n…and {updates.Count - 12} more" : "");
        if (!Ui.Confirm("Deploy updates", $"Install {updates.Count} update(s) on {pcs} computer(s) in {policies.Count} polic{(policies.Count == 1 ? "y" : "ies")}?\n\n{summary}", "Deploy")) return;

        DeployUpdatesResult? total = new();
        foreach (var g in updates.GroupBy(u => u.PolicyId))
        {
            var req = new DeployUpdatesRequest { PolicyIds = new() { g.Key }, Keys = g.Select(u => u.Item.Key).ToList() };
            var r = await ServerContext.GetAsync(c => c.DeployPolicyUpdatesAsync(req));
            if (r == null) { total = null; break; }
            total.Updates += r.Updates;
            total.Computers += r.Computers;
            total.Held += r.Held;
        }
        if (total == null) return;
        ShowApplied($"✓ {total.Updates} update(s) queued for {total.Computers} computer(s) — installing at their next check-in");
        await ServerContext.RefreshAsync();
    }

    // ------------------------------------------------------------------ apply

    void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Discard changes", "Throw away your unsaved policy changes?", "Discard")) return;
        _changes = 0;
        LoadFromServer();
    }

    void ShowApplied(string text)
    {
        AppliedText.Text = text;
        AppliedBadge.Visibility = Visibility.Visible;
        _appliedTimer.Stop();
        _appliedTimer.Start();
    }

    async void Apply_Click(object sender, RoutedEventArgs e)
    {
        var empty = _nodes.FirstOrDefault(n => string.IsNullOrWhiteSpace(n.Name));
        if (empty != null) { Ui.Info("Name required", "Every policy and folder needs a name."); return; }
        if (PolicyTree.ValidateNames(_nodes) is { } nameError) { Ui.Info("Duplicate name", nameError); return; }
        var noDays = _nodes.FirstOrDefault(n => n.IsPolicy && n.UpdateMode == PolicyUpdateMode.Automatic && n.Schedule is { Timing: UpdateTiming.MaintenanceWindow, Days.Count: 0 });
        if (noDays != null) { Ui.Info("Maintenance window", $"\"{noDays.Name}\" updates in a maintenance window but no days are selected. Tick at least one day."); return; }
        var update = new PolicyTreeUpdate { Nodes = _nodes, Placements = _placements };
        ApplyButton.IsEnabled = DiscardButton.IsEnabled = false;
        if (await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(update)))
        {
            var interval = ServerContext.Snapshot?.Policy.CheckInSeconds ?? 60;
            SetChanges(0);
            LoadFromServer();
            ShowApplied($"✓ Changes applied — agents update within ~{interval}s");
        }
        else ApplyButton.IsEnabled = DiscardButton.IsEnabled = true;
    }

    // ------------------------------------------------------------------ export / import

    sealed class ServerIdentity
    {
        public string ServerName { get; set; } = "";
        public string Thumbprint { get; set; } = "";
        public string JoinKey { get; set; } = "";
        public int Port { get; set; }
        public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
    }

    async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_changes > 0 && !Ui.Confirm("Unsaved changes", "You have unsaved changes; the export contains what is applied on the server. Export anyway?", "Export")) return;
        var form = new FormDialog(Window.GetWindow(this), "Export policies",
                $"Saves every policy, folder, software list and computer placement to a backup file. Policy files are also kept automatically in {ServerStore.PolicyDirectory}.", "Choose file…")
            .Check("identity", "Include the server identity (certificate and join key)", true,
                "Needed if you reinstall the server: existing agents trust only this certificate, so restoring it lets them reconnect by themselves. The file then contains the server's private key, so keep it safe.");
        if (!form.ShowForm()) return;
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Software Centre backup (*.zip)|*.zip", FileName = $"SoftwareCentre-Policies-{Environment.MachineName}-{DateTime.Now:yyyyMMdd-HHmm}.zip" };
        if (dlg.ShowDialog() != true) return;

        var files = await ServerContext.GetAsync(c => c.ExportPoliciesAsync());
        if (files == null) return;
        try
        {
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            using var zip = System.IO.Compression.ZipFile.Open(dlg.FileName, System.IO.Compression.ZipArchiveMode.Create);
            foreach (var f in files)
            {
                var entry = zip.CreateEntry($"policies/{string.Concat(f.Policy.Name.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch))}_{f.Policy.Id[..8]}.policy.json");
                using var w = new StreamWriter(entry.Open());
                w.Write(Core.Util.Json.Serialize(f, indented: true));
            }
            if (form.B("identity"))
            {
                var pfx = System.IO.Path.Combine(Core.AppPaths.ServerData, "server.pfx");
                System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, pfx, "identity/server.pfx");
                var id = new ServerIdentity
                {
                    ServerName = Environment.MachineName,
                    Thumbprint = ServerContext.Snapshot?.Info.Thumbprint ?? "",
                    JoinKey = ServerContext.Snapshot?.JoinKey ?? "",
                    Port = ServerHost.LoadConfig().Port,
                };
                using var w = new StreamWriter(zip.CreateEntry("identity/identity.json").Open());
                w.Write(Core.Util.Json.Serialize(id, indented: true));
            }
            Core.AuditLog.Success("Policies", $"Exported {files.Count} policies{(form.B("identity") ? " and the server identity" : "")} to {dlg.FileName}.");
            Ui.Info("Policies exported", $"{files.Count} policies saved to {dlg.FileName}.");
        }
        catch (Exception ex) { Ui.Error("Export failed", ex.Message); }
    }

    async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Software Centre backup or policy files|*.zip;*.policy.json|All files|*.*",
            Multiselect = true,
            InitialDirectory = Directory.Exists(ServerStore.PolicyDirectory) ? ServerStore.PolicyDirectory : null,
        };
        if (dlg.ShowDialog() != true) return;

        var files = new List<PolicyFile>();
        byte[]? pfx = null;
        ServerIdentity? identity = null;
        try
        {
            foreach (var path in dlg.FileNames)
            {
                if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                    foreach (var entry in zip.Entries)
                    {
                        using var stream = entry.Open();
                        if (entry.FullName.EndsWith(".policy.json", StringComparison.OrdinalIgnoreCase))
                        {
                            using var r = new StreamReader(stream);
                            if (Core.Util.Json.Deserialize<PolicyFile>(r.ReadToEnd()) is { } f) files.Add(f);
                        }
                        else if (entry.FullName.Equals("identity/server.pfx", StringComparison.OrdinalIgnoreCase))
                        {
                            using var ms = new MemoryStream();
                            stream.CopyTo(ms);
                            pfx = ms.ToArray();
                        }
                        else if (entry.FullName.Equals("identity/identity.json", StringComparison.OrdinalIgnoreCase))
                        {
                            using var r = new StreamReader(stream);
                            identity = Core.Util.Json.Deserialize<ServerIdentity>(r.ReadToEnd());
                        }
                    }
                }
                else if (Core.Util.Json.ReadFile<PolicyFile>(path) is { } f) files.Add(f);
            }
        }
        catch (Exception ex) { Ui.Error("Could not read the backup", ex.Message); return; }
        if (files.Count == 0) { Ui.Error("Nothing to import", "No policy files were found in the selection."); return; }

        var current = ServerContext.Snapshot?.Info.Thumbprint ?? "";
        var restoreIdentity = false;
        if (pfx != null && identity != null && !string.Equals(identity.Thumbprint, current, StringComparison.OrdinalIgnoreCase))
        {
            restoreIdentity = Ui.Confirm("Restore server identity?",
                $"This backup came from {identity.ServerName} with a different certificate. Restoring it lets agents that joined that server reconnect automatically, keeping their identifiers and policies. The server service restarts.\n\nRestore the server identity from the backup?",
                "Restore identity and import");
        }

        var summary = string.Join("\n", files.Select(f => $"• {f.Policy.Name}: {f.Folders.Count} folder(s), {f.Members.Count} computer(s), {f.Policy.Items.Count + f.Folders.Sum(x => x.Items.Count)} app(s)"));
        if (!Ui.Confirm("Import policies", $"Import {files.Count} policies? Policies with the same identity are replaced; others are kept.\n\n{summary}\n\nAfterwards every agent is asked to verify its policy.", "Import")) return;

        if (restoreIdentity)
        {
            var ok = await MainWindow.Current!.Busy(async () =>
            {
                try
                {
                    await ServerContext.RunAsync(c => c.SetJoinKeyAsync(identity!.JoinKey));
                    File.WriteAllBytes(System.IO.Path.Combine(Core.AppPaths.ServerData, "server.pfx"), pfx!);
                    File.WriteAllText(ServerCertificate.ThumbprintPath, identity!.Thumbprint);
                    var restarted = await Hosting.ElevatedActions.InvokeAsync("restart-server");
                    ServerContext.Reset();
                    for (int i = 0; i < 20 && !await ServerContext.RefreshAsync(); i++) await Task.Delay(1000);
                    Core.AuditLog.Success("Policies", $"Server identity restored from {identity.ServerName} ({ServerCertificate.Format(identity.Thumbprint)}).");
                    return restarted;
                }
                catch (Exception ex) { Ui.Error("Identity not restored", ex.Message); return false; }
            });
            if (!ok) return;
        }

        PolicyImportResult? result = null;
        if (await ServerContext.RunAsync(async c => result = await c.ImportPoliciesAsync(files)) && result != null)
        {
            _changes = 0;
            LoadFromServer();
            Ui.Info("Policies imported",
                $"{result.Policies} policies and {result.Folders} folders imported.\n{result.MembersMatched} computer(s) matched to existing agents, {result.MembersPreStaged} waiting for their agent to reconnect.\n{result.VerificationsQueued} agent(s) asked to verify their policy; results appear on each computer.");
        }
    }
}
