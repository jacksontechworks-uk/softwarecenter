using System.Diagnostics;
using System.Net.Http.Json;
using SoftwareCentre.Core.Agent;
using System.Windows;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Dialogs;
using SoftwareCentre.Hosting;

namespace SoftwareCentre.Views;

/// <summary>Role changes shared by first-run setup and Settings.</summary>
public static class RoleSetup
{
    public static async Task EnableServerAsync(Window? owner)
    {
        var form = new FormDialog(owner, "Set up the management server",
                "Installs the Software Centre server as a Windows service on this computer, creates its HTTPS certificate and opens the firewall port for domain/private networks. Do this before connecting any clients.", "Set up server")
            .Text("port", "Port", AppPaths.DefaultServerPort.ToString(), "Agents connect to https://" + Environment.MachineName + ":<port>", required: true)
            .Check("agent", "Also install the agent on this computer, so the server manages its own software too", true,
                "The local agent is approved automatically and appears under Computers.")
            .Validate(f => int.TryParse(f.S("port"), out var p) && p is > 0 and < 65536 ? null : "Enter a valid TCP port.");
        if (!form.ShowForm()) return;

        var args = new List<string> { "--port", form.S("port") };
        if (form.B("agent")) args.Add("--with-agent");
        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("enable-server", args.ToArray()));
        if (!ok)
        {
            Ui.Error("Server not set up", "See the Activity log for details.");
            return;
        }
        AppSettings.Current.StandaloneMode = false;
        AppSettings.Current.Save();
        Ui.Info("Server ready", "The management server is running. Software Centre will restart as administrator in server mode.\n\nNext: create policies, then connect clients (from each client's Software Centre, the agent MSI, or Detection & deploy).");
        MainWindow.RestartApp(elevated: true);
    }

    /// <summary>
    /// Agent-only mode: joins this workstation to a server using its network address and the server's 8-digit join key.
    /// The key also authenticates the server: the server must prove it knows the key for the certificate it presented.
    /// </summary>
    public static async Task ConnectToServerAsync(Window? owner)
    {
        var form = new FormDialog(owner, "Join this computer to a server",
                "Installs the Software Centre agent as a Windows service, with an icon by the clock. The computer only activates once it has joined the server with the server's join key.", "Join")
            .Text("server", "Server address", AppSettings.Current.LastServerUrl ?? "", "Host name, IP address or https://host:port of the management server.", required: true)
            .Text("key", "Join key", "", "The 8-digit key shown on the server's Dashboard (and under Settings).", required: true)
            .Text("replace", "Replacing an existing computer? (optional)", "",
                "Enter the old computer's identifier (e.g. SC-7F3K-92QD) if this is replacement hardware. Not needed for a Windows re-install on the same hardware (recognised by MAC address).")
            .Validate(f => ServerStore.NormaliseJoinKey(f.S("key")).Length == 8 ? null : "The join key is 8 digits.");
        if (!form.ShowForm()) return;

        string url;
        try { url = ServerCertificate.NormaliseServerUrl(form.S("server")); }
        catch { Ui.Error("Invalid address", "Enter a host name such as MGMT-SRV01 or https://mgmt-srv01:8531."); return; }
        var key = ServerStore.NormaliseJoinKey(form.S("key"));

        string? observed = null;
        JoinVerifyResponse? proof;
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        try
        {
            using var http = ServerCertificate.CreatePinnedClient(url, null, tp => observed = tp, TimeSpan.FromSeconds(15));
            var resp = await MainWindow.Current!.Busy(() => http.PostAsJsonAsync("api/join/verify", new JoinVerifyRequest { Nonce = nonce }, Json.Options));
            if ((int)resp.StatusCode == 429) { Ui.Error("Too many attempts", "Too many incorrect join attempts from this computer. Wait 15 minutes and try again."); return; }
            resp.EnsureSuccessStatusCode();
            proof = await resp.Content.ReadFromJsonAsync<JoinVerifyResponse>(Json.Options);
        }
        catch (Exception ex)
        {
            Ui.Error("Server not reachable", $"Could not contact {url}.\n\n{ex.Message}\n\nCheck the server is set up, its service is running and TCP {new Uri(url).Port} is allowed through its firewall.");
            return;
        }
        if (proof == null || observed == null) { Ui.Error("Unexpected response", "That address did not respond like a Software Centre server."); return; }

        using (var h = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(key)))
        {
            var expected = Convert.ToHexString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(nonce + ":" + ServerCertificate.Normalise(observed))));
            if (!string.Equals(expected, proof.Proof, StringComparison.OrdinalIgnoreCase))
            {
                Ui.Error("Join key doesn't match", $"{proof.ServerName} did not accept that join key. Check the 8-digit key on the server's Dashboard and try again.");
                return;
            }
        }

        AppSettings.Current.LastServerUrl = url;
        AppSettings.Current.StandaloneMode = false;
        AppSettings.Current.Save();
        var args = new List<string> { "--server", url, "--thumbprint", observed, "--joinkey", key };
        if (form.S("replace").Length > 0) { args.Add("--replace"); args.Add(form.S("replace")); }
        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("install-agent", args.ToArray()));
        if (!ok)
        {
            Ui.Error("Agent not installed", "See the Activity log for details.");
            return;
        }

        // Wait for the agent service to join.
        AgentStatus? st = null;
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(1500);
            st = (await Core.Agent.AgentPipe.StatusAsync())?.Status;
            if (st?.Status != null || st?.LastError != null) break;
        }
        try { Process.Start(new ProcessStartInfo(AppPaths.InstalledExe, "--tray") { UseShellExecute = false }); } catch { }
        if (st?.Status == ClientStatus.Approved || st?.Status == ClientStatus.Pending)
            Ui.Info("Joined", $"This workstation is now managed by {proof.ServerName} (identifier {st.AgentCode}). Its software will be installed from its policy.\n\nThe agent icon is by the clock.");
        else
            Ui.Error("Not joined yet", st?.LastError ?? "The agent was installed but has not joined the server yet. Check the Activity log (Agent service).");
        MainWindow.RestartApp(false);
    }

    static Task<T> Busy<T>(Func<Task<T>> work) => MainWindow.Current is { } m ? m.Busy(work) : work();

    /// <summary>Connection details copied from the server (Settings → Copy connection details), if they are on the clipboard.</summary>
    static (string? Url, string? Thumb, string? Key) ClipboardDetails()
    {
        try
        {
            if (!Clipboard.ContainsText()) return default;
            var text = Clipboard.GetText();
            if (!text.Contains("Software Centre server", StringComparison.OrdinalIgnoreCase)) return default;
            string? Line(string label) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(label, StringComparison.OrdinalIgnoreCase)) is { } l ? l[label.Length..].Trim() : null;
            return (Line("Address:"), Line("Fingerprint:"), Line("Join key:"));
        }
        catch { return default; }
    }

    /// <summary>
    /// Verifies a server before trusting it: it must prove it knows the join key for the exact certificate it presented
    /// (and, if a fingerprint is given, that certificate must match it). Nothing on the network can fake this without
    /// the server's private key and its join key.
    /// </summary>
    static async Task<(string Thumb, string ServerName)?> VerifyServerAsync(string url, string key, string? expectedThumb)
    {
        string? observed = null;
        JoinVerifyResponse? proof;
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        try
        {
            using var http = ServerCertificate.CreatePinnedClient(url, null, tp => observed = tp, TimeSpan.FromSeconds(15));
            var resp = await Busy(() => http.PostAsJsonAsync("api/join/verify", new JoinVerifyRequest { Nonce = nonce }, Json.Options));
            if ((int)resp.StatusCode == 429) { Ui.Error("Too many attempts", "Too many incorrect join attempts from this computer. Wait 15 minutes and try again."); return null; }
            resp.EnsureSuccessStatusCode();
            proof = await resp.Content.ReadFromJsonAsync<JoinVerifyResponse>(Json.Options);
        }
        catch (Exception ex)
        {
            Ui.Error("Server not reachable", $"Could not contact {url}.\n\n{ex.Message}\n\nCheck the address and port, that the server service is running and that the port is allowed through its firewall. Opening {url} in a browser should show a Software Centre page.");
            return null;
        }
        if (proof == null || observed == null) { Ui.Error("Unexpected response", "That address did not respond like a Software Centre server."); return null; }
        if (!string.IsNullOrWhiteSpace(expectedThumb) && !string.Equals(ServerCertificate.Normalise(expectedThumb), ServerCertificate.Normalise(observed), StringComparison.OrdinalIgnoreCase))
        {
            Ui.Error("Fingerprint doesn't match", $"The server at {url} presented the certificate {ServerCertificate.Format(observed)}, not the fingerprint you entered. Not connecting.");
            return null;
        }
        using var h = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(key));
        var expected = Convert.ToHexString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(nonce + ":" + ServerCertificate.Normalise(observed))));
        if (!string.Equals(expected, proof.Proof, StringComparison.OrdinalIgnoreCase))
        {
            Ui.Error("Server not verified", $"{proof.ServerName} could not prove it has that join key. Check the 8-digit key on the server's Dashboard. Not connecting.");
            return null;
        }
        return (observed, proof.ServerName);
    }

    /// <summary>
    /// Points this computer's agent at another server (or the same server at a new address / after a re-install).
    /// The new server is verified first; the agent keeps its identifier, and its previous policy identifier lets the
    /// new server put it back in the same policy (or hold it until the policies are imported).
    /// </summary>
    public static async Task<bool> ChangeServerAsync(Window? owner)
    {
        var (cUrl, cThumb, cKey) = ClipboardDetails();
        var (current, _, _) = AgentConfig.ReadRegistry();
        var form = new FormDialog(owner, "Change server",
                "Connect this computer to a different management server, or to the same server after it moved or was re-installed. The server is verified before anything changes." +
                (cUrl != null ? "\n\nFilled in from the connection details on your clipboard." : ""), "Verify and connect")
            .Text("server", "Server address", cUrl ?? current ?? "", "Host name, IP address or https://host:port.", required: true)
            .Text("key", "Join key", cKey ?? "", "The 8-digit key shown on the server's Dashboard.", required: true)
            .Text("thumb", "Certificate fingerprint (optional)", cThumb ?? "", "From the server's Settings → Computer role. If entered, it must match exactly.")
            .Validate(f => ServerStore.NormaliseJoinKey(f.S("key")).Length == 8 ? null : "The join key is 8 digits.");
        if (!form.ShowForm()) return false;

        string url;
        try { url = ServerCertificate.NormaliseServerUrl(form.S("server")); }
        catch { Ui.Error("Invalid address", "Enter a host name such as MGMT-SRV01 or https://mgmt-srv01:8531."); return false; }
        var key = ServerStore.NormaliseJoinKey(form.S("key"));
        var verified = await VerifyServerAsync(url, key, form.S("thumb"));
        if (verified == null) return false;
        var (thumb, serverName) = verified.Value;

        var ok = await Busy(() => ElevatedActions.InvokeAsync("install-agent", "--server", url, "--thumbprint", thumb, "--joinkey", key));
        if (!ok) { Ui.Error("Not changed", "The agent could not be pointed at the new server. See the Activity log."); return false; }
        AuditLog.Success("Agent", $"Agent moved to {serverName} ({url}, fingerprint {ServerCertificate.Format(thumb)}).");
        AgentStatus? st = null;
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(1500);
            st = (await Core.Agent.AgentPipe.StatusAsync())?.Status;
            if (st?.Status != null || (st?.LastError != null && st.LastAttempt > DateTimeOffset.Now.AddSeconds(-20))) break;
        }
        if (st?.Status is ClientStatus.Approved or ClientStatus.Pending)
            Ui.Info("Connected", $"This computer is now managed by {serverName} (identifier {st.AgentCode})." +
                (st.AwaitingPolicyCode != null ? $" It is waiting for policy {st.AwaitingPolicyCode} to be imported on that server; until then nothing changes here." : ""));
        else
            Ui.Info("Connecting", $"The agent now points at {serverName}. {st?.LastError ?? "It will join at its next check-in."}");
        return true;
    }

    public static void UseStandalone()
    {
        if (!Ui.Confirm("Use standalone mode",
                "Standalone mode manages software on this computer only, with no server and no agent. You can switch to client/server later from Settings.",
                "Use standalone")) return;
        AppSettings.Current.StandaloneMode = true;
        AppSettings.Current.Save();
        AuditLog.Info("Setup", "Standalone mode selected.");
        MainWindow.RestartApp(false);
    }

    public static void LeaveStandalone()
    {
        AppSettings.Current.StandaloneMode = false;
        AppSettings.Current.Save();
        AuditLog.Info("Setup", "Standalone mode turned off; showing client/server setup.");
        MainWindow.RestartApp(false);
    }
}
