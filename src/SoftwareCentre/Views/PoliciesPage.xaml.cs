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

    public PoliciesPage()
    {
        InitializeComponent();
        ServerContext.Changed += () => Dispatcher.BeginInvoke(() => { if (_changes == 0) LoadFromServer(); });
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
        _nodes = s.Policies.Select(p => p.Clone()).ToList();
        _clients = s.Clients.Where(c => c.Record.Status != ClientStatus.Rejected).ToList();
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
        Tree.ItemsSource = roots;
        var sel = Flatten(roots).FirstOrDefault(v => v.Id == _selectedId);
        if (sel != null) sel.IsSelected = true;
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
        EmptyPanel.Visibility = NodePanel.Visibility = ComputerPanel.Visibility = Visibility.Collapsed;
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
        NodePanel.Visibility = Visibility.Visible;
        _loadingEditor = true;
        KindText.Text = "UNASSIGNED";
        PathText.Text = "Computers not yet placed in a policy";
        NameBox.Text = "Unassigned computers";
        DescBox.Text = "New agents appear here. Drag them into a policy or folder.";
        NameBox.IsEnabled = DescBox.IsEnabled = false;
        InheritBox.Visibility = Visibility.Collapsed;
        OwnHeader.Text = "Unassigned computers receive only software assigned to them individually";
        OwnItems.ItemsSource = null;
        InheritedItems.ItemsSource = null;
        InheritedHeader.Text = "";
        RenderComputersHere(null);
        _loadingEditor = false;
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
}
