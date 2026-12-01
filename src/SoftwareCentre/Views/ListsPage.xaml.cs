using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public partial class ListsPage : UserControl, IPage
{
    SoftwareList? _editing;
    ObservableCollection<SoftwareItem> _items = new();
    bool _rendering;

    public string Title => "Software lists";
    public string Subtitle => "Reusable sets of software (e.g. \"Office PCs\", \"Developers\"). Assign them with rules or directly to clients.";

    public ListsPage()
    {
        InitializeComponent();
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
    }

    public async Task OnShownAsync()
    {
        Render();
        await ServerContext.RefreshAsync();
    }

    void Render()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        _rendering = true;
        var selectedId = (Lists.SelectedItem as SoftwareList)?.Id ?? _editing?.Id;
        Lists.ItemsSource = s.Lists.OrderBy(l => l.Name).ToList();
        if (selectedId != null) Lists.SelectedItem = s.Lists.FirstOrDefault(l => l.Id == selectedId);
        _rendering = false;
    }

    void Lists_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering && _editing != null && (Lists.SelectedItem as SoftwareList)?.Id == _editing.Id) return;
        if (Lists.SelectedItem is SoftwareList l) Edit(l);
    }

    void Edit(SoftwareList l)
    {
        _editing = l;
        Editor.Visibility = Visibility.Visible;
        Empty.Visibility = Visibility.Collapsed;
        NameBox.Text = l.Name;
        DescBox.Text = l.Description ?? "";
        _items = new ObservableCollection<SoftwareItem>(l.Items.Select(i => i.Clone()));
        Items.ItemsSource = _items;
        var s = ServerContext.Snapshot;
        var rules = s?.Rules.Where(r => r.ListIds.Contains(l.Id)).Select(r => r.Name).ToList() ?? new List<string>();
        var clients = s?.Clients.Count(c => c.Record.ListIds.Contains(l.Id)) ?? 0;
        UsedBy.Text = $"Used by {rules.Count} rule(s){(rules.Count > 0 ? " (" + string.Join(", ", rules) + ")" : "")} and assigned directly to {clients} client(s).";
    }

    void New_Click(object sender, RoutedEventArgs e)
    {
        Lists.SelectedItem = null;
        Edit(new SoftwareList { Id = "", Name = "New list" });
        NameBox.Focus();
        NameBox.SelectAll();
    }

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var picker = new PackagePickerDialog(Window.GetWindow(this));
        if (picker.ShowDialog() != true) return;
        foreach (var i in picker.Selected.Where(i => _items.All(x => x.Key != i.Key))) _items.Add(i);
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in Items.SelectedItems.OfType<SoftwareItem>().ToList()) _items.Remove(i);
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        Items.CommitEdit(DataGridEditingUnit.Row, true);
        if (NameBox.Text.Trim().Length == 0) { Ui.Info("Name required", "Give the list a name."); return; }
        var list = new SoftwareList
        {
            Id = _editing.Id,
            Name = NameBox.Text.Trim(),
            Description = DescBox.Text.Trim(),
            Items = _items.Select(i => { var c = i.Clone(); c.Version = string.IsNullOrWhiteSpace(c.Version) ? null : c.Version.Trim(); return c; }).ToList(),
        };
        SoftwareList? saved = null;
        if (await ServerContext.RunAsync(async c => saved = await c.SaveListAsync(list)) && saved != null)
        {
            _editing = saved;
            Render();
        }
    }

    async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_editing == null || string.IsNullOrEmpty(_editing.Id)) { Editor.Visibility = Visibility.Collapsed; Empty.Visibility = Visibility.Visible; return; }
        if (!Ui.Confirm("Delete list", $"Delete \"{_editing.Name}\"? It is removed from all rules and clients. Installed software is not removed.", "Delete", danger: true)) return;
        var id = _editing.Id;
        if (await ServerContext.RunAsync(c => c.DeleteListAsync(id)))
        {
            _editing = null;
            Editor.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
        }
    }
}
