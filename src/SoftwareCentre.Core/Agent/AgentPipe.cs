using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Agent;

/// <summary>Local IPC between the UI / tray (user session) and the agent service (SYSTEM). One JSON line each way.</summary>
public static class AgentPipe
{
    public static async Task<PipeResponse?> SendAsync(PipeRequest request, int timeoutMs = 5000, CancellationToken ct = default)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", AppPaths.AgentPipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
            await pipe.ConnectAsync(timeoutMs, ct);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            var reader = new StreamReader(pipe, Encoding.UTF8);
            await writer.WriteLineAsync(Json.Serialize(request));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(request.Type == "request" ? 60000 : timeoutMs * 3);
            var line = await reader.ReadLineAsync(cts.Token);
            return line == null ? null : Json.Deserialize<PipeResponse>(line);
        }
        catch
        {
            return null;
        }
    }

    public static Task<PipeResponse?> StatusAsync(CancellationToken ct = default) => SendAsync(new PipeRequest { Type = "status" }, 3000, ct);

    /// <summary>Runs inside the agent service.</summary>
    public static async Task ServeAsync(Func<PipeRequest, string?, Task<PipeResponse>> handler, CancellationToken ct)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(AppPaths.AgentPipeName, PipeDirection.InOut, 16,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                await server.WaitForConnectionAsync(ct);
                var s = server;
                server = null;
                _ = Task.Run(() => HandleAsync(s, handler, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AuditLog.Warn("Agent", $"Local pipe error: {ex.Message}");
                server?.Dispose();
                await Task.Delay(1000, ct).ContinueWith(_ => { });
            }
        }
    }

    static async Task HandleAsync(NamedPipeServerStream pipe, Func<PipeRequest, string?, Task<PipeResponse>> handler, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                var reader = new StreamReader(pipe, Encoding.UTF8);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct);
                if (line == null) return;
                string? user = null;
                try { user = pipe.GetImpersonationUserName(); } catch { }
                var req = Json.Deserialize<PipeRequest>(line) ?? new PipeRequest();
                // Elevated administrator? Read from the caller's own token, never from the request.
                req.CallerIsAdmin = false;
                try
                {
                    pipe.RunAsClient(() =>
                    {
                        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                        req.CallerIsAdmin = new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                    });
                }
                catch { }
                PipeResponse resp;
                try { resp = await handler(req, user); }
                catch (Exception ex) { resp = new PipeResponse { Ok = false, Error = ex.Message }; }
                await writer.WriteLineAsync(Json.Serialize(resp));
                try { pipe.WaitForPipeDrain(); } catch { }
            }
            catch { /* client went away */ }
        }
    }
}
