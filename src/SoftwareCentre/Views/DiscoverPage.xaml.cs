using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Views;

public partial class DiscoverPage : UserControl, IPage
{
    static readonly string[] Popular = { "Google Chrome", "Mozilla Firefox", "7-Zip", "VLC", "Notepad++", "Visual Studio Code", "Adobe Acrobat Reader", "Zoom", "Microsoft Teams", "PowerToys" };

    readonly ObservableCollection<PackageRow> _rows = new();
    readonly bool _client = MainWindow.Current?.Mode == AppMode.Client;
    CancellationTokenSource? _cts;

    public string Title => _client ? "Get software" : "Discover software";
    public string Subtitle => _client
        ? "Request software for this computer. Your administrator reviews requests before they are installed."
        : "Search winget (primary) and Chocolatey (secondary), then install for yourself or for all users.";

    public DiscoverPage()
    {
        InitializeComponent();
        Results.ItemsSource = _rows;
        ScopeMachine.IsChecked = AppSettings.Current.DefaultScope == InstallScope.Machine;
        UseWinget.IsChecked = AppSettings.Current.SearchWinget;
        UseChoco.IsChecked = AppSettings.Current.SearchChocolatey;
        if (_client)
        {
            ScopePanel.Visibility = Visibility.Collapsed;
            InstallSelected.Content = "Request selected";
        }
        foreach (var p in Popular)
        {
            var b = new Button { Content = p, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(12, 5, 12, 5) };
            b.Click += async (_, _) => { QueryBox.Text = p; await SearchAsync(); };
            Suggestions.Children.Add(b);
        }
        UpdateInfo();
        if (MainWindow.Current?.Mode == AppMode.Server)
        {
            PlatformPanel.Visibility = Visibility.Visible;
            Platform_Checked(this, new RoutedEventArgs());
        }
    }

    public Task OnShownAsync()
    {
        QueryBox.Focus();
        return Task.CompletedTask;
    }

    InstallScope Scope => ScopeMachine.IsChecked == true ? InstallScope.Machine : InstallScope.User;

    void QueryBox_TextChanged(object sender, TextChangedEventArgs e) =>
        Placeholder.Visibility = QueryBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    async void QueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(); }
    }

    async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    async Task SearchAsync()
    {
        if (PlatformLinux.IsChecked == true) { await SearchLinuxAsync(); return; }
        var q = QueryBox.Text.Trim();
        if (q.Length < 2 || !SearchButton.IsEnabled) return;
        RepairButton.Visibility = Visibility.Collapsed;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _rows.Clear();
        EmptyState.Visibility = Visibility.Visible;
        EmptyTitle.Text = "Searching…";
        EmptyText.Text = $"Looking for \"{q}\" in the package catalogues.";
        SearchButton.IsEnabled = false;
        try
        {
            var results = await MainWindow.Current!.Busy(() => PackageManager.SearchAsync(q, ct));
            if (ct.IsCancellationRequested) return;
            results = results.Where(r => (r.Source == PackageSource.Winget && UseWinget.IsChecked == true) ||
                                         (r.Source == PackageSource.Chocolatey && UseChoco.IsChecked == true)).ToList();
            var desired = ClientContext.Status?.Desired.Select(d => d.Key).ToHashSet() ?? new HashSet<string>();
            foreach (var r in results)
            {
                var row = new PackageRow(r) { ActionText = _client ? (desired.Contains(r.Key) ? "Install" : "Request") : "Install" };
                if (r.IsManaged) row.Status = "Installed by Software Centre";
                _rows.Add(row);
            }
            EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var problems = PackageManager.LastSearchProblems;
            if (_rows.Count == 0 && problems.Count > 0)
            {
                EmptyTitle.Text = "Search couldn't run";
                EmptyText.Text = string.Join("\n\n", problems);
                RepairButton.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyTitle.Text = "No results";
                EmptyText.Text = $"Nothing matched \"{q}\". Try a shorter or different name.";
            }
            AuditLog.Info("Search", $"\"{q}\": {_rows.Count} result(s).");
        }
        catch (OperationCanceledException) { }
        finally
        {
            SearchButton.IsEnabled = true;
            UpdateInfo();
        }
    }

    async void Repair_Click(object sender, RoutedEventArgs e)
    {
        RepairButton.IsEnabled = false;
        EmptyTitle.Text = "Repairing winget…";
        EmptyText.Text = "Registering App Installer and refreshing the winget source. This can take a minute.";
        var msg = await MainWindow.Current!.Busy(() => PackageManager.Winget.RepairAsync());
        AuditLog.Info("Dependencies", msg);
        await MainWindow.Current.RefreshDependenciesAsync();
        RepairButton.IsEnabled = true;
        EmptyTitle.Text = "Repair finished";
        EmptyText.Text = msg;
        if (QueryBox.Text.Trim().Length >= 2) await SearchAsync();
    }

    void UpdateInfo() => ResultInfo.Text = _rows.Count == 0 ? "" : $"{_rows.Count} result(s). Tick several to {(_client ? "request" : "install")} them together.";

    async void RowAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PackageRow row) await ActAsync(new[] { row });
    }

    async void InstallSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _rows.Where(r => r.Selected).ToList();
        if (selected.Count == 0)
        {
            Ui.Info("Nothing selected", "Tick the software you want, then choose this again.");
            return;
        }
        await ActAsync(selected);
    }

    async Task ActAsync(IReadOnlyList<PackageRow> rows)
    {
        foreach (var r in rows) { r.CanAct = false; r.Status = _client ? "Sending request…" : "Queued…"; }

        if (_client)
        {
            foreach (var r in rows)
            {
                var resp = await AgentPipe.SendAsync(new PipeRequest
                {
                    Type = "request",
                    Request = new SelfServiceRequest { Item = r.ToItem(), Action = PackageAction.Install, RequestedBy = SystemInfo.CurrentUser },
                });
                var ss = resp?.SelfService;
                r.Status = ss?.Decision switch
                {
                    SelfServiceDecision.PendingReview => "Awaiting administrator approval",
                    SelfServiceDecision.InstallNow or SelfServiceDecision.AlreadyAssigned => "Installing via your organisation…",
                    SelfServiceDecision.NotApproved => "This PC is not approved yet",
                    null => "Agent not reachable",
                    _ => ss.Message,
                };
                r.CanAct = ss == null || ss.Decision is SelfServiceDecision.Rejected or SelfServiceDecision.NotApproved;
            }
            var first = rows.Count == 1 ? rows[0].Status : $"{rows.Count} requests sent.";
            Ui.Info("Request sent", $"{first}\n\nYou can follow progress under My requests.");
            return;
        }

        var scope = Scope;
        var jobs = rows.Select(r => new PackageJob
        {
            Action = PackageAction.Install,
            Source = r.Info.Source,
            Id = r.Info.Id,
            Name = r.Info.Name,
            Scope = r.Info.Source == PackageSource.Chocolatey ? InstallScope.Machine : scope,
        }).ToList();
        foreach (var r in rows) r.Status = "Installing…";

        var results = await JobRunner.RunAsync(jobs);
        foreach (var res in results)
        {
            var row = rows.FirstOrDefault(r => r.Info.Id == res.Job.Id && r.Info.Source == res.Job.Source);
            if (row == null) continue;
            row.Status = res.Success ? (res.RebootRequired ? "Installed — restart required" : "Installed ✓") : $"Failed: {res.Message}";
            row.CanAct = !res.Success;
            if (res.Success) row.Info.IsManaged = true;
        }
        var failed = results.Count(r => !r.Success);
        if (failed > 0) Ui.Error("Some installs failed", string.Join("\n", results.Where(r => !r.Success).Select(r => $"• {r.Job.Name}: {r.Message}")) + "\n\nSee the Activity log for full installer output.");
    }
}
