using System.Text.Json;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core;

public enum AuditLevel { Debug, Info, Success, Warning, Error }

public sealed record AuditEntry(
    DateTimeOffset Timestamp,
    AuditLevel Level,
    string Category,
    string Message,
    string? Detail = null,
    string? Machine = null,
    string? User = null);

/// <summary>
/// Live, persistent audit log. Every operation writes here; the UI subscribes to <see cref="EntryAdded"/>
/// for the live view, and entries are appended to daily JSON-lines files for history/export.
/// </summary>
public static class AuditLog
{
    const int MaxInMemory = 5000;
    static readonly object Gate = new();
    static readonly List<AuditEntry> Recent = new();
    static string? _directory;
    static string _prefix = "audit";
    static readonly List<string> ExtraSinks = new();

    public static event Action<AuditEntry>? EntryAdded;

    public static string? Directory => _directory;

    public static void Initialise(string directory, string prefix)
    {
        _directory = directory;
        _prefix = prefix;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            foreach (var f in System.IO.Directory.GetFiles(directory, prefix + "-*.jsonl"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-60)) File.Delete(f);
        }
        catch { /* logging must never crash the app */ }
    }

    /// <summary>Also append every entry to this file (used by the elevated helper so the UI can tail it).</summary>
    public static void AddFileSink(string path)
    {
        lock (Gate) ExtraSinks.Add(path);
    }

    public static void Debug(string category, string message, string? detail = null) => Write(AuditLevel.Debug, category, message, detail);
    public static void Info(string category, string message, string? detail = null) => Write(AuditLevel.Info, category, message, detail);
    public static void Success(string category, string message, string? detail = null) => Write(AuditLevel.Success, category, message, detail);
    public static void Warn(string category, string message, string? detail = null) => Write(AuditLevel.Warning, category, message, detail);
    public static void Error(string category, string message, string? detail = null) => Write(AuditLevel.Error, category, message, detail);

    public static void Write(AuditLevel level, string category, string message, string? detail = null)
    {
        var entry = new AuditEntry(DateTimeOffset.Now, level, category, message, detail, Environment.MachineName, SafeUser());
        Import(entry, persist: true);
    }

    /// <summary>Adds an entry produced elsewhere (elevated helper, agent) to the live view.</summary>
    public static void Import(AuditEntry entry, bool persist = true)
    {
        string[] sinks;
        lock (Gate)
        {
            Recent.Add(entry);
            if (Recent.Count > MaxInMemory) Recent.RemoveRange(0, Recent.Count - MaxInMemory);
            sinks = ExtraSinks.ToArray();
        }

        if (persist)
        {
            var line = JsonSerializer.Serialize(entry, Json.Options);
            lock (Gate)
            {
                try
                {
                    if (_directory != null)
                        File.AppendAllText(Path.Combine(_directory, $"{_prefix}-{entry.Timestamp:yyyyMMdd}.jsonl"), line + Environment.NewLine);
                    foreach (var s in sinks) File.AppendAllText(s, line + Environment.NewLine);
                }
                catch { /* ignore */ }
            }
        }

        try { EntryAdded?.Invoke(entry); } catch { /* subscriber errors are not our problem */ }
    }

    public static IReadOnlyList<AuditEntry> Snapshot()
    {
        lock (Gate) return Recent.ToList();
    }

    public static IEnumerable<AuditEntry> ReadFile(string path)
    {
        if (!File.Exists(path)) yield break;
        string[] lines;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            lines = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch { yield break; }
        foreach (var l in lines)
        {
            AuditEntry? e = null;
            try { e = JsonSerializer.Deserialize<AuditEntry>(l, Json.Options); } catch { }
            if (e != null) yield return e;
        }
    }

    /// <summary>Loads persisted history (newest days first) to seed the live view at start-up.</summary>
    public static IReadOnlyList<AuditEntry> LoadHistory(int days)
    {
        var list = new List<AuditEntry>();
        if (_directory == null) return list;
        for (int i = days - 1; i >= 0; i--)
            list.AddRange(ReadFile(Path.Combine(_directory, $"{_prefix}-{DateTime.Now.AddDays(-i):yyyyMMdd}.jsonl")));
        return list;
    }

    static string SafeUser()
    {
        try { return $"{Environment.UserDomainName}\\{Environment.UserName}"; } catch { return "?"; }
    }
}
