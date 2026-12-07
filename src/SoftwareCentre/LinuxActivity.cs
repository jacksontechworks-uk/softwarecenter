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
/// Live terminal for a Linux task: the commands the server runs and their output, with the task's state and a Stop
/// button. Follows the latest task on a computer (<see cref="HostId"/>) or one task (<see cref="OpId"/>).
/// </summary>
public sealed class LinuxConsoleView : Border
{
    readonly TextBox _text;
    readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _state = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    readonly ContentControl _spin = new() { Margin = new Thickness(0, 0, 8, 0), Focusable = false };
    readonly Button _stop = new() { Content = "Stop", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0) };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    string? _currentOp;
    int _next;
    bool _fetching;

    /// <summary>Follow the latest task on this computer.</summary>
    public string? HostId { get; set; }
    /// <summary>Show this task (takes precedence over <see cref="HostId"/>).</summary>
    public string? OpId { get; set; }

    public LinuxConsoleView()
    {
        CornerRadius = new CornerRadius(8);
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x14, 0x18));
        Padding = new Thickness(0);
        _title.Foreground = _state.Foreground = Brushes.Gainsboro;
        _stop.SetResourceReference(StyleProperty, "DangerButton");
        _stop.Click += async (_, _) => { if (Current is { IsRunning: true } op) await LinuxOpsMonitor.StopAsync(op); };
        var copy = new Button { Content = "Copy", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0) };
        copy.Click += (_, _) => { try { Clipboard.SetText(_text?.Text ?? ""); } catch { } };

        var header = new DockPanel { Margin = new Thickness(12, 8, 8, 8) };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(_state);
        right.Children.Add(copy);
        right.Children.Add(_stop);
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        header.Children.Add(_spin);
        header.Children.Add(_title);

        _text = new TextBox
        {
            IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent, Foreground = new SolidColorBrush(Color.FromRgb(0xD8, 0xDE, 0xE6)), BorderThickness = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 0, 10, 10), CaretBrush = Brushes.Gainsboro,
        };
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(_text);
        Child = dock;

        _timer.Tick += async (_, _) => await TickAsync();
        IsVisibleChanged += (_, _) => { if (IsVisible) { _timer.Start(); _ = TickAsync(); } else _timer.Stop(); };
        Unloaded += (_, _) => _timer.Stop();
        Render(null);
    }

    LinuxOperationView? Current =>
        OpId != null ? LinuxOpsMonitor.Ops.FirstOrDefault(o => o.Id == OpId) : HostId != null ? LinuxOpsMonitor.LatestFor(HostId) : null;

    /// <summary>Start following again (after the host or task changes).</summary>
    public void Reset()
    {
        _currentOp = null;
        _next = 0;
        _text.Clear();
        _ = TickAsync();
    }

    void Render(LinuxOperationView? op)
    {
        _title.Text = op == null ? "Terminal — nothing has run on this computer recently" : $"{op.HostName}: {op.Title}";
        _state.Text = op == null ? "" : op.IsRunning ? op.Step : $"{LinuxOpsMonitor.StateText(op)} {op.Finished:HH:mm}";
        _state.Foreground = op?.State switch
        {
            LinuxOperationState.Failed => Brushes.IndianRed,
            LinuxOperationState.Stopped => Brushes.Orange,
            LinuxOperationState.Succeeded => Brushes.LightGreen,
            _ => Brushes.Gainsboro,
        };
        _stop.Visibility = op is { IsRunning: true } ? Visibility.Visible : Visibility.Collapsed;
        if (op is { IsRunning: true }) { if (_spin.Content == null) _spin.Content = new Spinner(); }
        else _spin.Content = null;
    }

    async Task TickAsync()
    {
        if (_fetching || !IsVisible) return;
        var op = Current;
        Render(op);
        if (op == null) return;
        if (op.Id != _currentOp)
        {
            _currentOp = op.Id;
            _next = 0;
            _text.Clear();
        }
        if (_next >= op.LineCount && !op.IsRunning) return;
        _fetching = true;
        try
        {
            using var client = AdminClient.TryCreate();
            if (client == null) return;
            var output = await client.LinuxOpOutputAsync(op.Id, _next);
            if (op.Id != _currentOp) return;
            if (output.Lines.Count > 0)
            {
                var atEnd = _text.VerticalOffset + _text.ViewportHeight >= _text.ExtentHeight - 4;
                _text.AppendText(string.Join("\n", output.Lines) + "\n");
                if (_text.Text.Length > 400_000) _text.Text = _text.Text[^300_000..];
                if (atEnd || _next == 0) _text.ScrollToEnd();
            }
            _next = output.Next;
            if (output.Operation != null) Render(output.Operation);
        }
        catch { }
        finally { _fetching = false; }
    }
}

/// <summary>
/// The pull-up task bar at the bottom of the console: what's running on Linux computers (with a spinner and Stop),
/// recent results, and a terminal. Alerts when a computer needs a restart after updates.
/// </summary>
public sealed class ActivityBar
{
    readonly Border _drawer;
    readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    readonly LinuxConsoleView _console = new();
    readonly ToggleButton _toggle = new() { Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(12, 0, 0, 0), ToolTip = "Show running and recent tasks on Linux computers" };
    readonly CheckBox _showTerminal = new() { Content = "Show terminal", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
    readonly StackPanel _toggleContent = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _toggleText = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    readonly ContentControl _toggleSpin = new() { Focusable = false, Margin = new Thickness(0, 0, 6, 0) };
    readonly Grid _body = new();

    public ActivityBar(Panel buttonHost, Decorator drawerHost)
    {
        _toggleContent.Children.Add(_toggleSpin);
        _toggleContent.Children.Add(_toggleText);
        _toggle.Content = _toggleContent;
        _toggle.Checked += (_, _) => Open(true);
        _toggle.Unchecked += (_, _) => Open(false);
        buttonHost.Children.Add(_toggle);

        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is FrameworkElement { Tag: LinuxOperationView op } && op.Id != _console.OpId) { _console.OpId = op.Id; _console.Reset(); }
        };
        _showTerminal.Click += (_, _) => Layout();

        var left = new DockPanel { Margin = new Thickness(0, 0, 12, 0) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var close = new Button { Content = "Hide ▾", Padding = new Thickness(8, 2, 8, 2) };
        close.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        close.Click += (_, _) => _toggle.IsChecked = false;
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(new TextBlock { Text = "Linux tasks", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(_showTerminal, Dock.Bottom);
        left.Children.Add(head);
        left.Children.Add(_showTerminal);
        left.Children.Add(_list);

        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_console, 1);
        _body.Children.Add(left);
        _body.Children.Add(_console);

        _drawer = new Border { Height = 300, Padding = new Thickness(0, 4, 0, 10), Child = _body, Visibility = Visibility.Collapsed };
        drawerHost.Child = _drawer;

        LinuxOpsMonitor.Changed += Refresh;
        LinuxOpsMonitor.Finished += OnFinished;
        LinuxOpsMonitor.Start();
        Refresh();
    }

    /// <summary>Opens the drawer on a task (e.g. right after starting one).</summary>
    public void Show(string? opId = null)
    {
        _toggle.IsChecked = true;
        if (opId != null) { _console.OpId = opId; _console.Reset(); }
    }

    void Open(bool open)
    {
        _drawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) LinuxOpsMonitor.Kick();
        Layout();
    }

    void Layout()
    {
        var terminal = _showTerminal.IsChecked == true;
        _console.Visibility = terminal ? Visibility.Visible : Visibility.Collapsed;
        _body.ColumnDefinitions[0].Width = terminal ? new GridLength(340) : new GridLength(1, GridUnitType.Star);
    }

    void Refresh()
    {
        var ops = LinuxOpsMonitor.Ops;
        var running = ops.Count(o => o.IsRunning);
        _toggle.Visibility = ops.Count > 0 || _toggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _toggleText.Text = running > 0 ? $"▲ {running} task(s) running" : $"▲ Tasks ({ops.Count})";
        if (running > 0) { if (_toggleSpin.Content == null) _toggleSpin.Content = new Spinner(12); }
        else _toggleSpin.Content = null;

        var selected = _console.OpId;
        var rows = ops.OrderByDescending(o => o.IsRunning).ThenByDescending(o => o.Started).Take(60).Select(o => (object)Item(o)).ToList();
        _list.ItemsSource = rows;
        var sel = rows.OfType<FrameworkElement>().FirstOrDefault(r => (r.Tag as LinuxOperationView)?.Id == selected);
        if (sel != null) _list.SelectedItem = sel;
        if (_console.OpId == null && ops.FirstOrDefault() is { } first) { _console.OpId = first.Id; _console.Reset(); }
    }

    FrameworkElement Item(LinuxOperationView o)
    {
        var panel = new DockPanel { Margin = new Thickness(2, 4, 2, 4), Tag = o, Cursor = Cursors.Hand };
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
        if (o.IsRunning)
        {
            var stop = new Button { Content = "Stop", Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            stop.SetResourceReference(FrameworkElement.StyleProperty, "DangerButton");
            stop.Click += async (_, e) => { e.Handled = true; await LinuxOpsMonitor.StopAsync(o); };
            DockPanel.SetDock(stop, Dock.Right);
            panel.Children.Add(stop);
        }
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = $"{o.HostName}: {o.Title}", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var detail = new TextBlock { Text = o.IsRunning ? $"{o.Step} · started {o.Started:HH:mm:ss}" : $"{o.Result} · {o.Finished:HH:mm}", TextWrapping = TextWrapping.Wrap, FontSize = 11.5 };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        text.Children.Add(detail);
        panel.Children.Add(text);
        return panel;
    }

    void OnFinished(LinuxOperationView op)
    {
        Refresh();
        if (op.RestartNeeded && op.State != LinuxOperationState.Running)
            MainWindow.Current?.ShowBanner("warning", $"{op.HostName} needs a restart to finish installing updates. {op.Result}", "Restart now", async () =>
            {
                MainWindow.Current?.HideBanner();
                if (!Ui.Confirm("Restart", $"Restart {op.HostName} in 1 minute? Signed-in users are told in their terminal.", "Restart", danger: true)) return;
                if (await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = "restart", HostIds = new() { op.HostId } })))
                    LinuxOpsMonitor.Kick();
            });
        else if (op.State == LinuxOperationState.Failed)
            MainWindow.Current?.ShowBanner("danger", $"{op.HostName}: {op.Title} failed — {op.Result}", "Show output", () => { MainWindow.Current?.HideBanner(); Show(op.Id); });
    }
}
