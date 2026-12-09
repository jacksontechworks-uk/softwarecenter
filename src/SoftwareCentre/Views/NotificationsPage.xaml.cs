using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Views;

/// <summary>The server's notification feed (the same events that can be sent by email and ntfy).</summary>
public partial class NotificationsPage : UserControl
{
    public sealed record Row(NotificationItem N)
    {
        public DateTimeOffset At => N.At;
        public string Level => N.Severity.ToString();
        public string Tone => N.Severity switch { NotifySeverity.Error => "danger", NotifySeverity.Warning => "warning", _ => "info" };
        public string Dot => N.Read ? "" : "●";
        public string Title => N.Title;
        public string Body => N.Body;
        public string Computer => N.Computer ?? "";
        public string SentTo => N.SentTo ?? "";
        Core.Agent.Diagnosis? D => N.Cause != null && Enum.TryParse<Core.Agent.ProblemCode>(N.Cause, out var c) ? Core.Agent.Troubleshooter.Describe(c) : null;
        public string CauseText => D?.Title ?? "";
        Core.Agent.FixAction FixAction => Enum.TryParse<Core.Agent.FixAction>(N.Fix, out var f) ? f : Core.Agent.FixAction.None;
        public bool CanFix => N.ClientId != null && FixAction is not (Core.Agent.FixAction.None or Core.Agent.FixAction.Retry or Core.Agent.FixAction.RestartComputer);
        public bool CanRetry => N.ClientId != null && N.PackageId != null;
        public string FixLabel => "Fix it: " + Core.Agent.Troubleshooter.FixText(FixAction);
        public Visibility FixVisibility => CanFix ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ActionsVisibility => CanFix || CanRetry ? Visibility.Visible : Visibility.Collapsed;
        public Core.Agent.FixAction Fix => FixAction;
    }

    static Row? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as Row;

    async void FixIt_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { N.ClientId: { } id } row) await TroubleshootUi.FixAsync(new List<string> { id }, row.Fix);
    }

    async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await TroubleshootUi.RetryAsync(row.N);
    }

    void Troubleshoot_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { N.ClientId: { } id }) TroubleshootUi.Open(id);
    }

    public NotificationsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { ServerContext.Changed += OnChanged; Show(); };
        Unloaded += (_, _) => ServerContext.Changed -= OnChanged;
    }

    void OnChanged() => Dispatcher.BeginInvoke(Show);

    void Show()
    {
        var feed = ServerContext.Snapshot?.NotificationFeed ?? new();
        IEnumerable<NotificationItem> items = feed;
        items = Filter.SelectedIndex switch
        {
            1 => items.Where(n => !n.Read),
            2 => items.Where(n => n.Severity != NotifySeverity.Info),
            3 => items.Where(n => n.Event is NotifyEvent.LinuxUpdates or NotifyEvent.LinuxRestartNeeded or NotifyEvent.LinuxUnreachable),
            _ => items,
        };
        Table.ItemsSource = items.OrderByDescending(n => n.At).Select(n => new Row(n)).ToList();
        var unread = feed.Count(n => !n.Read);
        Summary.Text = $"{feed.Count} notification(s), {unread} unread. Email and ntfy are set up in Settings → Notifications.";
    }

    void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) Show(); }

    async void MarkRead_Click(object sender, RoutedEventArgs e)
    {
        if (await ServerContext.RunAsync(c => c.MarkNotificationsReadAsync())) await ServerContext.RefreshAsync();
    }

    async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Clear notifications", "Remove every notification from the list? Emails and ntfy messages already sent aren't affected.", "Clear", danger: true)) return;
        if (await ServerContext.RunAsync(c => c.ClearNotificationsAsync())) await ServerContext.RefreshAsync();
    }

    void Settings_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.Navigate("settings");
}
