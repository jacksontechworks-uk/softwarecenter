using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using SoftwareCentre.Core;

namespace SoftwareCentre.Views;

/// <summary>Live audit log. "This app" streams in real time; service logs are tailed from %ProgramData%\SoftwareCentre\Logs.</summary>
public partial class ActivityPage : UserControl, IPage
{
    const int MaxRows = 20000;
    readonly ObservableCollection<AuditEntry> _rows = new();
    readonly ICollectionView _view;
    readonly DispatcherTimer _tail = new() { Interval = TimeSpan.FromSeconds(3) };
    string? _filePrefix;
    readonly Dictionary<string, (long length, int count)> _fileOffsets = new();

    public string Title => "Activity log";
    public string Subtitle => "A live audit trail of every search, install, update, approval and deployment.";

    public ActivityPage()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is AuditEntry e && Matches(e);
        Table.ItemsSource = _view;
        ShowDetail.IsChecked = AppSettings.Current.ShowDebugOutput;

        if (MainWindow.Current?.Mode != AppMode.Server) ((ComboBoxItem)SourceFilter.Items[1]).Visibility = Visibility.Collapsed;
        if (MainWindow.Current?.Mode != AppMode.Client) ((ComboBoxItem)SourceFilter.Items[2]).Visibility = Visibility.Collapsed;
        if (MainWindow.Current?.Mode != AppMode.Server) ((ComboBoxItem)SourceFilter.Items[5]).Visibility = Visibility.Collapsed;

        LoadLocal();
        AuditLog.EntryAdded += e => Dispatcher.BeginInvoke(() => { if (_filePrefix == null) Add(e); });
        _tail.Tick += (_, _) => TailFiles();
    }

    public Task OnShownAsync()
    {
        Scroll();
        return Task.CompletedTask;
    }

    void LoadLocal()
    {
        _rows.Clear();
        var history = AuditLog.LoadHistory(7);
        var live = AuditLog.Snapshot();
        foreach (var e in history.Concat(live).GroupBy(x => (x.Timestamp, x.Message)).Select(g => g.First()).OrderBy(x => x.Timestamp).TakeLast(MaxRows))
            _rows.Add(e);
        UpdateInfo();
    }

    void Add(AuditEntry e)
    {
        _rows.Add(e);
        if (_rows.Count > MaxRows) _rows.RemoveAt(0);
        if (AutoScroll.IsChecked == true && Matches(e)) Scroll();
        UpdateInfo();
    }

    void Scroll()
    {
        if (Table.Items.Count > 0) Table.ScrollIntoView(Table.Items[Table.Items.Count - 1]);
    }

    void UpdateInfo() => Info.Text = $"{_rows.Count:N0} events · logs kept for 60 days in {(_filePrefix == null ? AuditLog.Directory : AppPaths.MachineLogs)}";

    bool _linuxOnly;

    bool Matches(AuditEntry e)
    {
        if (_linuxOnly && e.Category != "Linux") return false;
        if (e.Level == AuditLevel.Debug && ShowDetail?.IsChecked != true) return false;
        switch (LevelFilter?.SelectedIndex)
        {
            case 1 when e.Level is not (AuditLevel.Warning or AuditLevel.Error): return false;
            case 2 when e.Level != AuditLevel.Error: return false;
            case 3 when e.Level != AuditLevel.Success: return false;
        }
        var f = Filter?.Text.Trim() ?? "";
        return f.Length == 0 || e.Message.Contains(f, StringComparison.OrdinalIgnoreCase) || e.Category.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    void Filter_Changed(object sender, RoutedEventArgs e) => _view?.Refresh();

    void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_view == null) return;
        _filePrefix = SourceFilter.SelectedIndex switch { 1 or 5 => "server", 2 => "agent", 3 => "setup", 4 => "autoupdate", _ => null };
        _linuxOnly = SourceFilter.SelectedIndex == 5;
        _fileOffsets.Clear();
        _rows.Clear();
        if (_filePrefix == null)
        {
            _tail.Stop();
            LoadLocal();
        }
        else
        {
            TailFiles();
            _tail.Start();
        }
        Scroll();
    }

    void TailFiles()
    {
        if (_filePrefix == null) return;
        var dirs = _filePrefix == "autoupdate" ? new[] { AppPaths.MachineLogs, AppPaths.UserLogs } : new[] { AppPaths.MachineLogs };
        var added = false;
        foreach (var dir in dirs)
        {
            for (int d = 6; d >= 0; d--)
            {
                var path = Path.Combine(dir, $"{_filePrefix}-{DateTime.Now.AddDays(-d):yyyyMMdd}.jsonl");
                if (!File.Exists(path)) continue;
                var len = new FileInfo(path).Length;
                _fileOffsets.TryGetValue(path, out var seen);
                if (len <= seen.length) continue;
                var all = AuditLog.ReadFile(path).ToList();
                foreach (var e in all.Skip(seen.count)) { _rows.Add(e); added = true; }
                _fileOffsets[path] = (len, all.Count);
            }
        }
        if (added && AutoScroll.IsChecked == true) Scroll();
        UpdateInfo();
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV file|*.csv", FileName = $"SoftwareCentre-activity-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
        if (dlg.ShowDialog() != true) return;
        var sb = new StringBuilder("Timestamp,Level,Category,Message,User,Machine\r\n");
        foreach (var r in _view.Cast<AuditEntry>())
            sb.Append($"{r.Timestamp:O},{r.Level},{Csv(r.Category)},{Csv(r.Message)},{Csv(r.User)},{Csv(r.Machine)}\r\n");
        File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
        AuditLog.Info("Activity", $"Exported {_view.Cast<object>().Count()} events to {dlg.FileName}.");
    }

    static string Csv(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _filePrefix == null ? AuditLog.Directory : AppPaths.MachineLogs;
        if (dir != null && Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }
}
