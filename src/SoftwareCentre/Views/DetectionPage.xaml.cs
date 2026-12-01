using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Deploy;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public sealed class HostRow : ObservableObject
{
    bool _selected;
    string? _status;
    public HostRow(DiscoveredHost h) => Host = h;
    public DiscoveredHost Host { get; }
    public string Hostname => Host.Hostname ?? "";
    public string Address => Host.Address;
    public string? Mac => Host.Mac;
    public string PingText => Host.Responds ? "✓" : "—";
    public string SmbText => Host.SmbOpen ? "✓" : "—";
    public string Source => Host.Source;
    public string Managed => Host.ManagedStatus ?? "Not managed";
    public bool IsManaged => Host.ManagedStatus != null;
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public string? Status { get => _status; set => Set(ref _status, value); }
}

public partial class DetectionPage : UserControl, IPage
{
    readonly ObservableCollection<HostRow> _rows = new();
    CancellationTokenSource? _cts;

    public string Title => "Detection & deploy";
    public string Subtitle => "Find computers on the network or in Active Directory and push the agent to them.";

    public DetectionPage()
    {
        InitializeComponent();
        Table.ItemsSource = _rows;
        RangeBox.Text = string.Join(", ", NetworkScanner.LocalSubnets());
        AdButton.IsEnabled = SystemInfo.IsDomainJoined;
        if (!SystemInfo.IsDomainJoined) AdButton.ToolTip = "This server is not joined to a domain.";
    }

    public Task OnShownAsync() => Task.CompletedTask;

    void SetScanning(bool scanning)
    {
        ScanButton.IsEnabled = !scanning;
        AdButton.IsEnabled = !scanning && SystemInfo.IsDomainJoined;
        CancelButton.IsEnabled = scanning;
        Progress.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
    }

    IProgress<(int done, int total)> ProgressReporter() => new Progress<(int done, int total)>(p =>
    {
        Progress.Maximum = Math.Max(1, p.total);
        Progress.Value = p.done;
        Info.Text = $"Checked {p.done} of {p.total}…";
    });

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        List<System.Net.IPAddress> addresses;
        try { addresses = NetworkScanner.ExpandRange(RangeBox.Text); }
        catch (Exception ex) { Ui.Error("Invalid range", ex.Message); return; }
        if (addresses.Count == 0) { Ui.Info("Nothing to scan", "Enter a subnet, range or host names."); return; }

        await RunScanAsync(ct => NetworkScanner.ScanAsync(addresses, ProgressReporter(), ct), $"network scan of {addresses.Count} address(es)");
    }

    async void Ad_Click(object sender, RoutedEventArgs e) =>
        await RunScanAsync(ct => NetworkScanner.QueryActiveDirectoryAsync(ProgressReporter(), ct), "Active Directory query");

    async Task RunScanAsync(Func<CancellationToken, Task<List<DiscoveredHost>>> scan, string what)
    {
        _cts = new CancellationTokenSource();
        SetScanning(true);
        AuditLog.Info("Detection", $"Starting {what}…");
        try
        {
            await ServerContext.RefreshAsync();
            var hosts = await scan(_cts.Token);
            Merge(hosts);
            AuditLog.Success("Detection", $"{what}: {hosts.Count} computer(s) found.");
        }
        catch (OperationCanceledException) { AuditLog.Warn("Detection", "Detection stopped."); }
        catch (Exception ex) { Ui.Error("Detection failed", ex.Message); }
        finally
        {
            SetScanning(false);
            Info.Text = $"{_rows.Count} computer(s) · {_rows.Count(r => !r.IsManaged)} without the agent.";
        }
    }

    void Merge(List<DiscoveredHost> hosts)
    {
        var clients = ServerContext.Snapshot?.Clients ?? new List<ClientView>();
        foreach (var h in hosts)
        {
            var match = clients.FirstOrDefault(c =>
                (h.Mac != null && c.Record.Macs.Any(m => SystemInfo.NormaliseMac(m) == SystemInfo.NormaliseMac(h.Mac))) ||
                (h.Hostname != null && c.Hostname.Equals(h.Hostname, StringComparison.OrdinalIgnoreCase)));
            if (match != null) h.ManagedStatus = match.StatusText;
            if (Environment.MachineName.Equals(h.Hostname, StringComparison.OrdinalIgnoreCase)) h.ManagedStatus = "This server";

            var existing = _rows.FirstOrDefault(r => (r.Hostname.Length > 0 && r.Hostname.Equals(h.Hostname ?? "", StringComparison.OrdinalIgnoreCase)) || r.Address == h.Address);
            if (existing != null) _rows.Remove(existing);
            _rows.Add(new HostRow(h));
        }
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    void SelectUnmanaged_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = !r.IsManaged && r.Host.SmbOpen;
    }

    void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = false;
    }

    async void Deploy_Click(object sender, RoutedEventArgs e)
    {
        var targets = _rows.Where(r => r.Selected).ToList();
        if (targets.Count == 0) { Ui.Info("No computers selected", "Tick the computers to deploy the agent to (Select unmanaged is a quick start)."); return; }
        DeployButton.IsEnabled = false;
        try
        {
            var done = await AgentDeployFlow.DeployAsync(Window.GetWindow(this), targets.Select(t => t.Host.Target).ToList(), reinstall: false,
                (target, msg) => { var row = targets.FirstOrDefault(t => t.Host.Target == target); if (row != null) row.Status = msg; });
            foreach (var row in targets.Where(t => done?.Contains(t.Host.Target) == true))
            {
                row.Host.ManagedStatus = "Joined";
                row.Selected = false;
            }
        }
        finally { DeployButton.IsEnabled = true; }
    }

    static string ServerFqdn()
    {
        try { return System.Net.Dns.GetHostEntry(Environment.MachineName).HostName; }
        catch { return Environment.MachineName; }
    }
}
