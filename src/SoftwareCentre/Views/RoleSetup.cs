using System.Diagnostics;
using System.Net.Http.Json;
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

    public static async Task ConnectToServerAsync(Window? owner)
    {
        var form = new FormDialog(owner, "Connect this computer to a server",
                "Installs the Software Centre agent as a Windows service on this computer. The management server must already be set up.", "Next")
            .Text("server", "Server address", AppSettings.Current.LastServerUrl ?? "", "Host name or https://host:port of the management server.", required: true)
            .Text("replace", "Replacing an existing computer? (optional)", "",
                "Enter the old computer's identifier (e.g. SC-7F3K-92QD) if this is replacement hardware. It takes over that computer's policy and software. Not needed for a Windows re-install on the same hardware, which is recognised by its MAC address.");
        if (!form.ShowForm()) return;

        string url;
        try { url = ServerCertificate.NormaliseServerUrl(form.S("server")); }
        catch { Ui.Error("Invalid address", "Enter a host name such as MGMT-SRV01 or https://mgmt-srv01:8531."); return; }

        string? observed = null;
        ServerInfo? info;
        try
        {
            using var http = ServerCertificate.CreatePinnedClient(url, null, tp => observed = tp, TimeSpan.FromSeconds(15));
            info = await MainWindow.Current!.Busy(() => http.GetFromJsonAsync<ServerInfo>("api/info", Json.Options));
        }
        catch (Exception ex)
        {
            Ui.Error("Server not reachable", $"Could not contact {url}.\n\n{ex.Message}\n\nCheck the server is set up, its service is running and TCP {new Uri(url).Port} is allowed through its firewall.");
            return;
        }
        if (info == null || observed == null) { Ui.Error("Unexpected response", "That address did not respond like a Software Centre server."); return; }

        if (!Ui.Confirm("Confirm server identity",
                $"Server: {info.ServerName} ({info.ProductName} {info.Version})\n\nCertificate fingerprint:\n{ServerCertificate.Format(observed)}\n\n" +
                "Check this matches the fingerprint shown on the server's Dashboard. The agent will only ever trust this certificate.",
                "Trust and install agent")) return;

        AppSettings.Current.LastServerUrl = url;
        AppSettings.Current.StandaloneMode = false;
        AppSettings.Current.Save();
        var args = new List<string> { "--server", url, "--thumbprint", observed };
        if (form.S("replace").Length > 0) { args.Add("--replace"); args.Add(form.S("replace")); }
        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("install-agent", args.ToArray()));
        if (!ok)
        {
            Ui.Error("Agent not installed", "See the Activity log for details.");
            return;
        }
        Ui.Info("Agent installed", "The agent is running and has reported to the server. An administrator approves this computer under Computers and places it in a policy.\n\nSoftware Centre will restart in managed-client mode; the agent icon appears in the system tray.");
        try { Process.Start(new ProcessStartInfo(AppPaths.InstalledExe, "--tray") { UseShellExecute = false }); } catch { }
        MainWindow.RestartApp(false);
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
