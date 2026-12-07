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
        public LinuxHost H { get; init; } = new();
        public string Id => H.Id;
        public string Name => H.Name;
        public string Os => H.Os.PrettyName.Length > 0 ? H.Os.PrettyName : "not checked yet";
        public string UpdatesText => H.LastCheck == null ? "—" : H.Updates.Count == 0 ? "up to date" : $"{H.Updates.Count} ({H.Updates.Count(u => u.Security)} security)";
        public string RestartText => H.RebootRequired ? "needed" : H.RestartScheduledFor > DateTimeOffset.Now ? $"at {H.RestartScheduledFor:HH:mm}" : "—";
        public string Status { get; init; } = "";
    }

    string LinuxStatus(LinuxHost h) =>
        _linuxActivity.GetValueOrDefault(h.Id) is { } busy ? busy + "…"
        : h.IdentityMismatch ? "SSH host key changed — not connecting"
        : h.LastError != null ? h.LastError
        : h.LastCheck == null ? "Waiting for first check"
        : $"Checked {Ui.Relative(h.LastCheck)}";

    async Task RefreshLinuxActivityAsync()
    {
        using var client = AdminClient.TryCreate();
        if (client == null) return;
        try { _linuxActivity = await client.LinuxActivityAsync(); } catch { }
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

        var profiles = ServerContext.Snapshot?.CredentialProfiles ?? new();
        var auth = new List<NodeLine> { new(null, "Each computer's own sign-in") };
        auth.AddRange(profiles.Select(p => new NodeLine(p.Id, $"{p.Name}   ({TypeLabel(p.Type)}, user {p.Username})")));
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

        var hosts = _linux.Where(h => PolicyTree.PolicyChain(_nodes, _placements.GetValueOrDefault(h.Id)).Contains(node.Id)).OrderBy(h => h.Name)
            .Select(h => new LinuxHostRow { H = h, Status = LinuxStatus(h) }).ToList();
        LxHosts.ItemsSource = hosts;
        LxHostsHeader.Text = $"Computers in this policy ({hosts.Count}) · {hosts.Count(h => h.H.Updates.Count > 0)} need updates";
    }

    static string TypeLabel(CredentialType t) => t switch { CredentialType.FreeIpa => "FreeIPA", CredentialType.Password => "password", _ => "SSH key" };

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
        var form = new FormDialog(Window.GetWindow(this), "Add packages",
                "Packages are installed on every computer in this policy and kept up to date. Use the distribution's package names; add several separated by spaces or commas.", "Add")
            .Text("names", "Package name(s) (apt / Debian, Ubuntu)", "", "e.g. htop curl git nginx", required: true)
            .Text("rpm", "Name on RPM systems, if different (single package only)", "", "e.g. vim-enhanced for vim on Rocky / Alma / RHEL. Leave empty when it's the same.")
            .Text("display", "Display name (optional, single package only)", "");
        form.Validate(f =>
        {
            var bad = Split(f.S("names")).Where(x => !LinuxOps.IsSafePackageName(x)).ToList();
            return bad.Count > 0 ? $"Not a valid package name: {string.Join(", ", bad)}" : null;
        });
        if (!form.ShowForm()) return;
        var names = Split(form.S("names"));
        foreach (var name in names.Where(x => n.Items.All(i => !i.Id.Equals(x, StringComparison.OrdinalIgnoreCase))))
            n.Items.Add(new SoftwareItem
            {
                Source = PackageSource.Linux, Id = name,
                Name = names.Count == 1 && form.S("display").Length > 0 ? form.S("display") : name,
                RpmName = names.Count == 1 && form.S("rpm").Length > 0 ? form.S("rpm") : null,
            });
        MarkChanged();
        BuildTree();

        static List<string> Split(string s) => s.Split(new[] { ' ', ',', ';', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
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

    async Task LinuxActionAsync(string action, List<string> ids)
    {
        if (ids.Count == 0) { Ui.Info("No computers", "There are no computers to do that on."); return; }
        if (await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = action, HostIds = ids })))
        {
            ShowApplied(action switch
            {
                "update" => $"✓ Installing updates on {ids.Count} computer(s) — see their history",
                "restart" => $"✓ Restarting {ids.Count} computer(s) in 1 minute",
                _ => $"✓ Checking {ids.Count} computer(s)",
            });
            await Task.Delay(1500);
            await RefreshLinuxActivityAsync();
            await ServerContext.RefreshAsync();
        }
    }

    // ------------------------------------------------------------------ Linux computer

    LinuxHost? CurrentHost(string id) => _linux.FirstOrDefault(h => h.Id == id);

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
            $"Sign-in: {(profile == null ? "none set" : $"{profile.Name} ({TypeLabel(profile.Type)}, user {profile.Username}){(policy?.Linux.AuthProfileId != null ? " — from the policy" : "")}")}\n" +
            $"SSH host key: {h.HostKeyAlgorithm} SHA256:{h.HostKeySha256} ({(h.HostKeyVerifiedByIpa ? "verified by FreeIPA" : "confirmed when added")})\n" +
            $"Last check: {(h.LastCheck == null ? "never" : Ui.Relative(h.LastCheck))} · added by {h.AddedBy} {Ui.Relative(h.AddedAt)}";
        var status = LinuxStatus(h);
        var tone = h.IdentityMismatch || h.LastError != null ? "Danger" : h.Updates.Count > 0 || h.RebootRequired ? "Warning" : h.LastCheck == null ? "Neutral" : "Success";
        LhStatusBorder.SetResourceReference(Border.BackgroundProperty, tone == "Neutral" ? "NeutralSoftBrush" : tone + "SoftBrush");
        LhStatus.Text = h.LastError != null || _linuxActivity.ContainsKey(h.Id) ? status
            : $"{status}. {(h.Updates.Count == 0 ? "Up to date." : $"{h.Updates.Count} update(s) waiting, {h.Updates.Count(u => u.Security)} security.")}{(h.RebootRequired ? " A restart is needed to finish earlier updates." : "")}";
        LhUpdates.ItemsSource = h.Updates.OrderByDescending(u => u.Security).ThenBy(u => u.Name).ToList();
        LhUpdatesHeader.Text = $"Updates waiting ({h.Updates.Count})";
        var names = PolicyTree.EffectiveItems(_nodes, _placements.GetValueOrDefault(h.Id), linux: true)
            .Select(e => LinuxOps.NameFor(h.Os.Family, e.Item.Id, e.Item.RpmName)).ToList();
        LhPackages.ItemsSource = names.Select(n => h.Packages.FirstOrDefault(p => p.Name == n) ?? new LinuxPackageState { Name = n }).ToList();
        LhHistory.ItemsSource = h.History.Take(100).ToList();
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
        if (await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = "update", HostIds = new() { id }, Packages = packages })))
            ShowApplied($"✓ Installing {packages.Count} update(s)");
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
        var profiles = ServerContext.Snapshot?.CredentialProfiles ?? new();
        if (profiles.Count == 0) { Ui.Info("No sign-ins", "Create one under Settings → Linux computers first."); return; }
        var form = new FormDialog(Window.GetWindow(this), $"Sign-in for {h.Name}", "Used when the computer's policy doesn't set a sign-in for all its computers.", "Save")
            .Choice("p", "Sign-in", profiles.Select(p => ($"{p.Name} ({TypeLabel(p.Type)}, user {p.Username})", (string?)p.Id)).Prepend(("None", (string?)null)), h.AuthProfileId);
        if (!form.ShowForm()) return;
        if (await ServerContext.RunAsync(c => c.EditLinuxHostAsync(new LinuxHostInput { Id = id, Name = h.Name, AuthProfileId = form.V<string>("p") })))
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
        var profiles = ServerContext.Snapshot?.CredentialProfiles ?? new();
        if (profiles.Count == 0)
        {
            Ui.Info("Create a sign-in first", "Linux computers are managed over SSH. Create a sign-in (SSH key, password or FreeIPA) under Settings → Linux computers, then add the computer.");
            return;
        }
        if (_changes > 0) { Ui.Info("Apply changes first", "Apply (or discard) your policy changes before adding computers."); return; }
        var policyProfile = PolicyTree.GoverningLinuxPolicy(_nodes, nodeId)?.Linux.AuthProfileId;
        var form = new FormDialog(Window.GetWindow(this), "Add a Linux computer",
                "The server connects over SSH, shows you the computer's host key to confirm, and checks that it can get root access with sudo. Nothing is installed on the computer.", "Connect")
            .Text("address", "Address", "", "Host name, FQDN or IP address, e.g. web01.example.local", required: true)
            .Text("port", "SSH port", "22")
            .Text("name", "Name (optional)", "", "Shown in Software Centre; defaults to the host name.")
            .Choice("profile", "Sign-in", profiles.Select(p => ($"{p.Name} ({TypeLabel(p.Type)}, user {p.Username})", (string?)p.Id)), policyProfile ?? profiles[0].Id,
                policyProfile != null ? "The policy you're adding it to uses this sign-in for all its computers." : null)
            .Choice("node", "Place in", LinuxPlacements(), nodeId);
        form.Validate(f => int.TryParse(f.S("port"), out var p) && p is > 0 and < 65536 ? null : "Enter a valid SSH port.");
        if (!form.ShowForm()) return;
        var input = new LinuxHostInput
        {
            Address = form.S("address").Trim(), Port = int.Parse(form.S("port")), Name = form.S("name").Trim(),
            AuthProfileId = form.V<string>("profile"), PolicyNodeId = form.V<string>("node"),
        };
        await ProbeAndAddAsync(input, interactive: true);
    }

    async Task<string?> ProbeAndAddAsync(LinuxHostInput input, bool interactive)
    {
        var probe = await ServerContext.GetAsync(c => c.ProbeLinuxAsync(input));
        if (probe == null) return "No answer from the server.";
        if (!probe.Connected || probe.Error != null)
        {
            if (interactive) Ui.Error("Couldn't connect", $"{input.Address}: {probe.Error}");
            return probe.Error ?? "Couldn't connect.";
        }
        if (probe.HostKeyMismatch)
        {
            if (interactive) Ui.Error("Host key doesn't match FreeIPA", $"{input.Address} presented SSH host key SHA256:{probe.HostKeySha256}, which isn't the key FreeIPA has for it. Not adding it.");
            return "host key doesn't match FreeIPA";
        }
        if (interactive)
        {
            var key = $"{probe.HostKeyAlgorithm}  SHA256:{probe.HostKeySha256}";
            var msg = $"Connected to {input.Address}: {probe.Os?.PrettyName} ({probe.Os?.Family}).\n\n" +
                      (probe.HostKeyVerifiedByIpa
                          ? $"SSH host key {key} matches the one FreeIPA has on record."
                          : $"SSH host key:\n{key}\n\nCheck this matches the computer (on it, run: ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub). From now on Software Centre refuses to connect if the key changes.") +
                      $"\n\n{probe.SudoMessage}";
            if (!Ui.Confirm("Confirm the computer", msg, probe.SudoOk ? "Add computer" : "Add anyway")) return "cancelled";
        }
        else if (!probe.HostKeyVerifiedByIpa) return "host key not on record in FreeIPA (add it manually to confirm the key)";
        input.AcceptHostKeySha256 = probe.HostKeySha256;
        try
        {
            using var client = AdminClient.TryCreate() ?? throw new InvalidOperationException("Run Software Centre as administrator.");
            await client.AddLinuxHostAsync(input);
        }
        catch (Exception ex)
        {
            if (interactive) Ui.Error("Not added", ex.Message);
            return ex.Message;
        }
        if (interactive)
        {
            ShowApplied($"✓ {input.Address} added — first check running");
            await ServerContext.RefreshAsync();
            if (_changes == 0) LoadFromServer();
        }
        return null;
    }

    async void ImportIpa_Click(object sender, RoutedEventArgs e)
    {
        var ipaProfiles = (ServerContext.Snapshot?.CredentialProfiles ?? new()).Where(p => p.Type == CredentialType.FreeIpa).ToList();
        if (ipaProfiles.Count == 0) { Ui.Info("No FreeIPA sign-in", "Create a FreeIPA sign-in under Settings → Linux computers first."); return; }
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
