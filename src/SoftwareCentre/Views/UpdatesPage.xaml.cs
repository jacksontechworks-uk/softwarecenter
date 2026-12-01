using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Hosting;

namespace SoftwareCentre.Views;

public partial class UpdatesPage : UserControl, IPage
{
    readonly ObservableCollection<PackageRow> _rows = new();
    readonly bool _client = MainWindow.Current?.Mode == AppMode.Client;
    bool _loaded;

    public string Title => "Updates";
    public string Subtitle => "Available updates from winget and Chocolatey.";

    public UpdatesPage()
    {
        InitializeComponent();
        Table.ItemsSource = _rows;
        if (_client)
        {
            AutoToggles.Visibility = Visibility.Collapsed;
            UpdateManagedButton.Visibility = Visibility.Collapsed;
            UpdateSelectedButton.Content = "Update selected";
            AutoText.Text = "Your organisation's management agent keeps assigned software up to date automatically. You can also update individual apps here; updates for software that wasn't assigned to this PC are sent for approval.";
        }
    }

    public async Task OnShownAsync()
    {
        if (_loaded) return;
        _loaded = true;
        if (!_client)
        {
            UserAuto.IsChecked = await AutoUpdater.IsScheduledAsync(false);
            MachineAuto.IsChecked = await AutoUpdater.IsScheduledAsync(true);
        }
        await LoadAsync();
    }

    async Task LoadAsync()
    {
        Info.Text = "Checking for updates…";
        var list = await MainWindow.Current!.Busy(() => PackageManager.ListUpgradesAsync());
        _rows.Clear();
        foreach (var p in list) _rows.Add(new PackageRow(p) { Selected = p.IsManaged });
        Info.Text = list.Count == 0 ? "Everything is up to date." : $"{list.Count} update(s) available, {list.Count(p => p.IsManaged)} for software managed by Software Centre.";
        MainWindow.Current.SetBadge("updates", list.Count);
        AuditLog.Info("Updates", Info.Text);
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = SelectAll.IsChecked == true;
    }

    async void UpdateSelected_Click(object sender, RoutedEventArgs e)
    {
        var rows = _rows.Where(r => r.Selected).ToList();
        if (rows.Count == 0) { Ui.Info("Nothing selected", "Tick the updates you want to install."); return; }
        await UpdateAsync(rows);
    }

    async void UpdateManaged_Click(object sender, RoutedEventArgs e)
    {
        var rows = _rows.Where(r => r.IsManaged).ToList();
        if (rows.Count == 0) { Ui.Info("Up to date", "All software managed by Software Centre is already up to date."); return; }
        await UpdateAsync(rows);
    }

    async Task UpdateAsync(List<PackageRow> rows)
    {
        if (_client)
        {
            foreach (var r in rows)
            {
                r.Status = "Sending…";
                var resp = await AgentPipe.SendAsync(new PipeRequest { Type = "request", Request = new SelfServiceRequest { Item = r.ToItem(), Action = PackageAction.Upgrade, RequestedBy = SystemInfo.CurrentUser } });
                r.Status = resp?.SelfService?.Message ?? "Agent not reachable";
            }
            return;
        }

        foreach (var r in rows) r.Status = "Updating…";
        var results = await JobRunner.RunAsync(rows.Select(r => new PackageJob
        {
            Action = PackageAction.Upgrade,
            Source = r.Info.Source,
            Id = r.Info.Id,
            Name = r.Info.Name,
            Scope = r.Info.Source == PackageSource.Chocolatey ? InstallScope.Machine : r.Info.ManagedScope ?? InstallScope.User,
        }).ToList());
        foreach (var res in results)
        {
            var row = rows.FirstOrDefault(r => r.Info.Id == res.Job.Id && r.Info.Source == res.Job.Source);
            if (row != null) { row.Status = res.Success ? "Updated ✓" : $"Failed: {res.Message}"; row.Selected = false; }
        }
    }

    async void UserAuto_Click(object sender, RoutedEventArgs e)
    {
        var ok = await AutoUpdater.SetUserScheduleAsync(UserAuto.IsChecked == true);
        if (!ok) UserAuto.IsChecked = !UserAuto.IsChecked;
    }

    async void MachineAuto_Click(object sender, RoutedEventArgs e)
    {
        var enable = MachineAuto.IsChecked == true;
        var ok = await ElevatedActions.InvokeAsync("schedule-machine-updates", "--enabled", enable ? "true" : "false");
        if (!ok) MachineAuto.IsChecked = !enable;
    }
}
