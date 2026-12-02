using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Hosting;

/// <summary>
/// System-tray icon for managed clients ("--tray", started for every user via HKLM\...\Run).
/// Shows agent status, opens Software Centre in client mode, and notifies when requests are approved.
/// </summary>
public static class TrayApp
{
    public static int Run()
    {
        // Global per-session mutex: the services use it to see that this user's tray is running.
        using var mutex = new Mutex(true, TrayLauncher.MutexName(Process.GetCurrentProcess().SessionId), out var first);
        if (!first) return 0;
        RetireOldTray();

        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var brand = Branding.Current;

        using var tray = new NotifyIcon { Icon = TrayIcon(), Text = Trim(brand.ShortName), Visible = true };
        var menu = new ContextMenuStrip();
        var title = new ToolStripMenuItem(brand.ProductName) { Enabled = false, Font = new Font(SystemFonts.MenuFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
        var status = new ToolStripMenuItem("Checking agent…") { Enabled = false };
        menu.Items.Add(title);
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open Software Centre", null, (_, _) => Launch());
        menu.Items.Add("Check in with server now", null, async (_, _) =>
        {
            await AgentPipe.SendAsync(new PipeRequest { Type = "checkin" });
            tray.ShowBalloonTip(3000, brand.ShortName, "Checking in with the management server…", ToolTipIcon.Info);
        });
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Launch();
        tray.BalloonTipClicked += (_, _) => Launch();

        ClientStatus? lastStatus = null;
        bool? lastReachable = null;
        var knownDesired = new HashSet<string>();
        var initialised = false;
        var missingServiceChecks = 0;

        async Task PollAsync()
        {
            var serverRole = ServiceControl.IsInstalled(AppPaths.ServerServiceName);
            var resp = await AgentPipe.StatusAsync();
            var s = resp?.Status;
            if (s == null && serverRole)
            {
                var running = ServiceControl.Query(AppPaths.ServerServiceName) == ServiceState.Running;
                status.Text = running ? "Management server running" : "Management server service stopped";
                tray.Text = Trim($"{brand.ShortName}: {status.Text}");
                return;
            }
            if (s == null)
            {
                status.Text = "Agent service not running";
                tray.Text = Trim($"{brand.ShortName}: agent not running");
                if (!ServiceControl.IsInstalled(AppPaths.AgentServiceName) && !serverRole && ++missingServiceChecks >= 2)
                {
                    tray.Visible = false;
                    System.Windows.Forms.Application.Exit();
                }
                return;
            }
            missingServiceChecks = 0;

            var text = s.Status switch
            {
                ClientStatus.Approved when !s.ServerReachable => "Cannot reach the management server",
                ClientStatus.Approved when s.Busy => $"Installing: {s.CurrentActivity}",
                ClientStatus.Approved => $"Managed by {s.ServerName ?? "your organisation"}",
                ClientStatus.Pending => "Waiting for administrator approval",
                ClientStatus.Rejected => "Rejected by administrator",
                _ => s.LastError ?? "Connecting…",
            };
            status.Text = string.IsNullOrEmpty(s.AgentCode) ? text : $"{text} ({s.AgentCode})";
            tray.Text = Trim($"{brand.ShortName}: {text}");

            if (initialised)
            {
                if (lastStatus == ClientStatus.Pending && s.Status == ClientStatus.Approved)
                    tray.ShowBalloonTip(5000, brand.ShortName, "This computer has been approved. Software assigned by your organisation will now be installed.", ToolTipIcon.Info);
                if (lastReachable == true && !s.ServerReachable)
                    tray.ShowBalloonTip(5000, brand.ShortName, "The management server cannot be reached. Your requests will be sent when it is back.", ToolTipIcon.Warning);

                foreach (var d in s.Desired.Where(d => !knownDesired.Contains(d.Key)))
                {
                    if (s.Requests.Any(r => r.Item.Key == d.Key && r.Decision == SelfServiceDecision.PendingReview))
                        tray.ShowBalloonTip(5000, brand.ShortName, $"Your request for {d.DisplayName} was approved and is being installed.", ToolTipIcon.Info);
                }
            }
            knownDesired = s.Desired.Select(d => d.Key).ToHashSet();
            lastStatus = s.Status;
            lastReachable = s.ServerReachable;
            initialised = true;
        }

        // Windows 11 puts new tray icons in the overflow (^) area; promote ours to sit by the clock (once, respecting later user choice).
        var promote = new System.Windows.Forms.Timer { Interval = 5000 };
        var promoteTries = 0;
        promote.Tick += (_, _) => { if (PromoteIcon() || ++promoteTries >= 6) promote.Stop(); };
        promote.Start();

        var timer = new System.Windows.Forms.Timer { Interval = 30000 };
        timer.Tick += async (_, _) => { try { await PollAsync(); } catch { } };
        timer.Start();

        // Prompts from the agent (close apps for an update, restart): checked every few seconds.
        PromptForm? promptForm = null;
        var promptTimer = new System.Windows.Forms.Timer { Interval = 4000 };
        promptTimer.Tick += async (_, _) =>
        {
            try
            {
                var p = (await AgentPipe.StatusAsync())?.Status?.Prompt;
                if (promptForm != null && (p == null || p.Id != promptForm.PromptId))
                {
                    promptForm.CloseQuietly();
                    promptForm = null;
                }
                if (p != null && promptForm == null)
                {
                    promptForm = new PromptForm(p, tray.Icon);
                    promptForm.FormClosed += (_, _) => promptForm = null;
                    promptForm.Show();
                    promptForm.Activate();
                }
            }
            catch { }
        };
        promptTimer.Start();

        // Follow branding changes (set on the server, or received from it by the agent) without restarting.
        var stamp = Branding.Stamp();
        var brandingTimer = new System.Windows.Forms.Timer { Interval = 10000 };
        brandingTimer.Tick += (_, _) =>
        {
            var now = Branding.Stamp();
            if (now == stamp) return;
            stamp = now;
            Branding.Reload();
            var old = tray.Icon;
            tray.Icon = TrayIcon();
            if (old != null && !ReferenceEquals(old, SystemIcons.Application)) old.Dispose();
        };
        brandingTimer.Start();
        _ = PollAsync();

        System.Windows.Forms.Application.Run();
        timer.Stop();
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    /// <summary>The branded app icon (icon.png in ProgramData) or the built-in one.</summary>
    static Icon TrayIcon()
    {
        try
        {
            if (Branding.Current.ResolvedIconPath is { } png)
            {
                using var src = new Bitmap(png);
                var size = SystemInformation.SmallIconSize.Width <= 16 ? 32 : 64;
                using var bmp = new Bitmap(size, size);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, 0, 0, size, size);
                }
                var h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return icon;
            }
        }
        catch { }
        try { return Icon.ExtractAssociatedIcon(AppPaths.ExePath) ?? SystemIcons.Application; }
        catch { return SystemIcons.Application; }
    }

    /// <summary>Sets HKCU\Control Panel\NotifyIconSettings\*\IsPromoted=1 for our icon if the user hasn't chosen otherwise.</summary>
    static bool PromoteIcon()
    {
        try
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true);
            if (root == null) return true; // Windows 10: icons are shown by the clock unless the user hides them
            var found = false;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name, true);
                if (k?.GetValue("ExecutablePath") is not string path || !path.EndsWith(@"\" + AppPaths.ExeName, StringComparison.OrdinalIgnoreCase)) continue;
                found = true;
                if (k.GetValue("IsPromoted") == null) k.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
            return found;
        }
        catch { return true; }
    }

    /// <summary>Version 1.0.0 trays used a session-local mutex; close one left running from before an update.</summary>
    static void RetireOldTray()
    {
        try
        {
            if (!Mutex.TryOpenExisting("Local\\SoftwareCentreTray", out var old)) return;
            old.Dispose();
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName("SoftwareCentre"))
            {
                if (p.Id == me.Id || p.SessionId != me.SessionId || p.MainWindowHandle != IntPtr.Zero) continue;
                if (DateTime.Now - p.StartTime < TimeSpan.FromSeconds(30)) continue; // not a helper that just started
                try { p.Kill(); } catch { }
            }
        }
        catch { }
    }

    static string Trim(string s) => s.Length > 63 ? s[..60] + "…" : s;

    /// <summary>Server: open the full console. Agent-only workstation: open the limited "managed by" window.</summary>
    static void Launch()
    {
        var args = ServiceControl.IsInstalled(AppPaths.ServerServiceName) ? "" : "--managed";
        try { Process.Start(new ProcessStartInfo(AppPaths.ExePath, args) { UseShellExecute = true }); }
        catch (Exception ex) { AuditLog.Error("Tray", $"Could not open Software Centre: {ex.Message}"); }
    }
}

/// <summary>
/// Update / restart question from the agent, shown to the signed-in user on top of other windows. "Later" is hidden on
/// the final prompt, which counts down to the deadline instead.
/// </summary>
sealed class PromptForm : Form
{
    public string PromptId { get; }
    readonly UserPrompt _p;
    bool _answered;
    readonly Label _countdown = new() { AutoSize = true, ForeColor = Color.FromArgb(196, 43, 28), Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };

    public PromptForm(UserPrompt p, Icon? icon)
    {
        _p = p;
        PromptId = p.Id;
        Text = Branding.Product;
        if (icon != null) Icon = icon;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ControlBox = !p.Final;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
        Width = 520;
        Padding = new Padding(18);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, MaximumSize = new Size(480, 0) };
        layout.Controls.Add(new Label { Text = p.Title, AutoSize = true, MaximumSize = new Size(470, 0), Font = new Font(Font.FontFamily, Font.Size + 3, FontStyle.Bold), Margin = new Padding(0, 0, 0, 10) });
        layout.Controls.Add(new Label { Text = p.Message, AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 0, 0, 8) });
        if (p.Apps.Count > 0)
            layout.Controls.Add(new Label { Text = "Open now: " + string.Join(", ", p.Apps), AutoSize = true, MaximumSize = new Size(470, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 8) });
        if (p.Deadline != null) layout.Controls.Add(_countdown);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Width = 470, Margin = new Padding(0, 12, 0, 0) };
        var now = new Button { Text = p.NowLabel, AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
        now.Click += async (_, _) => await AnswerAsync("now");
        buttons.Controls.Add(now);
        AcceptButton = now;
        if (!p.Final)
        {
            var later = new Button { Text = p.LaterLabel, AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
            later.Click += async (_, _) => await AnswerAsync("later");
            buttons.Controls.Add(later);
            CancelButton = later;
        }
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        _tick.Tick += (_, _) => UpdateCountdown();
        if (p.Deadline != null) { UpdateCountdown(); _tick.Start(); }
        FormClosing += async (_, e) =>
        {
            if (_p.Final && !_answered && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            _tick.Stop();
            if (!_answered && !_p.Final) { _answered = true; await SendAsync("later"); }
        };
    }

    void UpdateCountdown()
    {
        if (_p.Deadline == null) return;
        var left = _p.Deadline.Value - DateTimeOffset.Now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        _countdown.Text = $"Time left: {(int)left.TotalMinutes}:{left.Seconds:00}";
    }

    async Task AnswerAsync(string answer)
    {
        _answered = true;
        await SendAsync(answer);
        Close();
    }

    Task SendAsync(string answer) => AgentPipe.SendAsync(new PipeRequest { Type = "prompt", PromptId = _p.Id, Answer = answer });

    /// <summary>Closes without answering (the agent withdrew or replaced the prompt).</summary>
    public void CloseQuietly()
    {
        _answered = true;
        _tick.Stop();
        Close();
    }
}
