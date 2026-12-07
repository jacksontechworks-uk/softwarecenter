using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace SoftwareCentre.Core.Linux;

public sealed record SshResult(int ExitCode, string Output, string Error)
{
    public bool Success => ExitCode == 0;
}

/// <summary>Raised when a computer presents a different SSH host key from the pinned one.</summary>
public sealed class HostKeyMismatchException(string expected, string actual)
    : Exception($"The computer's SSH host key has changed (expected SHA256:{expected}, got SHA256:{actual}). Not connecting.")
{
    public string Actual { get; } = actual;
}

/// <summary>
/// One SSH connection to a Linux computer (SSH.NET). The host key is checked against the pinned fingerprint (or
/// recorded when <paramref name="expectedSha256"/> is null, for the first connection the administrator confirms).
/// Commands that need root go through sudo according to the credential profile.
/// </summary>
public sealed class SshSession : IDisposable
{
    readonly SshClient _client;
    readonly SudoMode _sudo;
    readonly string? _sudoPassword;
    public string HostKeyAlgorithm { get; private set; } = "";
    public string HostKeySha256 { get; private set; } = "";

    SshSession(SshClient client, SudoMode sudo, string? sudoPassword)
    {
        _client = client;
        _sudo = sudo;
        _sudoPassword = sudoPassword;
    }

    public static async Task<SshSession> ConnectAsync(string host, int port, string user, string? password, string? privateKey, string? passphrase,
        SudoMode sudo, string? expectedSha256, Func<string, bool>? acceptUnknown, CancellationToken ct)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(privateKey))
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(privateKey.Replace("\r\n", "\n")));
            var key = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(ms) : new PrivateKeyFile(ms, passphrase);
            methods.Add(new PrivateKeyAuthenticationMethod(user, key));
        }
        if (!string.IsNullOrEmpty(password))
        {
            methods.Add(new PasswordAuthenticationMethod(user, password));
            var kbd = new KeyboardInteractiveAuthenticationMethod(user);
            kbd.AuthenticationPrompt += (_, e) => { foreach (var p in e.Prompts) p.Response = password; };
            methods.Add(kbd);
        }
        if (methods.Count == 0) throw new InvalidOperationException("The sign-in has no password or SSH key.");

        var info = new ConnectionInfo(host, port, user, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(20) };
        var client = new SshClient(info);
        var session = new SshSession(client, sudo, sudo == SudoMode.WithPassword ? password : null);
        string? mismatch = null;
        client.HostKeyReceived += (_, e) =>
        {
            var fp = e.FingerPrintSHA256.TrimEnd('=');
            session.HostKeyAlgorithm = e.HostKeyName;
            session.HostKeySha256 = fp;
            if (!string.IsNullOrEmpty(expectedSha256)) e.CanTrust = string.Equals(fp, expectedSha256.TrimEnd('='), StringComparison.Ordinal);
            else e.CanTrust = acceptUnknown?.Invoke(fp) ?? true;
            if (!e.CanTrust) mismatch = fp;
        };
        try
        {
            await Task.Run(() => client.Connect(), ct);
        }
        catch (SshConnectionException) when (mismatch != null)
        {
            client.Dispose();
            throw new HostKeyMismatchException(expectedSha256 ?? "", mismatch);
        }
        catch
        {
            client.Dispose();
            if (mismatch != null) throw new HostKeyMismatchException(expectedSha256 ?? "", mismatch);
            throw;
        }
        return session;
    }

    /// <summary>Runs a command as the signed-in user.</summary>
    public Task<SshResult> RunAsync(string command, TimeSpan timeout, CancellationToken ct) => Task.Run(() =>
    {
        using var cmd = _client.CreateCommand(command);
        cmd.CommandTimeout = timeout;
        var output = cmd.Execute();
        return new SshResult(Exit(cmd), output, cmd.Error);
    }, ct);

    /// <summary>Runs a command as root (sudo, unless the user is root). The sudo password, if any, goes to sudo's stdin.</summary>
    public Task<SshResult> RunRootAsync(string command, TimeSpan timeout, CancellationToken ct) => Task.Run(() =>
    {
        var wrapped = _sudo switch
        {
            SudoMode.Root => $"sh -c {LinuxOps.Quote(command)}",
            SudoMode.WithPassword => $"sudo -S -p '' sh -c {LinuxOps.Quote(command)}",
            _ => $"sudo -n sh -c {LinuxOps.Quote(command)}",
        };
        using var cmd = _client.CreateCommand(wrapped);
        cmd.CommandTimeout = timeout;
        if (_sudo == SudoMode.WithPassword && _sudoPassword != null)
        {
            var ar = cmd.BeginExecute();
            using (var input = cmd.CreateInputStream())
            {
                var bytes = Encoding.UTF8.GetBytes(_sudoPassword + "\n");
                input.Write(bytes, 0, bytes.Length);
            }
            var output = cmd.EndExecute(ar);
            return new SshResult(Exit(cmd), output, cmd.Error);
        }
        var result = cmd.Execute();
        return new SshResult(Exit(cmd), result, cmd.Error);
    }, ct);

    static int Exit(SshCommand cmd) => Convert.ToInt32((object?)cmd.ExitStatus ?? -1);

    public void Dispose()
    {
        try { if (_client.IsConnected) _client.Disconnect(); } catch { }
        _client.Dispose();
    }
}
