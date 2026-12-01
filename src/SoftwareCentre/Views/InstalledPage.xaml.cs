using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Views;

public partial class InstalledPage : UserControl, IPage
{
    readonly ObservableCollection<PackageRow> _rows = new();
    readonly ICollectionView _view;
    readonly bool _client = MainWindow.Current?.Mode == AppMode.Client;
    bool _loaded;

    public string Title => "Installed software";
    public string Subtitle => "Everything winget and Chocolatey can see on this PC. Software installed by Software Centre is kept up to date automatically.";

    public InstalledPage()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is PackageRow r && Matches(r);
        Table.ItemsSource = _view;
        if (_client)
        {
            ManageButton.Visibility = UnmanageButton.Visibility = UninstallButton.Visibility = Visibility.Collapsed;
            UpdateButton.Content = "Request update";
        }
    }

    bool Matches(PackageRow r)
    {
        if (ManagedOnly.IsChecked == true && !r.IsManaged) return false;
        var f = Filter.Text.Trim();
        return f.Length == 0 || r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Id.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    public async Task OnShownAsync()
    {
        if (!_loaded) await LoadAsync();
    }

    async Task LoadAsync()
    {
        _loaded = true;
        Info.Text = "Reading installed software…";
        var list = await MainWindow.Current!.Busy(() => PackageManager.ListInstalledAsync());
        _rows.Clear();
        foreach (var p in list) _rows.Add(new PackageRow(p));
        Info.Text = $"{_rows.Count} package(s) found, {_rows.Count(r => r.IsManaged)} managed by Software Centre, {_rows.Count(r => r.Info.HasUpdate)} with updates available.";
        AuditLog.Info("Inventory", Info.Text);
    }

    void Filter_TextChanged(object sender, TextChangedEventArgs e) => _view.Refresh();
    void Filter_Changed(object sender, RoutedEventArgs e) => _view.Refresh();
    async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    List<PackageRow> Selected()
    {
        var s = _rows.Where(r => r.Selected).ToList();
        if (s.Count == 0 && Table.SelectedItem is PackageRow r) s.Add(r);
        if (s.Count == 0) Ui.Info("Nothing selected", "Tick one or more rows first.");
        return s;
    }

    static InstallScope ScopeFor(PackageInfo p) =>
        p.Source == PackageSource.Chocolatey ? InstallScope.Machine : p.ManagedScope ?? InstallScope.User;

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        var rows = Selected();
        if (rows.Count == 0) return;
        if (_client)
        {
            foreach (var r in rows)
            {
                var resp = await AgentPipe.SendAsync(new PipeRequest { Type = "request", Request = new SelfServiceRequest { Item = r.ToItem(), Action = PackageAction.Upgrade, RequestedBy = SystemInfo.CurrentUser } });
                r.Status = resp?.SelfService?.Message ?? "Agent not reachable";
            }
            return;
        }
        await RunAsync(rows, PackageAction.Upgrade);
    }

    async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var rows = Selected();
        if (rows.Count == 0) return;
        if (!Ui.Confirm("Uninstall software", $"Uninstall {rows.Count} item(s)?\n\n{string.Join("\n", rows.Select(r => "• " + r.Name))}", "Uninstall", danger: true)) return;
        await RunAsync(rows, PackageAction.Uninstall);
        await LoadAsync();
    }

    async Task RunAsync(List<PackageRow> rows, PackageAction action)
    {
        foreach (var r in rows) r.Status = action == PackageAction.Uninstall ? "Uninstalling…" : "Updating…";
        var results = await JobRunner.RunAsync(rows.Select(r => new PackageJob
        {
            Action = action, Source = r.Info.Source, Id = r.Info.Id, Name = r.Info.Name, Scope = ScopeFor(r.Info),
        }).ToList());
        foreach (var res in results)
        {
            var row = rows.FirstOrDefault(r => r.Info.Id == res.Job.Id && r.Info.Source == res.Job.Source);
            if (row != null) row.Status = res.Success ? "Done ✓" : $"Failed: {res.Message}";
        }
    }

    void Manage_Click(object sender, RoutedEventArgs e)
    {
        var rows = Selected().Where(r => !r.Info.IsArpOnly).ToList();
        if (rows.Count == 0) return;
        var machine = rows.Any(r => r.Info.Source == PackageSource.Chocolatey) || Ui.Confirm("Keep up to date",
            "Is this software installed for all users (machine-wide)?\n\nChoose Yes for machine-wide software (updates run as administrator). Choose Cancel for software installed just for you.", "Yes, all users");
        foreach (var r in rows)
        {
            var scope = r.Info.Source == PackageSource.Chocolatey || machine ? InstallScope.Machine : InstallScope.User;
            try
            {
                ManagedPackageStore.For(scope).Upsert(new ManagedPackage { Source = r.Info.Source, Id = r.Info.Id, Name = r.Info.Name, Scope = scope, Version = r.Info.Version, InstalledBy = SystemInfo.CurrentUser, Origin = "Adopted" });
                r.Info.IsManaged = true;
                r.Info.ManagedScope = scope;
                r.Status = "Now managed";
                AuditLog.Info("Managed", $"{r.Name} is now managed ({scope}) and will be kept up to date.");
            }
            catch (UnauthorizedAccessException)
            {
                r.Status = "Needs administrator";
                Ui.Error("Administrator rights needed", "Managing machine-wide software requires running Software Centre as administrator.");
                break;
            }
        }
        _view.Refresh();
    }

    void Unmanage_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in Selected().Where(r => r.IsManaged))
        {
            try
            {
                ManagedPackageStore.User.Remove(r.Info.Source, r.Info.Id);
                if (SystemInfo.IsElevated) ManagedPackageStore.Machine.Remove(r.Info.Source, r.Info.Id);
                r.Info.IsManaged = false;
                r.Status = "No longer managed";
                AuditLog.Info("Managed", $"{r.Name} is no longer managed by Software Centre.");
            }
            catch (Exception ex) { r.Status = ex.Message; }
        }
        _view.Refresh();
    }
}
