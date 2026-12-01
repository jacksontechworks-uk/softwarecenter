using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public enum TreeKind { Unassigned, Policy, Folder, Computer }

public sealed class TreeNodeVm : ObservableObject
{
    bool _expanded, _selected, _dropTarget;
    public TreeKind Kind { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public string StatusTone { get; init; } = "neutral";
    public TreeNodeVm? Parent { get; init; }
    public ObservableCollection<TreeNodeVm> Children { get; } = new();

    public bool IsComputer => Kind == TreeKind.Computer;
    public string Glyph => Kind switch
    {
        TreeKind.Unassigned => "",
        TreeKind.Policy => "",
        TreeKind.Folder => "",
        _ => "",
    };
    public string GlyphTone => Kind switch { TreeKind.Policy => "accent", TreeKind.Unassigned => "warning", TreeKind.Folder => "accent", _ => "neutral" };
    public FontWeight Weight => Kind is TreeKind.Policy or TreeKind.Unassigned ? FontWeights.SemiBold : FontWeights.Normal;

    public bool IsExpanded { get => _expanded; set => Set(ref _expanded, value); }
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
    public bool IsDropTarget { get => _dropTarget; set => Set(ref _dropTarget, value); }

    /// <summary>Policy-node id this item represents or sits in (null = Unassigned).</summary>
    public string? NodeId => Kind switch
    {
        TreeKind.Policy or TreeKind.Folder => Id,
        TreeKind.Computer => Parent?.NodeId,
        _ => null,
    };
}

/// <summary>
/// Policy editor (server). Policies are top-level containers (e.g. "Classroom 4"); folders sit under a policy or
/// another folder (e.g. "Student PCs", "Teacher") and may inherit their parent's software. Computers are dragged
/// anywhere in the tree. Edits are staged locally and sent to the server in one go with "Apply changes"; agents
/// then install their new software at their next check-in.
/// </summary>
public partial class PoliciesPage : UserControl, IPage
{
    List<PolicyNode> _nodes = new();
    Dictionary<string, string?> _placements = new();
    List<ClientView> _clients = new();
    readonly HashSet<string> _expanded = new();
    bool _firstBuild = true;
    int _changes;
    string? _selectedId;
    bool _loadingEditor;
    ObservableCollection<SoftwareItem> _ownItems = new();

    Point _dragStart;
    TreeNodeVm? _dragItem;
    TreeNodeVm? _dropHighlight;

    public string Title => "Policies";
    public string Subtitle => "Group computers into policies and folders. Each level can have its own software, inherited or not. Drag computers to move them, then click Apply changes.";

    sealed record SoftwareLine(string Name, string Source, string From);
    sealed record ComputerLine(string Id, string Label);

    bool _rebuilding;
    string _signature = "";

    public PoliciesPage()
    {
        InitializeComponent();
        // Background refreshes only rebuild the tree when something actually changed, and never while you have unsaved edits.
        ServerContext.Changed += () => Dispatcher.BeginInvoke(() => { if (_changes == 0 && Signature() != _signature) LoadFromServer(); });
    }

    static string Signature()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return "";
        return Core.Util.Json.Serialize(new
        {
            p = s.Policies,
            c = s.Clients.Select(c => new { c.Id, c.Record.Hostname, c.Record.PolicyNodeId, c.Record.Status, c.Online, c.Record.Code, v = c.Record.Verification?.Detail }),
        });
    }

    public async Task OnShownAsync()
    {
        if (_changes == 0) LoadFromServer();
        await ServerContext.RefreshAsync();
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
        SetChanges(0);
        BuildTree();
    }

    void MarkChanged()
    {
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
    IEnumerable<PolicyNode> ChildrenOf(string? parentId) => _nodes.Where(n => n.ParentId == parentId).OrderBy(n => n.Order).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase);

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

    // ------------------------------------------------------------------ tree

    void BuildTree()
    {
        var roots = new ObservableCollection<TreeNodeVm>();

        var unassignedClients = _clients.Where(c => _placements.GetValueOrDefault(c.Id) == null).ToList();
        var unassigned = new TreeNodeVm { Kind = TreeKind.Unassigned, Id = "__unassigned", Name = "Unassigned computers", Detail = unassignedClients.Count.ToString() };
        AddComputers(unassigned, unassignedClients);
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
    }

    TreeNodeVm BuildNode(PolicyNode n, TreeNodeVm? parent)
    {
        var computers = _clients.Where(c => _placements.GetValueOrDefault(c.Id) == n.Id).ToList();
        var detail = $"{n.Items.Count} app(s){(computers.Count > 0 ? $" · {computers.Count} PC(s)" : "")}{(n.ParentId != null && !n.InheritParent ? " · no inheritance" : "")}";
        var vm = new TreeNodeVm { Kind = n.ParentId == null ? TreeKind.Policy : TreeKind.Folder, Id = n.Id, Name = n.Name, Detail = detail, Parent = parent };
        foreach (var child in ChildrenOf(n.Id)) vm.Children.Add(BuildNode(child, vm));
        AddComputers(vm, computers);
        return vm;
    }

    static void AddComputers(TreeNodeVm parent, IEnumerable<ClientView> clients)
    {
        foreach (var c in clients.OrderBy(c => c.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            var tone = c.Record.Status switch
            {
                ClientStatus.Pending => "warning",
                ClientStatus.PreStaged => "neutral",
                _ => c.Online ? "success" : "danger",
            };
            parent.Children.Add(new TreeNodeVm { Kind = TreeKind.Computer, Id = c.Id, Name = c.Hostname, Detail = c.Record.Code, StatusTone = tone, Parent = parent });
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
    }

    // ------------------------------------------------------------------ drag & drop

    static TreeNodeVm? ItemAt(DependencyObject? d)
    {
        while (d != null && d is not TreeViewItem) d = VisualTreeHelper.GetParent(d);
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
        if (_dragItem.Kind is not (TreeKind.Computer or TreeKind.Folder or TreeKind.Policy)) return;
        var pos = e.GetPosition(Tree);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = _dragItem;
        _dragItem = null;
        DragDrop.DoDragDrop(Tree, new DataObject(typeof(TreeNodeVm), item), DragDropEffects.Move);
        ClearHighlight();
    }

    /// <summary>The policy/folder a dragged item would land in, or "" for Unassigned; null if not allowed.</summary>
    string? DropTarget(TreeNodeVm dragged, TreeNodeVm? target)
    {
        if (target == null) return null;
        if (dragged.Kind == TreeKind.Computer)
        {
            return target.Kind switch
            {
                TreeKind.Unassigned => "",
                TreeKind.Policy or TreeKind.Folder => target.Id,
                TreeKind.Computer => target.NodeId ?? "",
                _ => null,
            };
        }
        // Folders and policies: drop onto a policy/folder to nest it there (a policy dropped somewhere becomes a folder).
        var into = target.Kind is TreeKind.Policy or TreeKind.Folder ? target.Id : target.Kind == TreeKind.Computer ? target.NodeId : null;
        if (into == null || into == dragged.Id || IsDescendant(into, dragged.Id)) return null;
        return into;
    }

    void Tree_DragOver(object sender, DragEventArgs e)
    {
        var dragged = e.Data.GetData(typeof(TreeNodeVm)) as TreeNodeVm;
        var target = ItemAt(e.OriginalSource as DependencyObject);
        var ok = dragged != null && DropTarget(dragged, target) != null;
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        var highlight = ok ? (target!.Kind == TreeKind.Computer ? target.Parent : target) : null;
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

        if (dragged.Kind == TreeKind.Computer)
        {
            if (_placements.GetValueOrDefault(dragged.Id) == nodeId) return;
            _placements[dragged.Id] = nodeId;
            _expanded.Add(nodeId ?? "__unassigned");
        }
        else
        {
            var node = Node(dragged.Id);
            if (node == null || node.ParentId == nodeId) return;
            if (node.ParentId == null && !Ui.Confirm("Move policy", $"Move the policy \"{node.Name}\" into \"{Path(nodeId)}\"? It becomes a folder there.", "Move")) return;
            node.ParentId = nodeId;
            node.Order = ChildrenOf(nodeId).Count();
            _expanded.Add(nodeId!);
        }
        _selectedId = dragged.Id;
        MarkChanged();
        BuildTree();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ editor

    void ShowEditor(TreeNodeVm? vm)
    {
        EmptyPanel.Visibility = NodePanel.Visibility = ComputerPanel.Visibility = UnassignedPanel.Visibility = Visibility.Collapsed;
        NewFolderButton.IsEnabled = vm?.Kind is TreeKind.Policy or TreeKind.Folder;
        DeleteButton.IsEnabled = vm?.Kind is TreeKind.Policy or TreeKind.Folder;

        if (vm == null || vm.Kind == TreeKind.Unassigned)
        {
            if (vm?.Kind == TreeKind.Unassigned) ShowUnassigned();
            else EmptyPanel.Visibility = Visibility.Visible;
            return;
        }

        if (vm.Kind == TreeKind.Computer) { ShowComputer(vm); return; }

        var node = Node(vm.Id);
        if (node == null) { EmptyPanel.Visibility = Visibility.Visible; return; }
        _loadingEditor = true;
        NodePanel.Visibility = Visibility.Visible;
        NameBox.IsEnabled = DescBox.IsEnabled = true;
        KindText.Text = node.ParentId == null ? "POLICY" : "FOLDER";
        PathText.Text = Path(node.Id);
        NameBox.Text = node.Name;
        DescBox.Text = node.Description ?? "";
        InheritBox.Visibility = node.ParentId == null ? Visibility.Collapsed : Visibility.Visible;
        InheritBox.Content = $"Inherit software from \"{Node(node.ParentId)?.Name}\"";
        InheritBox.IsChecked = node.InheritParent;
        OwnHeader.Text = node.ParentId == null ? "Software in this policy" : "Software in this folder";
        _ownItems = new ObservableCollection<SoftwareItem>(node.Items);
        OwnItems.ItemsSource = _ownItems;
        RenderInherited(node);
        RenderComputersHere(node.Id);
        _loadingEditor = false;
    }

    void ShowUnassigned()
    {
        UnassignedPanel.Visibility = Visibility.Visible;
        var here = _clients.Where(c => _placements.GetValueOrDefault(c.Id) == null).OrderBy(c => c.Hostname)
            .Select(c => new ComputerLine(c.Id, $"{c.Hostname}   ·   {c.Record.Code}   ·   {c.StatusText}")).ToList();
        UnassignedList.ItemsSource = here;
        UnassignedHeader.Text = $"Unassigned computers ({here.Count})";
    }

    void MoveUnassigned_Click(object sender, RoutedEventArgs e)
    {
        var ids = UnassignedList.SelectedItems.OfType<ComputerLine>().Select(c => c.Id).ToList();
        if (ids.Count == 0) { Ui.Info("Nothing selected", "Select computers in the list (Ctrl/Shift for several)."); return; }
        MoveComputers(ids);
    }

    List<SoftwareLine> EffectiveFromNode(string? nodeId, bool includeOwn)
    {
        var lines = new List<SoftwareLine>();
        var node = Node(nodeId);
        var guard = 0;
        var first = true;
        while (node != null && guard++ < 64)
        {
            if (!first || includeOwn)
                lines.AddRange(node.Items.Select(i => new SoftwareLine(i.DisplayName, i.SourceLabel, Path(node.Id))));
            if (node.ParentId == null || !node.InheritParent) break;
            node = Node(node.ParentId);
            first = false;
        }
        return lines;
    }

    void RenderInherited(PolicyNode node)
    {
        var inherited = node.ParentId != null && node.InheritParent ? EffectiveFromNode(node.Id, includeOwn: false) : new List<SoftwareLine>();
        InheritedItems.ItemsSource = inherited;
        InheritedHeader.Text = node.ParentId == null ? "Inherited software (policies don't inherit)"
            : node.InheritParent ? $"Inherited software ({inherited.Count})" : "Inheritance is off: only this folder's software applies";
    }

    void RenderComputersHere(string? nodeId)
    {
        var here = _clients.Where(c => _placements.GetValueOrDefault(c.Id) == nodeId).OrderBy(c => c.Hostname)
            .Select(c => new ComputerLine(c.Id, $"{c.Hostname}   ·   {c.Record.Code}   ·   {c.StatusText}")).ToList();
        ComputersHere.ItemsSource = here;
        ComputersHeader.Text = $"Computers here ({here.Count})";
    }

    void ShowComputer(TreeNodeVm vm)
    {
        var c = _clients.FirstOrDefault(x => x.Id == vm.Id);
        if (c == null) return;
        ComputerPanel.Visibility = Visibility.Visible;
        var r = c.Record;
        var nodeId = _placements.GetValueOrDefault(c.Id);
        CompName.Text = r.Hostname;
        CompInfo.Text = $"Identifier: {r.Code}\nStatus: {c.StatusText}\nPolicy: {Path(nodeId)}{(nodeId != r.PolicyNodeId ? "  (not applied yet)" : "")}\n" +
                        $"IP: {string.Join(", ", r.IpAddresses)} · MAC: {string.Join(", ", r.Macs)}\n{r.OsVersion}";
        var lines = EffectiveFromNode(nodeId, includeOwn: true);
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
            Ui.Info("Verification requested", "The agent confirms its policy at its next check-in. The result appears here.");
    }

    async void VerifyAll_Click(object sender, RoutedEventArgs e)
    {
        if (await ServerContext.RunAsync(c => c.VerifyPoliciesAsync()))
            Ui.Info("Verification requested", "Every approved agent confirms its policy and software at its next check-in. Results appear on each computer here and under Computers.");
    }

    async void Reinstall_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Kind: TreeKind.Computer } vm) return;
        var c = _clients.FirstOrDefault(x => x.Id == vm.Id);
        if (c == null) return;
        await AgentDeployFlow.DeployAsync(Window.GetWindow(this), new[] { c.Hostname }, reinstall: true);
    }

    void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || Node(Selected?.Id) is not { } node) return;
        node.Name = NameBox.Text;
        MarkChanged();
    }

    void DescBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || Node(Selected?.Id) is not { } node) return;
        node.Description = DescBox.Text;
        MarkChanged();
    }

    void InheritBox_Click(object sender, RoutedEventArgs e)
    {
        if (Node(Selected?.Id) is not { } node) return;
        node.InheritParent = InheritBox.IsChecked == true;
        MarkChanged();
        RenderInherited(node);
    }

    void OwnItems_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (!_loadingEditor) Dispatcher.BeginInvoke(() =>
        {
            foreach (var i in _ownItems) if (string.IsNullOrWhiteSpace(i.Version)) i.Version = null;
            MarkChanged();
        });
    }

    void AddSoftware_Click(object sender, RoutedEventArgs e)
    {
        if (Node(Selected?.Id) is not { } node) return;
        var picker = new PackagePickerDialog(Window.GetWindow(this));
        if (picker.ShowDialog() != true) return;
        foreach (var i in picker.Selected.Where(i => node.Items.All(x => x.Key != i.Key)))
        {
            node.Items.Add(i);
            _ownItems.Add(i);
        }
        MarkChanged();
    }

    void RemoveSoftware_Click(object sender, RoutedEventArgs e)
    {
        if (Node(Selected?.Id) is not { } node) return;
        foreach (var i in OwnItems.SelectedItems.OfType<SoftwareItem>().ToList())
        {
            node.Items.Remove(i);
            _ownItems.Remove(i);
        }
        MarkChanged();
    }

    string? ChooseNode(string title)
    {
        var options = new List<(string, string)> { ("Unassigned", "") };
        options.AddRange(_nodes.Select(n => (Path(n.Id), n.Id)).OrderBy(o => o.Item1));
        var form = new FormDialog(Window.GetWindow(this), title, ok: "Move").Choice("node", "Destination", options, "");
        return form.ShowForm() ? form.V<string>("node") ?? "" : null;
    }

    void MoveComputers_Click(object sender, RoutedEventArgs e)
    {
        var ids = ComputersHere.SelectedItems.OfType<ComputerLine>().Select(c => c.Id).ToList();
        if (ids.Count == 0) { Ui.Info("Nothing selected", "Select computers in the list (Ctrl/Shift for several)."); return; }
        MoveComputers(ids);
    }

    void MoveThisComputer_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { Kind: TreeKind.Computer } vm) MoveComputers(new List<string> { vm.Id });
    }

    void MoveComputers(List<string> ids)
    {
        var target = ChooseNode(ids.Count == 1 ? "Move computer" : $"Move {ids.Count} computers");
        if (target == null) return;
        foreach (var id in ids) _placements[id] = target.Length == 0 ? null : target;
        MarkChanged();
        BuildTree();
    }

    // ------------------------------------------------------------------ toolbar

    void NewPolicy_Click(object sender, RoutedEventArgs e)
    {
        var form = new FormDialog(Window.GetWindow(this), "New policy", "A policy is a top-level group, for example a classroom, a department or a site. Any name works.", "Create")
            .Text("name", "Name", "", "e.g. Classroom 4, Finance, Head Office", required: true)
            .Text("desc", "Description");
        if (!form.ShowForm()) return;
        var n = new PolicyNode { Name = form.S("name"), Description = form.S("desc"), Order = ChildrenOf(null).Count() };
        _nodes.Add(n);
        _expanded.Add(n.Id);
        _selectedId = n.Id;
        MarkChanged();
        BuildTree();
    }

    void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Kind: TreeKind.Policy or TreeKind.Folder } parent) return;
        var form = new FormDialog(Window.GetWindow(this), "New folder", $"Creates a folder inside \"{Path(parent.Id)}\".", "Create")
            .Text("name", "Name", "", "e.g. Student PCs, Teacher", required: true)
            .Check("inherit", $"Inherit software from \"{parent.Name}\"", true, "Untick for a folder that should only get its own software.");
        if (!form.ShowForm()) return;
        var n = new PolicyNode { Name = form.S("name"), ParentId = parent.Id, InheritParent = form.B("inherit"), Order = ChildrenOf(parent.Id).Count() };
        _nodes.Add(n);
        _expanded.Add(parent.Id);
        _expanded.Add(n.Id);
        _selectedId = n.Id;
        MarkChanged();
        BuildTree();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Node(Selected?.Id) is not { } node) return;
        var doomed = _nodes.Where(n => IsDescendant(n.Id, node.Id)).Select(n => n.Id).ToHashSet();
        var pcs = _placements.Count(p => p.Value != null && doomed.Contains(p.Value));
        if (!Ui.Confirm("Delete", $"Delete \"{node.Name}\"{(doomed.Count > 1 ? $" and its {doomed.Count - 1} folder(s)" : "")}? {pcs} computer(s) inside move to Unassigned. Installed software is not removed.", "Delete", danger: true)) return;
        _nodes.RemoveAll(n => doomed.Contains(n.Id));
        foreach (var k in _placements.Where(p => p.Value != null && doomed.Contains(p.Value)).Select(p => p.Key).ToList()) _placements[k] = null;
        _selectedId = null;
        MarkChanged();
        BuildTree();
    }

    void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Discard changes", "Throw away your unsaved policy changes?", "Discard")) return;
        _changes = 0;
        LoadFromServer();
    }

    async void Apply_Click(object sender, RoutedEventArgs e)
    {
        var empty = _nodes.FirstOrDefault(n => string.IsNullOrWhiteSpace(n.Name));
        if (empty != null) { Ui.Info("Name required", "Every policy and folder needs a name."); return; }
        var update = new PolicyTreeUpdate { Nodes = _nodes, Placements = _placements };
        ApplyButton.IsEnabled = false;
        if (await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(update)))
        {
            var interval = ServerContext.Snapshot?.Policy.CheckInSeconds ?? 60;
            SetChanges(0);
            LoadFromServer();
            Ui.Info("Policies applied", $"Changes are live on the server. Agents install their new software at their next check-in (within about {interval} seconds).");
        }
        else ApplyButton.IsEnabled = true;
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
