using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Security;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// CVE detection. On a server: every managed computer's inventory, scanned by the server service (daily and on demand).
/// In standalone mode: this computer's installed software, scanned locally.
/// </summary>
public partial class VulnerabilitiesPage : UserControl, IPage
{
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly VulnerabilityScanner _local = new(AppPaths.Ensure(AppPaths.UserData), () => AppSettings.Current.NvdApiKey);
    CancellationTokenSource? _localCts;
    VulnerabilityReport? _network;
    VulnerabilityReport? _report;

    bool ShowingLocal => ViewLocal?.IsChecked == true;

    public string Title => "Vulnerabilities";
    public string Subtitle => "Known CVEs in installed software, matched against the NIST National Vulnerability Database. Scan every managed computer (network) or this server itself.";

    public sealed class FindingRow
    {
        public VulnerabilityFinding F { get; init; } = new();
        public string Name => F.Name;
        public string Version => F.Version;
        public double Score => F.MaxScore;
        public int CveCount => F.Cves.Count;
        public string SeverityText => $"{F.MaxSeverity} {F.MaxScore:0.0}";
        public string Tone => F.MaxSeverity switch { "CRITICAL" or "HIGH" => "danger", "MEDIUM" => "warning", _ => "neutral" };
        public string KevText => F.AnyKnownExploited ? "YES" : "";
        public string? FixedIn => F.FixedIn;
        public string ComputersText => F.Computers.Count <= 3 ? string.Join(", ", F.Computers) : $"{string.Join(", ", F.Computers.Take(3))} +{F.Computers.Count - 3}";
        public string MatchText => F.GuessedCpe ? "From Id" : "Known";
    }

    public VulnerabilitiesPage()
    {
        InitializeComponent();
        _poll.Tick += async (_, _) => await RefreshAsync();
    }

    public async Task OnShownAsync() => await RefreshAsync();

    async void View_Changed(object sender, RoutedEventArgs e)
    {
        if (Findings != null) await RefreshAsync();
    }

    async Task RefreshAsync()
    {
        _network = await ServerContext.GetAsync(c => c.VulnerabilitiesAsync()) ?? _network;
        _report = ShowingLocal ? _local.Report : _network;
        Render();
        var running = _network?.Running == true || _local.Report.Running;
        ScanButton.IsEnabled = _network?.Running != true;
        ScanLocalButton.IsEnabled = !_local.Report.Running;
        StopButton.IsEnabled = ShowingLocal ? _local.Report.Running : _network?.Running == true;
        if (running) _poll.Start(); else _poll.Stop();
    }

    void Render()
    {
        var r = _report;
        if (r == null) return;
        var what = ShowingLocal ? "this computer" : "all managed computers";
        StatusText.Text = r.Running ? $"Scanning {what}… {r.Progress}"
            : r.ScannedAt == null ? $"Not scanned yet. Click {(ShowingLocal ? "Scan this computer" : "Scan network")} (the first scan can take several minutes without an NVD API key)."
            : $"{what}: last scanned {Ui.Relative(r.ScannedAt)} · {r.PackagesChecked} package version(s) checked · {r.PackagesUnmapped} not mappable"
              + (r.Errors.Count > 0 ? $" · {r.Errors.Count} error(s): {r.Errors.Last()}" : "")
              + (ShowingLocal ? "" : " · rescanned daily");
        StatPackages.Text = r.Findings.Count.ToString();
        StatCves.Text = r.Findings.SelectMany(f => f.Cves).Select(c => c.Id).Distinct().Count().ToString();
        StatHigh.Text = r.Findings.SelectMany(f => f.Cves).Where(c => c.Severity is "CRITICAL" or "HIGH").Select(c => c.Id).Distinct().Count().ToString();
        StatKev.Text = r.Findings.SelectMany(f => f.Cves).Where(c => c.KnownExploited).Select(c => c.Id).Distinct().Count().ToString();
        var selected = (Findings.SelectedItem as FindingRow)?.F.PackageId;
        var rows = r.Findings.Select(f => new FindingRow { F = f }).ToList();
        Findings.ItemsSource = rows;
        var again = rows.FirstOrDefault(x => x.F.PackageId == selected);
        if (again != null) Findings.SelectedItem = again;
        else { Cves.ItemsSource = null; DetailHeader.Text = "Select a package to see its CVEs"; }
    }

    void Findings_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Findings.SelectedItem is FindingRow row)
        {
            DetailHeader.Text = $"{row.Name} {row.Version} — {row.CveCount} CVE(s) · {row.F.Cpe}{(row.F.GuessedCpe ? " (product name derived from the package Id; verify)" : "")}";
            Cves.ItemsSource = row.F.Cves;
        }
    }

    void Cves_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Cves.SelectedItem is CveInfo c) Process.Start(new ProcessStartInfo(c.Url) { UseShellExecute = true });
    }

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ViewNetwork.IsChecked = true;
        if (await ServerContext.RunAsync(c => c.StartVulnerabilityScanAsync())) { await Task.Delay(800); await RefreshAsync(); }
    }

    async void ScanLocal_Click(object sender, RoutedEventArgs e)
    {
        ViewLocal.IsChecked = true;
        ScanLocalButton.IsEnabled = false;
        AuditLog.Info("Vulnerabilities", "Scanning this computer's software for known CVEs…");
        _localCts = new CancellationTokenSource();
        try
        {
            var installed = await MainWindow.Current!.Busy(() => PackageManager.ListInstalledAsync(_localCts.Token));
            var upgrades = (await PackageManager.ListUpgradesAsync(_localCts.Token)).ToDictionary(u => u.Key, u => u.AvailableVersion);
            var inv = installed.Select(p => (Environment.MachineName, new InstalledPackage
            {
                Source = p.Source, Id = p.Id, Name = p.Name, Version = p.Version,
                Available = upgrades.TryGetValue(p.Key, out var a) ? a : p.AvailableVersion,
            })).ToList();
            var scan = _local.ScanAsync(inv, _localCts.Token);
            _poll.Start();
            await scan;
        }
        catch (OperationCanceledException) { AuditLog.Warn("Vulnerabilities", "Local scan stopped."); }
        await RefreshAsync();
    }

    async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (ShowingLocal) _localCts?.Cancel();
        else await ServerContext.RunAsync(c => c.StopVulnerabilityScanAsync());
        await Task.Delay(500);
        await RefreshAsync();
    }

    async void ApiKey_Click(object sender, RoutedEventArgs e)
    {
        var form = new FormDialog(Window.GetWindow(this), "NVD API key",
                "Optional. A free key from nvd.nist.gov/developers/request-an-api-key raises the lookup rate limit from about 10 to about 75 packages a minute.", "Save")
            .Text("key", "API key", AppSettings.Current.NvdApiKey ?? "", ServerContext.Snapshot?.HasNvdApiKey == true ? "A key is saved on the server. Leave blank to remove it." : null);
        if (!form.ShowForm()) return;
        var key = form.S("key").Length == 0 ? null : form.S("key");
        AppSettings.Current.NvdApiKey = key;
        AppSettings.Current.Save();
        await ServerContext.RunAsync(c => c.SetNvdKeyAsync(key));
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (Findings.SelectedItem is not FindingRow row) { Ui.Info("Nothing selected", "Select a vulnerable package first."); return; }
        var item = new SoftwareItem { Source = row.F.Source, Id = row.F.PackageId, Name = row.F.Name };
        if (!ShowingLocal)
        {
            var clients = ServerContext.Snapshot?.Clients.Where(c => row.F.Computers.Contains(c.Hostname, StringComparer.OrdinalIgnoreCase)).ToList() ?? new();
            if (!Ui.Confirm("Update affected computers", $"Queue an update of {row.Name} on {clients.Count} computer(s)?", "Queue updates")) return;
            await ServerContext.RunAsync(async c =>
            {
                foreach (var cl in clients) await c.QueueActionAsync(cl.Id, new AgentAction { Type = AgentActionType.Upgrade, Item = item, Trigger = "Vulnerability" });
            });
            Ui.Info("Updates queued", "Agents update the software at their next check-in. Run another scan afterwards to confirm.");
        }
        else
        {
            var scope = ManagedPackageStore.All().FirstOrDefault(m => m.Key == item.Key)?.Scope ?? InstallScope.User;
            await JobRunner.RunAsync(new[] { new PackageJob { Action = PackageAction.Upgrade, Source = item.Source, Id = item.Id, Name = item.Name, Scope = item.Source == PackageSource.Chocolatey ? InstallScope.Machine : scope } });
        }
    }
}
