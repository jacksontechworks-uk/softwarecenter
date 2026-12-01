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
        using var mutex = new Mutex(true, $"Local\\SoftwareCentreTray", out var first);
        if (!first) return 0;

        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var brand = Branding.Current;

        Icon icon;
        try { icon = Icon.ExtractAssociatedIcon(AppPaths.ExePath) ?? SystemIcons.Application; }
        catch { icon = SystemIcons.Application; }

        using var tray = new NotifyIcon { Icon = icon, Text = Trim(brand.ShortName), Visible = true };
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
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Hide until next sign-in", null, (_, _) => { tray.Visible = false; System.Windows.Forms.Application.Exit(); });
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

        var timer = new System.Windows.Forms.Timer { Interval = 30000 };
        timer.Tick += async (_, _) => { try { await PollAsync(); } catch { } };
        timer.Start();
        _ = PollAsync();

        System.Windows.Forms.Application.Run();
        timer.Stop();
        return 0;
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
