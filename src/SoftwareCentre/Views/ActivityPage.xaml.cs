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
        if (MainWindow.Current?.Mode != AppMode.Server) ((ComboBoxItem)SourceFilter.Items[6]).Visibility = Visibility.Collapsed;

        LoadLocal();
        AuditLog.EntryAdded += e => Dispatcher.BeginInvoke(() => { if (_filePrefix == null) Add(e); });
        _tail.Tick += (_, _) => TailFiles();
    }

    public async Task OnShownAsync()
    {
        if (ActivityPageTasks.Requested)
        {
            ActivityPageTasks.Requested = false;
            if (SourceFilter.SelectedIndex != 6) SourceFilter.SelectedIndex = 6; else await LoadTasksAsync();
        }
        Scroll();
    }

    // ------------------------------------------------------------------ task history

    public sealed record TaskRow(Core.Linux.LinuxOperationView Op)
    {
        public DateTimeOffset Started => Op.Started;
        public string Section => Op.Category;
        public string Source => Op.HostName;
        public string Title => Op.Title;
        public string Took => Op.IsRunning ? "running" : Core.Linux.LinuxOperations.Elapsed(Op);
        public string Outcome => Op.IsRunning ? Op.Step : Op.Result ?? "";
        public string StateText => Op.State switch { Core.Linux.LinuxOperationState.Running => "Running", Core.Linux.LinuxOperationState.Succeeded => "Succeeded", Core.Linux.LinuxOperationState.Failed => "Failed", _ => "Stopped" };
        public string Tone => Op.State switch { Core.Linux.LinuxOperationState.Running => "info", Core.Linux.LinuxOperationState.Succeeded => "success", Core.Linux.LinuxOperationState.Failed => "danger", _ => "warning" };
    }

    List<TaskRow> _tasks = new();
    bool TasksMode => SourceFilter.SelectedIndex == 6;

    async Task LoadTasksAsync()
    {
        var hours = int.TryParse((TaskWindow.SelectedItem as ComboBoxItem)?.Tag as string, out var h) ? h : 24;
        Info.Text = "Loading task history…";
        var list = await ServerContext.GetAsync(c => c.TaskHistoryAsync(hours));
        if (!TasksMode) return;
        _tasks = (list ?? new()).Select(o => new TaskRow(o)).ToList();
        ApplyTaskFilter();
    }

    void ApplyTaskFilter()
    {
        var f = Filter.Text.Trim();
        var shown = _tasks.Where(t => LevelFilter.SelectedIndex switch
            {
                1 => t.Op.State is Core.Linux.LinuxOperationState.Failed or Core.Linux.LinuxOperationState.Stopped,
                2 => t.Op.State == Core.Linux.LinuxOperationState.Failed,
                3 => t.Op.State == Core.Linux.LinuxOperationState.Succeeded,
                _ => true,
            })
            .Where(t => f.Length == 0 || t.Title.Contains(f, StringComparison.OrdinalIgnoreCase) || t.Source.Contains(f, StringComparison.OrdinalIgnoreCase) || t.Outcome.Contains(f, StringComparison.OrdinalIgnoreCase))
            .ToList();
        TasksTable.ItemsSource = shown;
        Info.Text = $"{shown.Count:N0} task(s) started in the {((TaskWindow.SelectedItem as ComboBoxItem)?.Content as string ?? "").ToLowerInvariant()} · double-click a task for its stages and output · task output is kept for 30 days";
    }

    async void TaskWindow_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && TasksMode) await LoadTasksAsync();
    }

    void TasksTable_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (TasksTable.SelectedItem is not TaskRow row) return;
        var view = new TaskDetailView { Margin = new Thickness(16) };
        var w = new Window
        {
            Title = $"{row.Source}: {row.Title}", Width = 1000, Height = 560, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = view,
        };
        w.SetResourceReference(Window.BackgroundProperty, "SurfaceBrush");
        w.Loaded += (_, _) => view.Show(row.Op.Id, row.Op);
        w.Show();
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

    void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (TasksTable != null && TasksMode) { ApplyTaskFilter(); return; }
        _view?.Refresh();
    }

    void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_view == null) return;
        var tasks = TasksMode;
        TasksTable.Visibility = TaskWindow.Visibility = tasks ? Visibility.Visible : Visibility.Collapsed;
        Table.Visibility = AutoScroll.Visibility = ShowDetail.Visibility = tasks ? Visibility.Collapsed : Visibility.Visible;
        if (tasks)
        {
            _tail.Stop();
            _filePrefix = "tasks";
            _ = LoadTasksAsync();
            return;
        }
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
        if (TasksMode)
        {
            var save = new Microsoft.Win32.SaveFileDialog { Filter = "CSV file|*.csv", FileName = $"SoftwareCentre-tasks-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
            if (save.ShowDialog() != true) return;
            var csv = new StringBuilder("Started,Finished,Result,Section,Source,Task,Trigger,Took,Exit code,Outcome\r\n");
            foreach (var t in TasksTable.ItemsSource?.Cast<TaskRow>() ?? Enumerable.Empty<TaskRow>())
                csv.Append($"{t.Op.Started:O},{t.Op.Finished:O},{t.StateText},{Csv(t.Section)},{Csv(t.Source)},{Csv(t.Title)},{Csv(t.Op.Trigger)},{Csv(t.Took)},{t.Op.ExitCode},{Csv(t.Outcome)}\r\n");
            File.WriteAllText(save.FileName, csv.ToString(), Encoding.UTF8);
            return;
        }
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
