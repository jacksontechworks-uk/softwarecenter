using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>Linux policies and Linux computers (managed over SSH by the server).</summary>
public partial class PoliciesPage
{
    public sealed class LinuxHostRow
    {
        public LinuxHost H { get; set; } = new();
        public string Id => H.Id;
        public string Name => H.Name;
        public string Os => H.Os.PrettyName.Length > 0 ? H.Os.PrettyName : "not checked yet";
        public string UpdatesText => H.LastCheck == null ? "—" : H.Updates.Count == 0 ? "up to date" : $"{H.Updates.Count} ({H.Updates.Count(u => u.Security)} security)";
        public string RestartText => H.RebootRequired ? "needed" : H.RestartScheduledFor > DateTimeOffset.Now ? $"at {H.RestartScheduledFor:HH:mm}" : "—";
        public string Status { get; set; } = "";
    }

    static string? LinuxBusy(string hostId) => LinuxOpsMonitor.Running.FirstOrDefault(o => o.HostId == hostId)?.Step;

    static string LinuxStatus(LinuxHost h) =>
        LinuxBusy(h.Id) is { } busy ? busy + "…"
        : h.IdentityMismatch ? "SSH host key changed — not connecting"
        : h.LastError != null ? h.LastError
        : h.LastCheck == null ? "Waiting for first check"
        : $"Checked {Ui.Relative(h.LastCheck)}";

    /// <summary>Fresh Linux results from the server while there are unsaved policy edits (placements are kept).</summary>
    void RefreshLinuxData()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        _linux = s.LinuxHosts.ToList();
        foreach (var h in _linux) _placements.TryAdd(h.Id, h.PolicyNodeId);
        RefreshLinuxPanels();
    }

    void RefreshLinuxPanels()
    {
        if (LinuxHostPanel.Visibility == Visibility.Visible && SelectedHostId is { } id) ShowLinuxHost(id);
        else if (LinuxPolicyPanel.Visibility == Visibility.Visible && SelectedLinuxPolicy is { } n) ShowLinuxPolicyHosts(n);
    }

    /// <summary>Live status while tasks run (every couple of seconds); doesn't disturb grid selections.</summary>
    void UpdateLinuxLive()
    {
        if (LinuxHostPanel.Visibility == Visibility.Visible && SelectedHostId is { } id && CurrentHost(id) is { } h) ShowHostStatus(h);
        else if (LinuxPolicyPanel.Visibility == Visibility.Visible && LxHosts.ItemsSource is List<LinuxHostRow> rows)
        {
            foreach (var r in rows) r.Status = LinuxStatus(r.H);
            try { LxHosts.Items.Refresh(); } catch (InvalidOperationException) { }
        }
    }

    // ------------------------------------------------------------------ Linux policy editor

    void ShowLinuxPolicy(PolicyNode node)
    {
        LinuxPolicyPanel.Visibility = Visibility.Visible;
        PlaceUpdateSettings(LxSettingsHost);
        LxPathText.Text = $"{(string.IsNullOrEmpty(node.Code) ? "New" : node.Code)}   ·   {Path(node.Id)}";
        LxNameError.Visibility = Visibility.Collapsed;
        LxEnabled.IsChecked = node.Enabled;
        LxDisabledBanner.Visibility = node.Enabled ? Visibility.Collapsed : Visibility.Visible;
        LxName.Text = node.Name;
        LxDesc.Text = node.Description ?? "";
        var above = node.ParentId == null ? null : PolicyTree.NearestPolicyAbove(_nodes, node);
        LxInherit.Visibility = above != null && Node(above)?.IsLinux == true ? Visibility.Visible : Visibility.Collapsed;
        LxInherit.Content = $"Also install the packages of the policy above (\"{Node(above)?.Name}\")";
        LxInherit.IsChecked = node.InheritParent;

        var auth = new List<NodeLine> { new(null, "Each computer's own sign-in") };
        auth.AddRange(SignInDialogs.Linux.Select(p => new NodeLine(p.Id, SignInDialogs.Describe(p))));
        LxAuthCombo.ItemsSource = auth;
        LxAuthCombo.SelectedItem = auth.FirstOrDefault(a => a.Id == node.Linux.AuthProfileId) ?? auth[0];
        var checks = new[] { 1, 2, 4, 6, 12, 24 }.Select(h => new NodeLine(h.ToString(), h == 1 ? "1 hour" : $"{h} hours")).ToList();
        LxCheckCombo.ItemsSource = checks;
        LxCheckCombo.SelectedItem = checks.FirstOrDefault(c => c.Id == node.Linux.CheckEveryHours.ToString()) ?? checks[3];
        LxScopeCombo.ItemsSource = new List<NodeLine>
        {
            new("0", "All updates (operating system and packages)"),
            new("1", "Security updates only"),
        };
        LxScopeCombo.SelectedIndex = (int)node.Linux.Scope;
        LxTerminal.IsChecked = node.Linux.NotifyTerminal;
        var cacheOn = ServerContext.Snapshot?.Linux.PackageCacheEnabled == true;
        LxCache.IsChecked = node.Linux.UsePackageCache;
        LxCache.IsEnabled = cacheOn || node.Linux.UsePackageCache;
        LxCache.ToolTip = cacheOn ? "apt sources over plain HTTP download through the server and are cached for every computer (packages stay signature-checked by apt)."
                                  : "Turn on the Linux package cache in Settings → Linux computers first.";

        LxPackages.ItemsSource = node.Items.ToList();

        var modes = new List<NodeLine>
        {
            new("0", "Automatic — install updates on the schedule below"),
            new("1", "Manual — install updates only when you approve them"),
        };
        UpdateModeCombo.ItemsSource = modes;
        UpdateModeCombo.SelectedIndex = (int)node.UpdateMode;
        ShowSchedule(node);

        ShowLinuxPolicyHosts(node);
        var sc = node.Schedule;
        LxAutoInfo.Text = node.UpdateMode == PolicyUpdateMode.Manual
            ? "Manual mode: updates are found at every check and wait for you to approve them. Nothing is installed by itself."
            : "Automatic updates don't use cron or anything on the computers: the Software Centre server runs them over SSH, " +
              (sc.Timing == UpdateTiming.Immediately ? $"as soon as a check (every {node.Linux.CheckEveryHours} h) finds updates." : "once in each maintenance window above, when updates are waiting.") +
              " The server has to be running. Results appear in each computer's history, the task bar and the Activity log.";
    }

    void ShowLinuxPolicyHosts(PolicyNode node)
    {
        var selected = LxHosts.SelectedItems.OfType<LinuxHostRow>().Select(r => r.Id).ToHashSet();
        var hosts = _linux.Where(h => PolicyTree.PolicyChain(_nodes, _placements.GetValueOrDefault(h.Id)).Contains(node.Id)).OrderBy(h => h.Name)
            .Select(h => new LinuxHostRow { H = h, Status = LinuxStatus(h) }).ToList();
        LxHosts.ItemsSource = hosts;
        foreach (var r in hosts.Where(r => selected.Contains(r.Id))) LxHosts.SelectedItems.Add(r);
        LxHostsHeader.Text = $"Computers in this policy ({hosts.Count}) · {hosts.Count(h => h.H.Updates.Count > 0)} need updates";
    }

    async void LxAuthNew_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n) return;
        var id = await SignInDialogs.NewLinuxAsync(Window.GetWindow(this), $"{n.Name} sign-in");
        if (id == null) return;
        n.Linux.AuthProfileId = id;
        MarkChanged();
        ShowEditor(Selected);
        ShowApplied("✓ Sign-in created — click Apply to use it for this policy");
    }

    async void LxAuthEdit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n) return;
        if (SignInDialogs.Linux.FirstOrDefault(p => p.Id == n.Linux.AuthProfileId) is not { } p) { Ui.Info("No sign-in", "Choose a sign-in for the policy, or click New… to create one."); return; }
        if (await SignInDialogs.EditAsync(Window.GetWindow(this), p, p.Type) != null) ShowEditor(Selected);
    }

    async void LxTestAuto_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n) return;
        if (_changes > 0) { Ui.Info("Apply changes first", "Apply your changes so the test uses this policy's current settings."); return; }
        var ids = SelectedOrAllHosts();
        if (ids.Count == 0) { Ui.Info("No computers", "Add a computer to this policy first."); return; }
        var sc = n.Schedule;
        var restart = sc.Reboot == RebootBehaviour.Never ? "never restarts" : sc.Reboot == RebootBehaviour.Always ? "restarts after updates" : "restarts only if an update needs it";
        if (!Ui.Confirm("Test automatic updates", $"Run the automatic update on {ids.Count} computer(s) now, outside the schedule: check, install {(n.Linux.Scope == LinuxUpdateScope.SecurityOnly ? "security" : "all")} updates, and apply the restart setting (this policy {restart}).\n\nYou can watch it in the terminal and stop it from the task bar.", "Run now")) return;
        await LinuxActionAsync("test-auto", ids);
    }

    static string TypeLabel(CredentialType t) => SignInDialogs.TypeLabel(t);

    PolicyNode? SelectedLinuxPolicy => SelectedNode is { IsLinux: true } n ? n : null;

    void LxName_TextChanged(object sender, TextChangedEventArgs e) => SetName(LxName.Text);
    void LxDesc_TextChanged(object sender, TextChangedEventArgs e) => SetDesc(LxDesc.Text);

    void LxEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is { } n) SetEnabled(n, LxEnabled.IsChecked == true);
    }

    void LxInherit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n) return;
        n.InheritParent = LxInherit.IsChecked == true;
        MarkChanged();
        BuildTree();
    }

    void LxSetting_Changed(object sender, SelectionChangedEventArgs e) => ReadLinuxSettings();
    void LxSettingCheck_Click(object sender, RoutedEventArgs e) => ReadLinuxSettings();

    void ReadLinuxSettings()
    {
        if (_loadingEditor || SelectedLinuxPolicy is not { } n) return;
        n.Linux.AuthProfileId = (LxAuthCombo.SelectedItem as NodeLine)?.Id;
        if (LxCheckCombo.SelectedItem is NodeLine { Id: { } h } && int.TryParse(h, out var hours)) n.Linux.CheckEveryHours = hours;
        if (LxScopeCombo.SelectedIndex >= 0) n.Linux.Scope = (LinuxUpdateScope)LxScopeCombo.SelectedIndex;
        n.Linux.NotifyTerminal = LxTerminal.IsChecked == true;
        n.Linux.UsePackageCache = LxCache.IsChecked == true;
        MarkChanged();
    }

    void LxPackages_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (!_loadingEditor) Dispatcher.BeginInvoke(() =>
        {
            if (SelectedLinuxPolicy is { } n) foreach (var i in n.Items) if (string.IsNullOrWhiteSpace(i.RpmName)) i.RpmName = null;
            MarkChanged();
        });
    }

    void LxAddPackage_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n) return;
        var families = _linux.Where(h => PolicyTree.PolicyChain(_nodes, _placements.GetValueOrDefault(h.Id)).Contains(n.Id))
            .Select(h => LinuxPackageSearch.FamilyOf(h.Os.Family)).Where(f => f != null).Select(f => f!.Value).Distinct().ToList();
        var picker = new LinuxPackagePicker(Window.GetWindow(this), $"Add a package to \"{n.Name}\"", families.Count > 0 ? families : null);
        if (picker.ShowDialog() != true || picker.Result is not { } item) return;
        if (n.Items.Any(i => i.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase))) { Ui.Info("Already there", $"{item.Id} is already in this policy."); return; }
        n.Items.Add(item);
        MarkChanged();
        BuildTree();
        ShowApplied($"✓ {item.Id} added — click Apply; it's installed at each computer's next check (or use Install now on a computer)");
    }

    /// <summary>Double-click a package to check its name again and change it.</summary>
    void LxPackages_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n || LxPackages.SelectedItem is not SoftwareItem item) return;
        if (e.OriginalSource is DependencyObject d && FindParent<DataGridCell>(d) is { Column.IsReadOnly: false }) return;   // editing a cell
        var picker = new LinuxPackagePicker(Window.GetWindow(this), $"Check \"{item.Id}\"") { Query = item.Id };
        if (picker.ShowDialog() != true || picker.Result is not { } r) return;
        item.Id = r.Id;
        item.RpmName = r.RpmName;
        item.Name = r.Name;
        MarkChanged();
        BuildTree();
    }

    static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T) d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        return d as T;
    }

    void LxRemovePackage_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLinuxPolicy is not { } n) return;
        var sel = LxPackages.SelectedItems.OfType<SoftwareItem>().ToList();
        if (sel.Count == 0) { Ui.Info("Nothing selected", "Select the packages to remove."); return; }
        if (!Ui.Confirm("Remove packages", $"Remove {string.Join(", ", sel.Select(i => i.Id))} from \"{n.Name}\"? When you apply, they are uninstalled from this policy's computers at their next check.", "Remove", danger: true)) return;
        foreach (var i in sel) n.Items.Remove(i);
        MarkChanged();
        BuildTree();
    }

    List<string> SelectedOrAllHosts()
    {
        var sel = LxHosts.SelectedItems.OfType<LinuxHostRow>().Select(r => r.Id).ToList();
        return sel.Count > 0 ? sel : (LxHosts.ItemsSource as List<LinuxHostRow> ?? new()).Select(r => r.Id).ToList();
    }

    async void LxCheck_Click(object sender, RoutedEventArgs e) => await LinuxActionAsync("check", SelectedOrAllHosts());

    async void LxUpdate_Click(object sender, RoutedEventArgs e)
    {
        var ids = SelectedOrAllHosts();
        var hosts = _linux.Where(h => ids.Contains(h.Id)).ToList();
        var total = hosts.Sum(h => h.Updates.Count);
        if (!Ui.Confirm("Install updates", $"Install {total} update(s) on {hosts.Count} computer(s) now?\n\n{string.Join("\n", hosts.Take(12).Select(h => $"• {h.Name}: {h.Updates.Count} update(s)"))}\n\nHeld packages are skipped; the policy's restart setting applies afterwards.", "Install")) return;
        await LinuxActionAsync("update", ids);
    }

    async void LxRestart_Click(object sender, RoutedEventArgs e)
    {
        var ids = LxHosts.SelectedItems.OfType<LinuxHostRow>().Select(r => r.Id).ToList();
        if (ids.Count == 0) { Ui.Info("Nothing selected", "Select the computers to restart."); return; }
        if (!Ui.Confirm("Restart", $"Restart {ids.Count} computer(s) in 1 minute? Signed-in users are told in their terminal.", "Restart", danger: true)) return;
        await LinuxActionAsync("restart", ids);
    }

    void LxAddHere_Click(object sender, RoutedEventArgs e) { if (SelectedLinuxPolicy is { } n) _ = AddLinuxAsync(n.Id); }

    void LxHosts_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LxHosts.SelectedItem is LinuxHostRow r) Select(r.Id);
    }

    async Task LinuxActionAsync(string action, List<string> ids, List<string>? packages = null)
    {
        if (ids.Count == 0) { Ui.Info("No computers", "There are no computers to do that on."); return; }
        if (!await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = action, HostIds = ids, Packages = packages ?? new() }))) return;
        ShowApplied(action switch
        {
            "update" => $"✓ Installing updates on {ids.Count} computer(s)",
            "install" => $"✓ Installing {string.Join(", ", packages ?? new())}",
            "restart" => $"✓ Restarting {ids.Count} computer(s) in 1 minute",
            "test-auto" => $"✓ Running the automatic update on {ids.Count} computer(s)",
            _ => $"✓ Checking {ids.Count} computer(s)",
        });
        LinuxOpsMonitor.Kick();
        // Show the progress: the terminal beside a computer, or the task bar for several.
        if (LinuxHostPanel.Visibility == Visibility.Visible && ids.Count == 1 && ids[0] == SelectedHostId)
        {
            if (LhShowTerminal.IsChecked != true) { LhShowTerminal.IsChecked = _terminalPref = true; ApplyTerminalVisibility(); }
            LhConsole.Reset();
        }
        else MainWindow.Current?.Activity?.Show();
    }

    // ------------------------------------------------------------------ Linux computer

    LinuxHost? CurrentHost(string id) => _linux.FirstOrDefault(h => h.Id == id);

    public sealed class LinuxPkgRow
    {
        public string Name { get; init; } = "";
        public string? Version { get; init; }
        public string? Update { get; init; }
        public string VersionText => Version == null ? "not installed" : Update != null ? $"{Version}  →  {Update} available" : Version;
        public string ActionText => Version == null ? "Install now" : Update != null ? "Update now" : "";
        public Visibility ActionVisibility => ActionText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static bool _terminalPref;

    void ShowLinuxHost(string id)
    {
        if (CurrentHost(id) is not { } h) return;
        LinuxHostPanel.Visibility = Visibility.Visible;
        var policy = PolicyTree.GoverningLinuxPolicy(_nodes, _placements.GetValueOrDefault(h.Id));
        var profiles = ServerContext.Snapshot?.CredentialProfiles ?? new();
        var profileId = policy?.Linux.AuthProfileId ?? h.AuthProfileId;
        var profile = profiles.FirstOrDefault(p => p.Id == profileId);
        LhName.Text = h.Name;
        LhInfo.Text =
            $"{h.Code} · {h.Address}:{h.Port} · {(h.Os.PrettyName.Length > 0 ? h.Os.PrettyName : "OS not read yet")}{(h.Os.Kernel.Length > 0 ? $" (kernel {h.Os.Kernel})" : "")}\n" +
            $"Policy: {Path(_placements.GetValueOrDefault(h.Id))}{(policy == null ? " (no Linux policy: checked only)" : "")}\n" +
            $"Sign-in: {(profile == null ? "none set" : $"{profile.Name} ({TypeLabel(profile.Type)}, user {profile.Username}){(policy?.Linux.AuthProfileId != null ? " — from the policy" : " — this computer's own")}")}\n" +
            $"SSH host key: {h.HostKeyAlgorithm} SHA256:{h.HostKeySha256} ({(h.HostKeyVerifiedByIpa ? "verified by FreeIPA" : "confirmed when added")})\n" +
            $"Last check: {(h.LastCheck == null ? "never" : Ui.Relative(h.LastCheck))} · added by {h.AddedBy} {Ui.Relative(h.AddedAt)}";
        ShowHostStatus(h);
        var selectedUpdates = LhUpdates.SelectedItems.OfType<LinuxUpdate>().Select(u => u.Name).ToHashSet();
        var updates = h.Updates.OrderByDescending(u => u.Security).ThenBy(u => u.Name).ToList();
        LhUpdates.ItemsSource = updates;
        foreach (var u in updates.Where(u => selectedUpdates.Contains(u.Name))) LhUpdates.SelectedItems.Add(u);
        LhUpdatesHeader.Text = $"Updates waiting ({h.Updates.Count})";
        var names = PolicyTree.EffectiveItems(_nodes, _placements.GetValueOrDefault(h.Id), linux: true)
            .Select(e => LinuxOps.NameFor(h.Os.Family, e.Item.Id, e.Item.RpmName)).Distinct().ToList();
        LhPackages.ItemsSource = names.Select(n => new LinuxPkgRow
        {
            Name = n,
            Version = h.Packages.FirstOrDefault(p => p.Name == n)?.Version,
            Update = h.Updates.FirstOrDefault(u => u.Name == n)?.Available,
        }).ToList();
        LhHistory.ItemsSource = h.History.Take(100).ToList();
        if (LhConsole.HostId != h.Id)
        {
            LhConsole.HostId = h.Id;
            LhConsole.OpId = null;
            LhConsole.Reset();
        }
        LhShowTerminal.IsChecked = _terminalPref;
        ApplyTerminalVisibility();
    }

    /// <summary>The status box: what's running now (spinner, Stop) or the state and the last task's result.</summary>
    void ShowHostStatus(LinuxHost h)
    {
        var op = LinuxOpsMonitor.LatestFor(h.Id);
        var running = op is { IsRunning: true };
        var tone = running ? "Accent" : h.IdentityMismatch || h.LastError != null ? "Danger" : h.Updates.Count > 0 || h.RebootRequired ? "Warning" : h.LastCheck == null ? "Neutral" : "Success";
        LhStatusBorder.SetResourceReference(Border.BackgroundProperty, tone + "SoftBrush");
        if (running)
        {
            LhStatus.Text = $"{op!.Step}…  (started {op.Started:HH:mm:ss}, {op.Trigger})";
            if (LhSpin.Content == null) LhSpin.Content = new Spinner(15);
        }
        else
        {
            LhSpin.Content = null;
            LhStatus.Text = h.LastError != null ? LinuxStatus(h)
                : $"{LinuxStatus(h)}. {(h.Updates.Count == 0 ? "Up to date." : $"{h.Updates.Count} update(s) waiting, {h.Updates.Count(u => u.Security)} security.")}" +
                  (h.RebootRequired ? "  ⚠ A restart is needed to finish installing updates." : "") +
                  (h.RestartScheduledFor > DateTimeOffset.Now ? $"  Restart scheduled for {h.RestartScheduledFor:HH:mm}." : "");
        }
        LhLastTask.Text = op == null ? "" : running ? "" : $"Last task: {op.Title} — {LinuxOpsMonitor.StateText(op).ToLowerInvariant()} at {op.Finished:HH:mm}: {op.Result}";
        LhLastTask.Visibility = LhLastTask.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LhStopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        LhOutputButton.Visibility = op != null ? Visibility.Visible : Visibility.Collapsed;
    }

    void ApplyTerminalVisibility()
    {
        var on = LhShowTerminal.IsChecked == true;
        LhConsole.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        LhTermColumn.Width = on ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    void LhShowTerminal_Click(object sender, RoutedEventArgs e)
    {
        _terminalPref = LhShowTerminal.IsChecked == true;
        ApplyTerminalVisibility();
    }

    void LhOutput_Click(object sender, RoutedEventArgs e)
    {
        LhShowTerminal.IsChecked = _terminalPref = true;
        ApplyTerminalVisibility();
        LhConsole.Reset();
    }

    async void LhStop_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is { } id && LinuxOpsMonitor.LatestFor(id) is { IsRunning: true } op) await LinuxOpsMonitor.StopAsync(op);
    }

    async void LhRefresh_Click(object sender, RoutedEventArgs e)
    {
        await ServerContext.RefreshAsync();
        LinuxOpsMonitor.Kick();
        if (_changes > 0) RefreshLinuxData();
        else LoadFromServer();
        if (SelectedHostId is { } id) ShowLinuxHost(id);
    }

    async void LhPackageAction_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is not { } id || (sender as FrameworkElement)?.Tag is not string name) return;
        var row = (LhPackages.ItemsSource as List<LinuxPkgRow>)?.FirstOrDefault(r => r.Name == name);
        if (row?.Version != null && row.Update != null) await LinuxActionAsync("update", new() { id }, new() { name });
        else await LinuxActionAsync("install", new() { id }, new() { name });
    }

    async void LhInstallOther_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is not { } id || CurrentHost(id) is not { } h) return;
        var family = LinuxPackageSearch.FamilyOf(h.Os.Family);
        var picker = new LinuxPackagePicker(Window.GetWindow(this), $"Install a package on {h.Name}", family != null ? new[] { family.Value } : null, forInstall: true);
        if (picker.ShowDialog() != true || picker.Result is not { } item) return;
        await LinuxActionAsync("install", new() { id }, new() { item.Id });
    }

    string? SelectedHostId => Selected is { Kind: TreeKind.LinuxComputer } vm ? vm.Id : null;

    async void LhCheck_Click(object sender, RoutedEventArgs e) { if (SelectedHostId is { } id) await LinuxActionAsync("check", new() { id }); }

    async void LhUpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is not { } id || CurrentHost(id) is not { } h) return;
        if (!Ui.Confirm("Install updates", $"Install {(h.Updates.Count == 0 ? "any available" : h.Updates.Count.ToString())} update(s) on {h.Name} now? The policy's restart setting applies afterwards.", "Install")) return;
        await LinuxActionAsync("update", new() { id });
    }

    async void LhUpdateSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is not { } id) return;
        var packages = LhUpdates.SelectedItems.OfType<LinuxUpdate>().Select(u => u.Name).ToList();
        if (packages.Count == 0) { Ui.Info("Nothing selected", "Select the updates to install."); return; }
        await LinuxActionAsync("update", new() { id }, packages);
    }

    async void LhRestart_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is not { } id || CurrentHost(id) is not { } h) return;
        if (!Ui.Confirm("Restart", $"Restart {h.Name} in 1 minute? Signed-in users are told in their terminal.", "Restart", danger: true)) return;
        await LinuxActionAsync("restart", new() { id });
    }

    async void LhSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHostId is not { } id || CurrentHost(id) is not { } h) return;
        var policy = PolicyTree.GoverningLinuxPolicy(_nodes, _placements.GetValueOrDefault(h.Id));
        var options = SignInDialogs.Linux.Select(p => (SignInDialogs.Describe(p), (string?)p.Id)).Prepend(("None", (string?)null)).Append(("New sign-in for this computer…", "__new__")).ToList();
        var form = new FormDialog(Window.GetWindow(this), $"Sign-in for {h.Name}",
                policy?.Linux.AuthProfileId != null
                    ? $"Its policy \"{policy.Name}\" sets a sign-in for all its computers, which is used instead. Choose \"Each computer's own sign-in\" on the policy to use this one."
                    : "This computer's own sign-in (its policy doesn't set one for all computers).", "Save")
            .Choice("p", "Sign-in", options, h.AuthProfileId);
        if (!form.ShowForm()) return;
        var chosen = form.V<string>("p");
        if (chosen == "__new__")
        {
            chosen = await SignInDialogs.NewLinuxAsync(Window.GetWindow(this), $"{h.Name} sign-in");
            if (chosen == null) return;
        }
        if (await ServerContext.RunAsync(c => c.EditLinuxHostAsync(new LinuxHostInput { Id = id, Name = h.Name, AuthProfileId = chosen })))
            await ServerContext.RefreshAsync();
    }

    async void LhRemove_Click(object sender, RoutedEventArgs e) { if (SelectedHostId is { } id) await RemoveLinuxAsync(id); }

    async Task RemoveLinuxAsync(string id)
    {
        if (CurrentHost(id) is not { } h) return;
        if (!Ui.Confirm("Remove Linux computer", $"Stop managing {h.Name} ({h.Address})? Nothing is changed or uninstalled on the computer.", "Remove", danger: true)) return;
        if (await ServerContext.RunAsync(c => c.RemoveLinuxHostAsync(id)))
        {
            _selectedId = null;
            await ServerContext.RefreshAsync();
            if (_changes == 0) LoadFromServer();
        }
    }

    // ------------------------------------------------------------------ adding Linux computers

    void AddLinux_Click(object sender, RoutedEventArgs e) => _ = AddLinuxAsync(SelectedNode is { } n && (n.IsLinux || n.IsFolder) ? n.Id : null);

    List<(string, string?)> LinuxPlacements() =>
        _nodes.Where(n => n.IsLinux || n.IsFolder).Select(n => ($"{Path(n.Id)}  ({(n.IsLinux ? "Linux policy" : "folder")})", (string?)n.Id))
            .OrderBy(x => x.Item1).Prepend(("Unassigned", (string?)null)).ToList();

    async Task AddLinuxAsync(string? nodeId)
    {
        if (_changes > 0) { Ui.Info("Apply changes first", "Apply (or discard) your policy changes before adding computers."); return; }
        await AddComputerFlow.AddLinuxAsync(Window.GetWindow(this), nodeId);
        if (_changes == 0) LoadFromServer();
    }

    static Task<string?> ProbeAndAddAsync(LinuxHostInput input, bool interactive) => AddComputerFlow.ProbeAndAddAsync(input, interactive);

    // ------------------------------------------------------------------ Windows policy: agent install account

    void FillWinDeploy(PolicyNode node)
    {
        var list = new List<NodeLine> { new(null, "None — ask when adding a computer") };
        list.AddRange(SignInDialogs.Windows.Select(p => new NodeLine(p.Id, SignInDialogs.Describe(p))));
        WinDeployCombo.ItemsSource = list;
        WinDeployCombo.SelectedItem = list.FirstOrDefault(l => l.Id == node.DeployProfileId) ?? list[0];
    }

    void WinDeploy_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingEditor || SelectedNode is not { IsPolicy: true, IsLinux: false } n) return;
        var id = (WinDeployCombo.SelectedItem as NodeLine)?.Id;
        if (id == n.DeployProfileId) return;
        n.DeployProfileId = id;
        MarkChanged();
    }

    async void WinDeployNew_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true, IsLinux: false } n) return;
        var id = await SignInDialogs.NewWindowsAsync(Window.GetWindow(this), $"{n.Name} install account");
        if (id == null) return;
        n.DeployProfileId = id;
        MarkChanged();
        _loadingEditor = true;
        try { FillWinDeploy(n); } finally { _loadingEditor = false; }
        ShowApplied("✓ Account saved — click Apply to use it for this policy");
    }

    async void WinDeployEdit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { IsPolicy: true, IsLinux: false } n) return;
        if (SignInDialogs.Windows.FirstOrDefault(p => p.Id == n.DeployProfileId) is not { } p) { Ui.Info("No account", "Choose an account, or click New… to add one."); return; }
        if (await SignInDialogs.EditAsync(Window.GetWindow(this), p, CredentialType.Windows) != null)
        {
            _loadingEditor = true;
            try { FillWinDeploy(n); } finally { _loadingEditor = false; }
        }
    }

    async void ImportIpa_Click(object sender, RoutedEventArgs e)
    {
        var ipaProfiles = (ServerContext.Snapshot?.CredentialProfiles ?? new()).Where(p => p.Type == CredentialType.FreeIpa).ToList();
        if (ipaProfiles.Count == 0) { Ui.Info("No FreeIPA sign-in", "Create a FreeIPA sign-in on a Linux policy first (policy → Connection → Sign-in → New… → FreeIPA)."); return; }
        if (_changes > 0) { Ui.Info("Apply changes first", "Apply (or discard) your policy changes before adding computers."); return; }
        var pick = new FormDialog(Window.GetWindow(this), "Import from FreeIPA", "Lists the hosts in the sign-in's host group (or all hosts).", "List hosts")
            .Choice("p", "FreeIPA sign-in", ipaProfiles.Select(p => ($"{p.Name} ({p.IpaUrl}{(p.IpaHostGroup != null ? $", group {p.IpaHostGroup}" : "")})", p.Id)), ipaProfiles[0].Id);
        if (!pick.ShowForm()) return;
        var profileId = pick.V<string>("p")!;
        var hosts = await ServerContext.GetAsync(c => c.IpaHostsAsync(profileId));
        if (hosts == null) return;
        var available = hosts.Where(h => !h.AlreadyAdded).ToList();
        if (available.Count == 0) { Ui.Info("Nothing to import", hosts.Count == 0 ? "FreeIPA returned no hosts." : "Every host listed is already added."); return; }
        var form = new FormDialog(Window.GetWindow(this), "Import from FreeIPA",
                "Each computer's SSH host key is checked against the one FreeIPA has on record; computers without a key in IPA are skipped (add those one at a time to confirm their key).", "Import")
            .MultiCheck("hosts", "Hosts", available.Select(h => ($"{h.Fqdn}{(h.SshKeyFingerprints.Count == 0 ? "   (no SSH key in IPA)" : "")}", h.Fqdn, false)), maxHeight: 320)
            .Choice("node", "Place in", LinuxPlacements(), SelectedNode is { } n && (n.IsLinux || n.IsFolder) ? n.Id : null);
        if (!form.ShowForm()) return;
        var chosen = form.L("hosts");
        if (chosen.Count == 0) return;
        var results = new List<string>();
        await MainWindow.Current!.Busy(async () =>
        {
            foreach (var fqdn in chosen)
            {
                var error = await ProbeAndAddAsync(new LinuxHostInput { Address = fqdn, Name = fqdn.Split('.')[0], AuthProfileId = profileId, PolicyNodeId = form.V<string>("node") }, interactive: false);
                results.Add(error == null ? $"✓ {fqdn}" : $"✗ {fqdn}: {error}");
            }
            return true;
        });
        Ui.Info("FreeIPA import", string.Join("\n", results));
        await ServerContext.RefreshAsync();
        if (_changes == 0) LoadFromServer();
    }
}
