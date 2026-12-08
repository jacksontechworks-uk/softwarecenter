using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre;

/// <summary>
/// Polls the server for running and recent Linux tasks (checks, updates, installs, restarts). Polls every 2 seconds
/// while something runs, otherwise every 8 seconds, and raises <see cref="Finished"/> when a task ends.
/// </summary>
public static class LinuxOpsMonitor
{
    public static List<LinuxOperationView> Ops { get; private set; } = new();
    public static event Action? Changed;
    public static event Action<LinuxOperationView>? Finished;
    static DispatcherTimer? _timer;
    static bool _polling;

    public static IEnumerable<LinuxOperationView> Running => Ops.Where(o => o.IsRunning);

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
        _ = PollAsync();
    }

    /// <summary>Poll now (after starting a task) and keep polling quickly.</summary>
    public static void Kick()
    {
        if (_timer != null) _timer.Interval = TimeSpan.FromSeconds(1);
        _ = PollAsync();
    }

    public static LinuxOperationView? LatestFor(string hostId) =>
        Ops.Where(o => o.HostId == hostId).OrderByDescending(o => o.IsRunning).ThenByDescending(o => o.Started).FirstOrDefault();

    static async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            using var client = AdminClient.TryCreate();
            if (client == null) return;
            var list = await client.LinuxOpsAsync();
            var before = Ops.Where(o => o.IsRunning).Select(o => o.Id).ToHashSet();
            Ops = list;
            Changed?.Invoke();
            var finished = list.Where(o => !o.IsRunning && before.Contains(o.Id)).ToList();
            foreach (var f in finished) Finished?.Invoke(f);
            if (finished.Count > 0) await ServerContext.RefreshAsync();
            if (_timer != null) _timer.Interval = TimeSpan.FromSeconds(list.Any(o => o.IsRunning) ? 2 : 8);
        }
        catch { }
        finally { _polling = false; }
    }

    public static async Task StopAsync(LinuxOperationView op)
    {
        if (!Ui.Confirm("Stop task", $"Stop \"{op.Title}\" on {op.HostName}?\n\nThe command and everything it started (for example apt or dpkg) is stopped on the computer. A half-finished package install is completed automatically before the next one.", "Stop", danger: true)) return;
        await ServerContext.RunAsync(c => c.StopLinuxOpAsync(op.Id));
        Kick();
    }

    public static string StateText(LinuxOperationView o) => o.State switch
    {
        LinuxOperationState.Running => $"Running · {Ui.Relative(o.Started)}",
        LinuxOperationState.Succeeded => "Finished",
        LinuxOperationState.Failed => "Failed",
        _ => "Stopped",
    };
}

/// <summary>A spinning glyph shown while something is running.</summary>
public sealed class Spinner : TextBlock
{
    public Spinner(double size = 13)
    {
        Text = "";
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        FontSize = size;
        VerticalAlignment = VerticalAlignment.Center;
        RenderTransformOrigin = new Point(0.5, 0.5);
        var rotate = new RotateTransform();
        RenderTransform = rotate;
        SetResourceReference(ForegroundProperty, "AccentBrush");
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.2)) { RepeatBehavior = RepeatBehavior.Forever });
    }
}

/// <summary>
/// One task in detail: computer, connection, stages (with a spinner on the current one), elapsed time, last activity,
/// exit code, and the commands' stdout / stderr. Copy or export the output. No percentages — package managers don't
/// give reliable ones, so progress is shown as stages and time.
/// </summary>
public sealed class TaskDetailView : Grid
{
    sealed record LineVm(string Text, string Brush);

    readonly TextBlock _host = new() { FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _hostInfo = new() { FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Border _connBadge = new() { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _conn = new() { FontSize = 11, FontWeight = FontWeights.SemiBold };
    readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _timing = new() { FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _result = new() { FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly StackPanel _stages = new() { Margin = new Thickness(0, 8, 0, 0) };
    readonly ListBox _output = new() { BorderThickness = new Thickness(0), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11.5 };
    readonly ObservableCollection<LineVm> _lines = new();
    readonly Button _stop = new() { Content = "Stop", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
    readonly CheckBox _showOutput = new() { Content = "Show output (stdout / stderr)", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    readonly CheckBox _follow = new() { Content = "Follow", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), ToolTip = "Keep scrolling to the newest output" };
    readonly Border _outputBorder = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Margin = new Thickness(12, 0, 0, 0) };
    readonly ColumnDefinition _outputColumn = new() { Width = new GridLength(1, GridUnitType.Star) };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly TextBlock _empty = new() { Text = "Select a task to see its stages and output.", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Grid _content = new();
    LinuxOperationView? _op;
    string? _shownOp;
    int _next;
    bool _fetching;

    public string? OpId { get; private set; }

    public TaskDetailView()
    {
        _empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _hostInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _timing.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _connBadge.Child = _conn;
        _stop.SetResourceReference(StyleProperty, "DangerButton");
        _stop.Click += async (_, _) => { if (_op is { IsRunning: true } op) await LinuxOpsMonitor.StopAsync(op); };
        _showOutput.Click += (_, _) => LayoutOutput();

        // Left: summary and stages
        var left = new StackPanel();
        var hostRow = new DockPanel();
        DockPanel.SetDock(_connBadge, Dock.Right);
        hostRow.Children.Add(_connBadge);
        hostRow.Children.Add(_host);
        left.Children.Add(hostRow);
        left.Children.Add(_hostInfo);
        left.Children.Add(_title);
        left.Children.Add(_timing);
        left.Children.Add(_stages);
        left.Children.Add(_result);
        var leftScroll = new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        // Right: output
        var copy = new Button { Content = "Copy", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
        copy.Click += (_, _) => Ui.CopyToClipboard(OutputText());
        var export = new Button { Content = "Export…", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
        export.Click += (_, _) => Export();
        var bar = new DockPanel { Margin = new Thickness(12, 0, 0, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(copy);
        buttons.Children.Add(export);
        buttons.Children.Add(_stop);
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        var toggles = new StackPanel { Orientation = Orientation.Horizontal };
        toggles.Children.Add(_showOutput);
        toggles.Children.Add(_follow);
        bar.Children.Add(toggles);
        _outputBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _outputBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceAltBrush");
        _output.Background = Brushes.Transparent;
        _output.ItemsSource = _lines;
        _output.ItemTemplate = LineTemplate();
        VirtualizingPanel.SetIsVirtualizing(_output, true);
        VirtualizingPanel.SetScrollUnit(_output, ScrollUnit.Pixel);
        ScrollViewer.SetHorizontalScrollBarVisibility(_output, ScrollBarVisibility.Disabled);
        _outputBorder.Child = _output;
        var right = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        right.Children.Add(bar);
        right.Children.Add(_outputBorder);

        _content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        _content.ColumnDefinitions.Add(_outputColumn);
        Grid.SetColumn(right, 1);
        _content.Children.Add(leftScroll);
        _content.Children.Add(right);
        Children.Add(_content);
        Children.Add(_empty);

        _timer.Tick += async (_, _) => await TickAsync();
        IsVisibleChanged += (_, _) => { if (IsVisible) { _timer.Start(); _ = TickAsync(); } else _timer.Stop(); };
        Show(null);
    }

    static DataTemplate LineTemplate()
    {
        var f = new FrameworkElementFactory(typeof(TextBlock));
        f.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(LineVm.Text)));
        f.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        f.SetValue(TextBlock.MarginProperty, new Thickness(6, 0, 6, 0));
        f.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(LineVm.Brush)) { Converter = new ResourceBrushConverter() });
        return new DataTemplate { VisualTree = f };
    }

    /// <summary>Looks a brush up by resource key (so light and dark themes both work).</summary>
    sealed class ResourceBrushConverter : System.Windows.Data.IValueConverter
    {
        public object? Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => Application.Current.TryFindResource(value as string ?? "TextBrush") as Brush;
        public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
    }

    void LayoutOutput()
    {
        var on = _showOutput.IsChecked == true;
        _outputBorder.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _follow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows a message instead of a task (e.g. a Windows agent's activity, which has no server-side output).</summary>
    public void ShowMessage(string message)
    {
        OpId = null;
        _op = null;
        _shownOp = null;
        _lines.Clear();
        _empty.Text = message;
        _content.Visibility = Visibility.Collapsed;
        _empty.Visibility = Visibility.Visible;
    }

    /// <param name="known">The task as already known (e.g. from the Activity log's history), if it isn't a recent one.</param>
    public void Show(string? opId, LinuxOperationView? known = null)
    {
        OpId = opId;
        _op = opId == null ? null : LinuxOpsMonitor.Ops.FirstOrDefault(o => o.Id == opId) ?? (known?.Id == opId ? known : null);
        _empty.Text = "Select a task to see its stages and output.";
        _content.Visibility = opId == null ? Visibility.Collapsed : Visibility.Visible;
        _empty.Visibility = opId == null ? Visibility.Visible : Visibility.Collapsed;
        if (opId != _shownOp)
        {
            _shownOp = opId;
            _next = 0;
            _lines.Clear();
        }
        Render();
        _ = TickAsync();
    }

    void Render()
    {
        var op = _op;
        if (op == null) return;
        _host.Text = op.HostName;
        _hostInfo.Text = op.HostInfo ?? (op.Category == "Software Centre" ? "Work done by the management server" : $"{op.Platform} · managed over SSH");
        _conn.Text = op.Connection;
        var (bg, fg) = op.Connection switch
        {
            "Connected" => ("SuccessSoftBrush", "SuccessBrush"),
            "Connecting" => ("AccentSoftBrush", "AccentBrush"),
            "Failed" => ("DangerSoftBrush", "DangerBrush"),
            _ => ("NeutralSoftBrush", "TextSecondaryBrush"),
        };
        _connBadge.SetResourceReference(Border.BackgroundProperty, bg);
        _conn.SetResourceReference(TextBlock.ForegroundProperty, fg);
        _title.Text = $"{op.Title}  ·  {op.Trigger}";
        var elapsed = LinuxOperations.Elapsed(op);
        var quiet = DateTimeOffset.Now - op.LastActivity;
        _timing.Text = op.IsRunning
            ? $"Elapsed {elapsed}  ·  last activity {(quiet.TotalSeconds < 5 ? "just now" : quiet.TotalMinutes < 1 ? $"{quiet.TotalSeconds:0} s ago" : $"{quiet.TotalMinutes:0} min ago")}" +
              (quiet.TotalMinutes >= 2 ? "  ⚠ no output for a while — it may be waiting on a slow download or a prompt" : "")
            : $"Took {elapsed}  ·  finished {op.Finished:ddd HH:mm:ss}{(op.ExitCode is int code ? $"  ·  exit code {code}" : "")}";
        _timing.SetResourceReference(TextBlock.ForegroundProperty, op.IsRunning && quiet.TotalMinutes >= 2 ? "WarningBrush" : "TextSecondaryBrush");
        _result.Text = op.IsRunning ? "" : (op.State == LinuxOperationState.Succeeded ? "✓ " : op.State == LinuxOperationState.Failed ? "✗ " : "■ ") + op.Result;
        _result.SetResourceReference(TextBlock.ForegroundProperty, op.State switch
        {
            LinuxOperationState.Succeeded => "SuccessBrush", LinuxOperationState.Failed => "DangerBrush", LinuxOperationState.Stopped => "WarningBrush", _ => "TextBrush",
        });
        _stop.Visibility = op.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        RenderStages(op);
    }

    void RenderStages(LinuxOperationView op)
    {
        _stages.Children.Clear();
        foreach (var s in op.Stages)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            FrameworkElement icon = s.State == TaskStageState.Running
                ? new Spinner(12)
                : new TextBlock
                {
                    Text = s.State switch { TaskStageState.Done => "✓", TaskStageState.Failed => "✗", TaskStageState.Skipped => "–", _ => "○" },
                    FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center,
                };
            icon.Width = 16;
            icon.Margin = new Thickness(0, 0, 8, 0);
            if (icon is TextBlock it)
                it.SetResourceReference(TextBlock.ForegroundProperty, s.State switch
                {
                    TaskStageState.Done => "SuccessBrush", TaskStageState.Failed => "DangerBrush", _ => "TextMutedBrush",
                });
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var timing = s.State == TaskStageState.Running && s.Started is { } st ? $"{(DateTimeOffset.Now - st):mm\\:ss}"
                : s is { State: TaskStageState.Done or TaskStageState.Failed, Started: { } a, Finished: { } b } && (b - a).TotalSeconds >= 1 ? $"{(b - a):mm\\:ss}" : "";
            if (timing.Length > 0)
            {
                var t = new TextBlock { Text = timing, FontSize = 11, Margin = new Thickness(6, 0, 0, 0) };
                t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                DockPanel.SetDock(t, Dock.Right);
                row.Children.Add(t);
            }
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new System.Windows.Documents.Run(s.Title) { FontWeight = s.State == TaskStageState.Running ? FontWeights.SemiBold : FontWeights.Normal });
            if (!string.IsNullOrEmpty(s.Detail)) text.Inlines.Add(new System.Windows.Documents.Run($"  · {s.Detail}") { FontSize = 11 });
            if (s.State is TaskStageState.Pending or TaskStageState.Skipped) text.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            else if (s.State == TaskStageState.Failed) text.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            row.Children.Add(text);
            _stages.Children.Add(row);
        }
    }

    async Task TickAsync()
    {
        if (OpId == null || !IsVisible) return;
        var fresh = LinuxOpsMonitor.Ops.FirstOrDefault(o => o.Id == OpId);
        if (fresh != null) _op = fresh;
        Render();
        if (_fetching || _showOutput.IsChecked != true) return;
        if (_op != null && _next >= _op.LineCount && !_op.IsRunning && _lines.Count > 0) return;
        _fetching = true;
        try
        {
            using var client = AdminClient.TryCreate();
            if (client == null) return;
            var id = OpId;
            for (var page = 0; page < 5; page++)
            {
                // Works for recent tasks and for older ones in the saved history.
                var output = await client.TaskOutputAsync(id, _next);
                if (id != OpId) return;
                if (output.Operation != null) { _op = output.Operation; Render(); }
                foreach (var l in output.Lines)
                    _lines.Add(new LineVm($"[{l.T.LocalDateTime:HH:mm:ss}] {l.Text}", l.S switch { TaskStream.Stderr => "DangerBrush", TaskStream.Info => "AccentBrush", _ => "TextBrush" }));
                while (_lines.Count > 6000) _lines.RemoveAt(0);
                var more = output.Next > _next && output.Lines.Count >= 2000;
                _next = output.Next;
                if (output.Lines.Count > 0 && _follow.IsChecked == true) _output.ScrollIntoView(_lines[^1]);
                if (!more) break;
            }
        }
        catch { }
        finally { _fetching = false; }
    }

    string OutputText()
    {
        var op = _op;
        var head = op == null ? "" :
            $"Software Centre task: {op.Title}\n{(op.Category == "Software Centre" ? "Source" : "Computer")}: {op.HostName} ({op.HostInfo})\nTrigger: {op.Trigger}\nStarted: {op.Started:yyyy-MM-dd HH:mm:ss}  Finished: {op.Finished:yyyy-MM-dd HH:mm:ss}  Elapsed: {LinuxOperations.Elapsed(op)}\n" +
            $"State: {op.State}{(op.ExitCode is int c ? $"  Exit code: {c}" : "")}\nResult: {op.Result}\n\nStages:\n" +
            string.Join("\n", op.Stages.Select(s => $"  [{s.State}] {s.Title}{(string.IsNullOrEmpty(s.Detail) ? "" : " — " + s.Detail)}")) + "\n\nOutput:\n";
        return head + string.Join("\n", _lines.Select(l => (l.Brush == "DangerBrush" ? "stderr " : l.Brush == "AccentBrush" ? "info   " : "stdout ") + l.Text));
    }

    void Export()
    {
        if (_op == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Log file|*.log|Text file|*.txt",
            FileName = $"{_op.HostName}-{_op.Title.Replace(' ', '-')}-{_op.Started:yyyyMMdd-HHmm}.log".Replace(':', '-'),
        };
        if (dlg.ShowDialog() != true) return;
        System.IO.File.WriteAllText(dlg.FileName, OutputText());
    }
}


/// <summary>
/// The pull-up Tasks bar at the bottom of the console: everything happening now, in two sections. "Software Centre"
/// is the server's own work (catalogue and update-cache refreshes, repository syncs, vulnerability scans, compliance
/// assessments); "Computers" is work on computers (Linux tasks over SSH, and what Windows agents report they're doing).
/// Finished tasks clear themselves after a short while (failures stay until cleared); the Activity log keeps the
/// history. Tasks run on the server, so you can leave the page or close the app and come back.
/// </summary>
public sealed class ActivityBar
{
    const string ServerSection = "Software Centre";
    const string ComputerSection = "Computers";
    /// <summary>How long a successful task stays in the bar after it finishes.</summary>
    static readonly TimeSpan KeepSucceeded = TimeSpan.FromSeconds(45);
    /// <summary>Failed or stopped tasks stay until cleared, up to this long.</summary>
    static readonly TimeSpan KeepFailed = TimeSpan.FromHours(12);

    /// <summary>A row: a server-side task, or a Windows agent's reported activity.</summary>
    sealed record Row(LinuxOperationView? Op, ClientView? Agent);

    readonly Border _drawer;
    readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    readonly TaskDetailView _detail = new();
    readonly ToggleButton _toggle = new() { Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(12, 0, 0, 0), ToolTip = "Show what Software Centre and your computers are doing" };
    readonly StackPanel _toggleContent = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _toggleText = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    readonly ContentControl _toggleSpin = new() { Focusable = false, Margin = new Thickness(0, 0, 6, 0) };
    readonly RadioButton _serverTab = new() { GroupName = "TaskSections", Padding = new Thickness(10, 3, 10, 3) };
    readonly RadioButton _computerTab = new() { GroupName = "TaskSections", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(4, 0, 0, 0) };
    readonly Button _clear = new() { Content = "Clear finished", Padding = new Thickness(8, 2, 8, 2), ToolTip = "Remove finished tasks from this list (the Activity log keeps them)" };
    readonly TextBlock _emptyText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 10, 4, 0), FontSize = 12 };
    readonly HashSet<string> _dismissed = new();
    /// <summary>Tasks opened explicitly stay listed even if finished long ago.</summary>
    readonly HashSet<string> _pinned = new();
    string _section = ComputerSection;
    string? _selectedAgent;
    bool _rendering;

    public ActivityBar(Panel buttonHost, Decorator drawerHost)
    {
        _toggleContent.Children.Add(_toggleSpin);
        _toggleContent.Children.Add(_toggleText);
        _toggle.Content = _toggleContent;
        _toggle.Checked += (_, _) => Open(true);
        _toggle.Unchecked += (_, _) => Open(false);
        buttonHost.Children.Add(_toggle);

        foreach (var tab in new[] { _serverTab, _computerTab })
        {
            tab.SetResourceReference(FrameworkElement.StyleProperty, "Segment");
            tab.Checked += (_, _) =>
            {
                if (_rendering) return;
                _section = tab == _serverTab ? ServerSection : ComputerSection;
                _detail.Show(null);
                _selectedAgent = null;
                Refresh();
            };
        }
        _computerTab.IsChecked = true;
        _clear.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        _clear.Click += (_, _) =>
        {
            foreach (var o in LinuxOpsMonitor.Ops.Where(o => !o.IsRunning)) _dismissed.Add(o.Id);
            _pinned.Clear();
            _detail.Show(null);
            Refresh();
        };
        _list.SelectionChanged += (_, _) =>
        {
            if (_rendering) return;
            switch ((_list.SelectedItem as FrameworkElement)?.Tag)
            {
                case LinuxOperationView op when op.Id != _detail.OpId: _selectedAgent = null; _detail.Show(op.Id); break;
                case ClientView c: _selectedAgent = c.Id; ShowAgent(c); break;
            }
        };
        _emptyText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var left = new DockPanel { Margin = new Thickness(0, 0, 12, 0) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var close = new Button { Content = "Hide ▾", Padding = new Thickness(8, 2, 8, 2) };
        close.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        close.Click += (_, _) => _toggle.IsChecked = false;
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        tabs.Children.Add(_serverTab);
        tabs.Children.Add(_computerTab);
        var tabsBorder = new Border { Child = tabs, CornerRadius = new CornerRadius(7), Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Left };
        tabsBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceAltBrush");
        head.Children.Add(tabsBorder);
        DockPanel.SetDock(head, Dock.Top);
        left.Children.Add(head);

        var foot = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var history = new Button { Content = "Task history…", Padding = new Thickness(8, 2, 8, 2), ToolTip = "Finished tasks over a time window you choose (Activity log)" };
        history.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        history.Click += (_, _) => { ActivityPageTasks.Requested = true; MainWindow.Current?.Navigate("activity"); };
        DockPanel.SetDock(history, Dock.Right);
        foot.Children.Add(history);
        foot.Children.Add(_clear);
        DockPanel.SetDock(foot, Dock.Bottom);
        left.Children.Add(foot);
        var listArea = new Grid();
        listArea.Children.Add(_list);
        listArea.Children.Add(_emptyText);
        left.Children.Add(listArea);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_detail, 1);
        body.Children.Add(left);
        body.Children.Add(_detail);

        _drawer = new Border { Height = 380, Padding = new Thickness(0, 4, 0, 10), Child = body, Visibility = Visibility.Collapsed };
        drawerHost.Child = _drawer;

        LinuxOpsMonitor.Changed += Refresh;
        LinuxOpsMonitor.Finished += OnFinished;
        ServerContext.Changed += Refresh;
        LinuxOpsMonitor.Start();
        Refresh();
    }

    /// <summary>Opens the bar on a task (e.g. right after starting one), or the latest one on a computer.</summary>
    /// <param name="starting">A task was just started on <paramref name="hostId"/>: switch to it when it appears.</param>
    public void Show(string? opId = null, string? hostId = null, bool starting = false)
    {
        _toggle.IsChecked = true;
        if (starting) { _pendingHost = hostId ?? ""; _pendingSince = DateTimeOffset.Now.AddSeconds(-5); }
        opId ??= hostId != null ? LinuxOpsMonitor.LatestFor(hostId)?.Id : null;
        if (opId != null)
        {
            _dismissed.Remove(opId);
            _pinned.Add(opId);
            if (LinuxOpsMonitor.Ops.FirstOrDefault(o => o.Id == opId) is { } op) SelectSection(op.Category == ServerSection ? ServerSection : ComputerSection);
            _detail.Show(opId);
        }
        else if (starting) SelectSection(ComputerSection);
        Refresh();
    }

    string? _pendingHost;
    DateTimeOffset _pendingSince;

    void SelectSection(string section)
    {
        _section = section;
        _rendering = true;
        try { (section == ServerSection ? _serverTab : _computerTab).IsChecked = true; }
        finally { _rendering = false; }
    }

    void Open(bool open)
    {
        _drawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) LinuxOpsMonitor.Kick();
    }

    bool Visible(LinuxOperationView o)
    {
        if (o.IsRunning || _pinned.Contains(o.Id)) return true;
        if (_dismissed.Contains(o.Id)) return false;
        var age = DateTimeOffset.Now - (o.Finished ?? o.Started);
        return o.State == LinuxOperationState.Succeeded ? age < KeepSucceeded : age < KeepFailed;
    }

    static string SectionOf(LinuxOperationView o) => o.Category == ServerSection ? ServerSection : ComputerSection;

    /// <summary>Windows computers whose agents report they're installing or updating something right now.</summary>
    static List<ClientView> BusyAgents() =>
        ServerContext.Snapshot?.Clients.Where(c => c.Online && c.Record.Busy && !c.IsServer).OrderBy(c => c.Name).ToList() ?? new();

    void Refresh()
    {
        var ops = LinuxOpsMonitor.Ops;
        var agents = BusyAgents();
        var shown = ops.Where(Visible).ToList();
        var runningServer = ops.Count(o => o.IsRunning && SectionOf(o) == ServerSection);
        var runningComputers = ops.Count(o => o.IsRunning && SectionOf(o) == ComputerSection) + agents.Count;
        var running = runningServer + runningComputers;
        var visibleServer = shown.Count(o => SectionOf(o) == ServerSection);
        var visibleComputers = shown.Count(o => SectionOf(o) == ComputerSection) + agents.Count;

        _toggleText.Text = running > 0 ? $"▲ Tasks · {running} running" : visibleServer + visibleComputers > 0 ? $"▲ Tasks ({visibleServer + visibleComputers})" : "▲ Tasks";
        if (running > 0) { if (_toggleSpin.Content == null) _toggleSpin.Content = new Spinner(12); }
        else _toggleSpin.Content = null;
        _serverTab.Content = SectionLabel("Software Centre", runningServer, visibleServer);
        _computerTab.Content = SectionLabel("Computers", runningComputers, visibleComputers);
        // Clearing only makes sense when nothing's running (so a running task can't be hidden by accident).
        _clear.Visibility = running == 0 && shown.Any(o => !o.IsRunning) ? Visibility.Visible : Visibility.Collapsed;

        // A task just started: follow it (and its section) when it appears.
        if (_pendingHost != null)
        {
            var started = ops.Where(o => o.Started >= _pendingSince && (_pendingHost.Length == 0 || o.HostId == _pendingHost)).OrderByDescending(o => o.Started).FirstOrDefault();
            if (started != null)
            {
                _pinned.Add(started.Id);
                SelectSection(SectionOf(started));
                _detail.Show(started.Id);
                _pendingHost = null;
            }
            else if (DateTimeOffset.Now - _pendingSince > TimeSpan.FromMinutes(1)) _pendingHost = null;
        }

        var rows = new List<Row>();
        if (_section == ComputerSection) rows.AddRange(agents.Select(a => new Row(null, a)));
        rows.AddRange(shown.Where(o => SectionOf(o) == _section).OrderByDescending(o => o.IsRunning).ThenByDescending(o => o.Started).Take(150).Select(o => new Row(o, null)));

        _rendering = true;
        try
        {
            var items = rows.Select(Item).ToList();
            _list.ItemsSource = items;
            _emptyText.Text = _section == ServerSection
                ? "Software Centre isn't doing anything in the background right now. Catalogue and cache refreshes, repository syncs, vulnerability scans and compliance assessments show here while they run."
                : "No computer is doing anything right now. Linux tasks and Windows agents installing or updating software show here while they run.";
            _emptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_detail.OpId != null && !shown.Any(o => o.Id == _detail.OpId) && !_pinned.Contains(_detail.OpId)) _detail.Show(null);
            if (_detail.OpId == null && _selectedAgent == null && rows.FirstOrDefault() is { } first)
            {
                if (first.Op != null) _detail.Show(first.Op.Id);
                else if (first.Agent != null) { _selectedAgent = first.Agent.Id; ShowAgent(first.Agent); }
            }
            if (_selectedAgent != null && agents.FirstOrDefault(a => a.Id == _selectedAgent) is { } sel) ShowAgent(sel);
            else if (_selectedAgent != null) { _selectedAgent = null; _detail.Show(null); }
            _list.SelectedItem = items.FirstOrDefault(r => r.Tag is LinuxOperationView o ? o.Id == _detail.OpId : r.Tag is ClientView c && c.Id == _selectedAgent);
        }
        finally { _rendering = false; }
    }

    static object SectionLabel(string name, int running, int visible)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        if (running > 0) p.Children.Add(new Spinner(11) { Margin = new Thickness(0, 0, 5, 0) });
        p.Children.Add(new TextBlock { Text = visible > 0 ? $"{name} ({visible})" : name, VerticalAlignment = VerticalAlignment.Center });
        return p;
    }

    void ShowAgent(ClientView c) =>
        _detail.ShowMessage($"{c.Name} (Windows)\n\n{c.Record.Activity ?? "Installing or updating software"}\n\n" +
                            "Windows agents do the work themselves and report what they're doing at each check-in; the results appear on the Computers page and in the Activity log.");

    FrameworkElement Item(Row row)
    {
        if (row.Agent is { } a)
        {
            var ap = new DockPanel { Margin = new Thickness(2, 4, 2, 4), Tag = a };
            var spin = new Spinner(13) { Margin = new Thickness(0, 2, 8, 0), VerticalAlignment = VerticalAlignment.Top, Width = 14 };
            DockPanel.SetDock(spin, Dock.Left);
            ap.Children.Add(spin);
            var badge = new TextBlock { Text = "Windows", FontSize = 11, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 2, 0, 0) };
            badge.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            DockPanel.SetDock(badge, Dock.Right);
            ap.Children.Add(badge);
            var at = new StackPanel();
            at.Children.Add(new TextBlock { Text = a.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var act = new TextBlock { Text = a.Record.Activity ?? "Installing or updating software", TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11.5 };
            act.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            at.Children.Add(act);
            ap.Children.Add(at);
            return ap;
        }

        var o = row.Op!;
        var panel = new DockPanel { Margin = new Thickness(2, 4, 2, 4), Tag = o };
        var icon = o.IsRunning ? (FrameworkElement)new Spinner(13) : new TextBlock
        {
            Text = o.State switch { LinuxOperationState.Succeeded => "✓", LinuxOperationState.Failed => "✗", _ => "■" },
            FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Top, Width = 14,
        };
        if (icon is TextBlock tb)
            tb.SetResourceReference(TextBlock.ForegroundProperty, o.State switch { LinuxOperationState.Succeeded => "SuccessBrush", LinuxOperationState.Failed => "DangerBrush", _ => "WarningBrush" });
        icon.Margin = new Thickness(0, 2, 8, 0);
        DockPanel.SetDock(icon, Dock.Left);
        panel.Children.Add(icon);
        var time = new TextBlock { Text = o.IsRunning ? LinuxOperations.Elapsed(o) : $"{o.Started:ddd HH:mm}", FontSize = 11, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 2, 0, 0) };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        DockPanel.SetDock(time, Dock.Right);
        panel.Children.Add(time);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = SectionOf(o) == ServerSection ? o.Title : $"{o.HostName}: {o.Title}", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var done = o.Stages.Count(s => s.State is TaskStageState.Done or TaskStageState.Skipped);
        var detail = new TextBlock
        {
            Text = o.IsRunning ? (o.Stages.Count > 1 ? $"{o.Step} · stage {Math.Min(done + 1, o.Stages.Count)} of {o.Stages.Count}" : o.Step) : o.Result ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11.5,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        text.Children.Add(detail);
        panel.Children.Add(text);
        return panel;
    }

    void OnFinished(LinuxOperationView op)
    {
        Refresh();
        if (SectionOf(op) == ServerSection)
        {
            if (op.State == LinuxOperationState.Failed)
                MainWindow.Current?.ShowBanner("danger", $"{op.Title} failed — {op.Result}", "Show details", () => { MainWindow.Current?.HideBanner(); Show(op.Id); });
            return;
        }
        if (op.RestartNeeded && op.State != LinuxOperationState.Running)
            MainWindow.Current?.ShowBanner("warning", $"{op.HostName} needs a restart to finish installing updates. {op.Result}", "Restart now", async () =>
            {
                MainWindow.Current?.HideBanner();
                if (!Ui.Confirm("Restart", $"Restart {op.HostName} in 1 minute? Signed-in users are told in their terminal.", "Restart", danger: true)) return;
                if (await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = "restart", HostIds = new() { op.HostId } })))
                {
                    LinuxOpsMonitor.Kick();
                    Show(hostId: op.HostId);
                }
            });
        else if (op.State == LinuxOperationState.Failed)
            MainWindow.Current?.ShowBanner("danger", $"{op.HostName}: {op.Title} failed — {op.Result}", "Show details", () => { MainWindow.Current?.HideBanner(); Show(op.Id); });
    }
}

/// <summary>Lets the Tasks bar open the Activity log on its task history.</summary>
public static class ActivityPageTasks
{
    public static bool Requested { get; set; }
}
