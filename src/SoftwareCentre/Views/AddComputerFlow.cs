using System.Windows;
using SoftwareCentre.Core.Deploy;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// Computers → Add computer (also used from Policies). Windows: install the agent remotely with an account from the
/// policy or entered for this computer, install it yourself, or pre-stage. Linux: connect over SSH with the policy's
/// sign-in or one for this computer. Either way the computer goes into an existing policy of its operating system, a
/// folder, or a new policy created for that operating system.
/// </summary>
public static class AddComputerFlow
{
    const string NewPolicy = "__new_policy__";

    static AdminSnapshot? Snap => ServerContext.Snapshot;
    static List<PolicyNode> Nodes => Snap?.Policies ?? new();

    /// <summary>Policies of this operating system, folders, Unassigned, and "New … policy".</summary>
    static List<(string, string?)> Placements(PolicyPlatform os)
    {
        var label = os == PolicyPlatform.Linux ? "Linux" : "Windows";
        var list = Nodes.Where(n => (n.IsPolicy && n.Platform == os) || n.IsFolder)
            .Select(n => ($"{ServerStore.PolicyPathOf(Nodes, n.Id)}  ({(n.IsPolicy ? $"{label} policy" : "folder")}{(n.IsPolicy && !n.Enabled ? ", disabled" : "")})", (string?)n.Id))
            .OrderBy(x => x.Item1).ToList();
        list.Insert(0, ($"➕  New {label} policy…", NewPolicy));
        list.Insert(1, ("Unassigned", null));
        return list;
    }

    static string? DefaultPlacement(PolicyPlatform os, string? preset)
    {
        if (preset != null && Nodes.FirstOrDefault(n => n.Id == preset) is { } n && (n.IsFolder || n.Platform == os)) return preset;
        return Nodes.Where(x => x.IsPolicy && x.Platform == os).Select(x => x.Id).FirstOrDefault() ?? NewPolicy;
    }

    /// <summary>Creates a policy for this OS (asks for the name and where it goes). Returns its id.</summary>
    public static async Task<string?> CreatePolicyAsync(Window? owner, PolicyPlatform os)
    {
        var label = os == PolicyPlatform.Linux ? "Linux" : "Windows";
        var folders = Nodes.Where(n => n.IsFolder).Select(n => (ServerStore.PolicyPathOf(Nodes, n.Id), (string?)n.Id)).OrderBy(x => x.Item1).Prepend(("Top level", (string?)null)).ToList();
        var form = new FormDialog(owner, $"New {label} policy",
                $"Creates a {label} policy for this computer. Add software (or packages) and update settings to it later in Policies.", "Create")
            .Text("name", "Name", "", os == PolicyPlatform.Linux ? "e.g. Web servers, Lab Linux" : "e.g. Finance, Art Room 1", required: true)
            .Choice("parent", "Create in", folders, (string?)null);
        form.Validate(f => Nodes.Any(n => n.ParentId == f.V<string>("parent") && n.Name.Equals(f.S("name").Trim(), StringComparison.OrdinalIgnoreCase)) ? "Something with that name is already there." : null);
        if (!form.ShowForm()) return null;
        var nodes = Nodes.Select(n => n.Clone()).ToList();
        var parent = form.V<string>("parent");
        var policy = new PolicyNode
        {
            Kind = PolicyNodeKind.Policy, Name = form.S("name").Trim(), ParentId = parent, Platform = os,
            Order = nodes.Count(n => n.ParentId == parent),
        };
        policy.Code = PolicyTree.NewCode(policy, nodes);
        nodes.Add(policy);
        if (!await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(new PolicyTreeUpdate { Nodes = nodes }))) return null;
        await ServerContext.RefreshAsync();
        return Nodes.FirstOrDefault(n => n.Id == policy.Id)?.Id ?? Nodes.FirstOrDefault(n => n.Name == policy.Name && n.ParentId == parent && n.IsPolicy)?.Id;
    }

    static async Task<(bool Ok, string? NodeId)> ResolvePlacementAsync(Window? owner, PolicyPlatform os, string? chosen)
    {
        if (chosen != NewPolicy) return (true, chosen);
        var id = await CreatePolicyAsync(owner, os);
        return (id != null, id);
    }

    // ------------------------------------------------------------------ Windows

    public static async Task AddWindowsAsync(Window? owner, string? presetNode = null)
    {
        if (Snap == null) { Ui.Error("Server unavailable", "The server snapshot could not be loaded."); return; }
        var form = new FormDialog(owner, "Add a Windows computer", "Windows computers are managed by the Software Centre agent.", "Next", 600)
            .Choice("how", "How", new[]
            {
                ("Install the agent remotely — by computer name or IP address, with an administrator account", "remote"),
                ("I'll install the agent myself — show the install command", "manual"),
                ("Pre-stage it by name / MAC — the agent is installed later", "prestage"),
            }, "remote")
            .Text("targets", "Computer name(s) or IP address(es)", "", "Separate several with commas, e.g. PC01, PC02, 10.0.0.25. Not needed for \"install it myself\".")
            .Choice("node", "Place in", Placements(PolicyPlatform.Windows), DefaultPlacement(PolicyPlatform.Windows, presetNode),
                "Existing Windows policies and folders, or create a new Windows policy.");
        form.Validate(f => f.V<string>("how") != "manual" && Split(f.S("targets")).Count == 0 ? "Enter the computer name or IP address." : null);
        if (!form.ShowForm()) return;
        var how = form.V<string>("how");
        var targets = Split(form.S("targets"));
        var (ok, node) = await ResolvePlacementAsync(owner, PolicyPlatform.Windows, form.V<string>("node"));
        if (!ok) return;

        switch (how)
        {
            case "manual":
                ShowManualInstall(owner, node);
                return;
            case "prestage":
                foreach (var t in targets)
                    await ServerContext.RunAsync(c => c.PreStageAsync(new PreStageRequest { Hostname = t.ToUpperInvariant(), PolicyNodeId = node }));
                Ui.Info("Pre-staged", $"{string.Join(", ", targets)} will join {(node == null ? "as unassigned" : $"\"{ServerStore.PolicyPathOf(Nodes, node)}\"")} when their agent is installed.");
                await ServerContext.RefreshAsync();
                return;
        }

        // Remote install: the policy's account, another saved account, or one entered for this computer.
        var policyAccount = PolicyTree.NearestPolicyAbove(Nodes, new PolicyNode { ParentId = node }) is { } pid ? Nodes.FirstOrDefault(n => n.Id == pid)?.DeployProfileId : null;
        policyAccount ??= Nodes.FirstOrDefault(n => n.Id == node)?.DeployProfileId;
        var accounts = SignInDialogs.Windows;
        var options = new List<(string, string)>();
        if (policyAccount != null && accounts.FirstOrDefault(a => a.Id == policyAccount) is { } pa) options.Add(($"The policy's account: {SignInDialogs.Describe(pa)}", pa.Id));
        options.AddRange(accounts.Where(a => a.Id != policyAccount).Select(a => ($"Saved account: {SignInDialogs.Describe(a)}", a.Id)));
        options.Add(("Enter an account for this computer (not saved)", "__enter__"));
        options.Add(("Enter and save a new account…", "__new__"));
        var pick = new FormDialog(owner, "Administrator account", $"Install the agent on {string.Join(", ", targets)} with which account?", "Install agent")
            .Choice("acc", "Account", options, options[0].Item2,
                "Set an agent install account on a Windows policy (Policies → policy → Adding computers) to use it for every computer you add there.")
            .Check("save", "Use this account for the policy from now on", false, node == null ? null : "Sets it as the policy's agent install account.");
        if (!pick.ShowForm()) return;
        var acc = pick.V<string>("acc")!;
        RemoteCredential? cred = null;
        string? accountId = null;
        if (acc == "__new__")
        {
            accountId = await SignInDialogs.NewWindowsAsync(owner);
            if (accountId == null) return;
        }
        else if (acc != "__enter__") accountId = acc;
        if (accountId != null)
        {
            var account = await ServerContext.GetAsync(c => c.WindowsDeployAccountAsync(accountId));
            if (account == null) return;
            cred = new RemoteCredential(account.User, account.Password);
            if (pick.B("save") && node != null && Nodes.FirstOrDefault(n => n.Id == node) is { IsPolicy: true })
            {
                var nodes = Nodes.Select(n => n.Clone()).ToList();
                nodes.First(n => n.Id == node).DeployProfileId = accountId;
                await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(new PolicyTreeUpdate { Nodes = nodes }));
            }
        }
        await MainWindow.Current!.Busy(async () =>
        {
            await AgentDeployFlow.DeployAsync(owner, targets, reinstall: false, credential: cred, nodeId: node, askPolicy: cred == null);
            return true;
        });
    }

    static void ShowManualInstall(Window? owner, string? node)
    {
        var snap = Snap!;
        string fqdn;
        try { fqdn = System.Net.Dns.GetHostEntry(Environment.MachineName).HostName; } catch { fqdn = Environment.MachineName; }
        var url = $"https://{fqdn}:{ServerHost.LoadConfig().Port}";
        var thumb = snap.Info.Thumbprint;
        var msi = $"msiexec /i SoftwareCentre-Agent.msi SERVERURL={url} THUMBPRINT={thumb} JOINKEY={snap.JoinKey} /qn";
        var form = new FormDialog(owner, "Install the agent yourself",
                "Run this on the computer as administrator (or deploy the MSI with Group Policy / Intune). The computer joins as waiting for approval — approve it under Computers" +
                (node == null ? "." : $", then it goes into \"{ServerStore.PolicyPathOf(Nodes, node)}\" when you place it (or pre-stage it by name first so it's placed automatically)."), "Copy command", 640)
            .Text("msi", "MSI command", msi, "SoftwareCentre-Agent.msi is on the release page next to SoftwareCentre.exe.", multiline: true);
        if (form.ShowForm()) Ui.CopyToClipboard(msi);
    }

    static List<string> Split(string s) => s.Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ------------------------------------------------------------------ Linux

    public static async Task AddLinuxAsync(Window? owner, string? presetNode = null)
    {
        if (Snap == null) { Ui.Error("Server unavailable", "The server snapshot could not be loaded."); return; }
        var form = new FormDialog(owner, "Add a Linux computer",
                "Linux computers are managed over SSH — nothing is installed on them. The server connects, shows you the computer's host key to confirm, and checks it can get root access with sudo.", "Next", 600)
            .Text("address", "Address", "", "Host name, FQDN or IP address, e.g. web01.example.local", required: true)
            .Text("port", "SSH port", "22")
            .Text("name", "Name (optional)", "", "Shown in Software Centre; defaults to the host name.")
            .Choice("node", "Place in", Placements(PolicyPlatform.Linux), DefaultPlacement(PolicyPlatform.Linux, presetNode),
                "Existing Linux policies and folders, or create a new Linux policy.");
        form.Validate(f => int.TryParse(f.S("port"), out var p) && p is > 0 and < 65536 ? null : "Enter a valid SSH port.");
        if (!form.ShowForm()) return;
        var (ok, node) = await ResolvePlacementAsync(owner, PolicyPlatform.Linux, form.V<string>("node"));
        if (!ok) return;

        // Sign-in: the policy's, a saved one, or a new one for this computer.
        var policy = PolicyTree.GoverningLinuxPolicy(Nodes, node);
        var policyProfile = policy?.Linux.AuthProfileId;
        var profiles = SignInDialogs.Linux;
        var options = new List<(string, string)>();
        if (policyProfile != null && profiles.FirstOrDefault(p => p.Id == policyProfile) is { } pp) options.Add(($"The policy's sign-in: {SignInDialogs.Describe(pp)}", pp.Id));
        options.AddRange(profiles.Where(p => p.Id != policyProfile).Select(p => ($"{(policyProfile == null ? "" : "This computer only: ")}{SignInDialogs.Describe(p)}", p.Id)));
        options.Add(("New sign-in…", "__new__"));
        var pick = new FormDialog(owner, "Sign-in", $"How should the server sign in to {form.S("address").Trim()}?", "Connect")
            .Choice("p", "Sign-in", options, options[0].Item2)
            .Check("forPolicy", $"Use it for every computer in \"{policy?.Name}\"", policyProfile == null && policy != null,
                policy == null ? "The computer isn't in a Linux policy, so the sign-in is kept on the computer." : "Otherwise it's kept on this computer only.");
        if (!pick.ShowForm()) return;
        var profileId = pick.V<string>("p")!;
        if (profileId == "__new__")
        {
            profileId = await SignInDialogs.NewLinuxAsync(owner, policy?.Name is { } pn ? $"{pn} sign-in" : null) ?? "";
            if (profileId.Length == 0) return;
        }
        var computerProfile = profileId;
        if (policy != null && profileId != policyProfile && pick.B("forPolicy"))
        {
            var nodes = Nodes.Select(n => n.Clone()).ToList();
            nodes.First(n => n.Id == policy.Id).Linux.AuthProfileId = profileId;
            if (!await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(new PolicyTreeUpdate { Nodes = nodes }))) return;
            await ServerContext.RefreshAsync();
        }
        var input = new LinuxHostInput
        {
            Address = form.S("address").Trim(), Port = int.Parse(form.S("port")), Name = form.S("name").Trim(),
            AuthProfileId = computerProfile, PolicyNodeId = node,
        };
        await ProbeAndAddAsync(input, interactive: true);
    }

    /// <summary>Connects, confirms the host key (or FreeIPA's record) and adds the computer. Returns an error, or null.</summary>
    public static async Task<string?> ProbeAndAddAsync(LinuxHostInput input, bool interactive)
    {
        var probe = await MainWindow.Current!.Busy(() => ServerContext.GetAsync(c => c.ProbeLinuxAsync(input)));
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
        else if (!probe.HostKeyVerifiedByIpa) return "host key not on record in FreeIPA (add it on its own to confirm the key)";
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
            await ServerContext.RefreshAsync();
            LinuxOpsMonitor.Kick();
            MainWindow.Current?.ShowBanner("success", $"{(input.Name.Length > 0 ? input.Name : input.Address)} added — its first check is running (see the task bar at the bottom).");
        }
        return null;
    }
}
