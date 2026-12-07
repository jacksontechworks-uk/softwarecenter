using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Linux;

public enum LinuxOperationState { Running = 0, Succeeded = 1, Failed = 2, Stopped = 3 }

public enum TaskStageState { Pending = 0, Running = 1, Done = 2, Failed = 3, Skipped = 4 }

/// <summary>One step of a deployment task (e.g. "Refreshing package repositories"). No percentages: package managers don't give reliable ones.</summary>
public sealed class TaskStage
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public TaskStageState State { get; set; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    /// <summary>Short result, e.g. "12 packages" or "exit code 100".</summary>
    public string? Detail { get; set; }
}

/// <summary>Where a line of output came from.</summary>
public enum TaskStream { Info = 0, Stdout = 1, Stderr = 2 }

public sealed class TaskLine
{
    public DateTimeOffset T { get; set; }
    public TaskStream S { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>
/// A deployment task on a computer: its stages, connection state, output and outcome. Used for Linux computers
/// (commands over SSH) now; the model is platform-neutral so agents' installs can report into it later.
/// </summary>
public sealed class LinuxOperationView
{
    public string Id { get; set; } = "";
    public string Platform { get; set; } = "Linux";
    public string HostId { get; set; } = "";
    public string HostName { get; set; } = "";
    /// <summary>e.g. "Ubuntu 24.04 LTS · apt".</summary>
    public string? HostInfo { get; set; }
    public string Title { get; set; } = "";
    /// <summary>The current step, e.g. "Installing packages".</summary>
    public string Step { get; set; } = "";
    public string Trigger { get; set; } = "";
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    /// <summary>When output or a stage change was last seen (to tell a slow install from a stalled one).</summary>
    public DateTimeOffset LastActivity { get; set; }
    public LinuxOperationState State { get; set; }
    /// <summary>Not connected, Connecting, Connected, Disconnected, Failed.</summary>
    public string Connection { get; set; } = "Not connected";
    /// <summary>Exit code of the main command (the install or update), when there was one.</summary>
    public int? ExitCode { get; set; }
    public List<TaskStage> Stages { get; set; } = new();
    /// <summary>One-line outcome once finished, e.g. "12 updates installed and verified. A restart is needed."</summary>
    public string? Result { get; set; }
    public bool RestartNeeded { get; set; }
    public int LineCount { get; set; }
    [JsonIgnore] public bool IsRunning => State == LinuxOperationState.Running;
}

public sealed class LinuxOperationOutput
{
    public List<TaskLine> Lines { get; set; } = new();
    /// <summary>Pass back as "from" to get only newer lines.</summary>
    public int Next { get; set; }
    public LinuxOperationView? Operation { get; set; }
}

/// <summary>
/// Live and recent tasks: stages, stdout/stderr (last 5,000 lines each) and stopping. Finished tasks are saved to
/// ServerData\Tasks (kept 30 days) so their output can be reviewed after a restart of the server.
/// </summary>
public sealed class LinuxOperations
{
    const int MaxLines = 5000;
    const int KeepFinished = 300;

    sealed class Op
    {
        public LinuxOperationView View = new();
        public readonly List<TaskLine> Lines = new();
        public int Dropped;
        public CancellationTokenSource? Cts;
        public bool LinesLoaded = true;
    }

    readonly ConcurrentDictionary<string, Op> _ops = new();
    readonly string? _folder;

    public LinuxOperations(string? folder = null)
    {
        _folder = folder;
        LoadHistory();
    }

    sealed class Saved
    {
        public LinuxOperationView View { get; set; } = new();
        public List<TaskLine> Lines { get; set; } = new();
    }

    void LoadHistory()
    {
        if (_folder == null || !Directory.Exists(_folder)) return;
        try
        {
            foreach (var file in new DirectoryInfo(_folder).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromDays(30)) { try { file.Delete(); } catch { } continue; }
                if (_ops.Count >= KeepFinished) continue;
                try
                {
                    var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file.FullName), Json.Options);
                    if (saved?.View is not { Id.Length: > 0 } v) continue;
                    if (v.State == LinuxOperationState.Running) { v.State = LinuxOperationState.Stopped; v.Result = "Interrupted: the server stopped while this was running."; }
                    _ops[v.Id] = new Op { View = v, LinesLoaded = false };
                }
                catch { }
            }
        }
        catch { }
    }

    public (string Id, CancellationToken Token) Start(string hostId, string hostName, string title, string trigger, IEnumerable<(string Key, string Title)> stages, CancellationToken stopping)
    {
        Prune();
        var now = DateTimeOffset.Now;
        var op = new Op { Cts = CancellationTokenSource.CreateLinkedTokenSource(stopping) };
        op.View = new LinuxOperationView
        {
            Id = Guid.NewGuid().ToString("N")[..12], HostId = hostId, HostName = hostName, Title = title, Step = title, Trigger = trigger,
            Started = now, LastActivity = now, State = LinuxOperationState.Running,
            Stages = stages.Select(s => new TaskStage { Key = s.Key, Title = s.Title }).ToList(),
        };
        _ops[op.View.Id] = op;
        Info(op.View.Id, $"{title} on {hostName} ({trigger})");
        return (op.View.Id, op.Cts.Token);
    }

    public void Write(string id, TaskStream stream, string text)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        var now = DateTimeOffset.Now;
        lock (op.Lines)
        {
            op.Lines.Add(new TaskLine { T = now, S = stream, Text = text.TrimEnd('\r') });
            if (op.Lines.Count > MaxLines)
            {
                op.Lines.RemoveRange(0, 500);
                op.Dropped += 500;
            }
            op.View.LineCount = op.Dropped + op.Lines.Count;
        }
        op.View.LastActivity = now;
    }

    public void Info(string id, string text) => Write(id, TaskStream.Info, text);

    public void SetHostInfo(string id, string info) { if (_ops.TryGetValue(id, out var op)) op.View.HostInfo = info; }
    public void SetConnection(string id, string state) { if (_ops.TryGetValue(id, out var op)) op.View.Connection = state; }
    public void SetExitCode(string id, int code) { if (_ops.TryGetValue(id, out var op)) op.View.ExitCode = code; }

    /// <summary>Starts a stage (finishing the running one as done).</summary>
    public void Stage(string id, string key, string? detail = null)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        var now = DateTimeOffset.Now;
        lock (op.View.Stages)
        {
            var stage = op.View.Stages.FirstOrDefault(s => s.Key == key);
            if (stage == null) op.View.Stages.Add(stage = new TaskStage { Key = key, Title = key });
            if (stage.State == TaskStageState.Running) return;
            foreach (var s in op.View.Stages.Where(s => s.State == TaskStageState.Running && s != stage)) { s.State = TaskStageState.Done; s.Finished = now; }
            // Stages before this one that never ran were not needed.
            var index = op.View.Stages.IndexOf(stage);
            foreach (var s in op.View.Stages.Take(index).Where(s => s.State == TaskStageState.Pending)) s.State = TaskStageState.Skipped;
            stage.State = TaskStageState.Running;
            stage.Started = now;
            if (detail != null) stage.Detail = detail;
            op.View.Step = stage.Title;
        }
        op.View.LastActivity = now;
        Info(id, op.View.Step + "…");
    }

    public void StageDetail(string id, string key, string detail)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        lock (op.View.Stages) if (op.View.Stages.FirstOrDefault(s => s.Key == key) is { } s) s.Detail = detail;
    }

    /// <summary>Marks a stage as done, failed or skipped without starting another.</summary>
    public void EndStage(string id, string key, TaskStageState state, string? detail = null)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        lock (op.View.Stages)
        {
            if (op.View.Stages.FirstOrDefault(s => s.Key == key) is not { } s) return;
            s.State = state;
            s.Started ??= DateTimeOffset.Now;
            s.Finished = DateTimeOffset.Now;
            if (detail != null) s.Detail = detail;
        }
    }

    public string? RunningStage(string id) =>
        _ops.TryGetValue(id, out var op) ? op.View.Stages.FirstOrDefault(s => s.State == TaskStageState.Running)?.Key : null;

    public void Finish(string id, LinuxOperationState state, string result, bool restartNeeded = false)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        var now = DateTimeOffset.Now;
        lock (op.View.Stages)
        {
            foreach (var s in op.View.Stages)
            {
                if (s.State == TaskStageState.Running) { s.State = state == LinuxOperationState.Succeeded ? TaskStageState.Done : TaskStageState.Failed; s.Finished = now; }
                else if (s.State == TaskStageState.Pending) s.State = TaskStageState.Skipped;
            }
        }
        op.View.State = state;
        op.View.Result = result;
        op.View.RestartNeeded = restartNeeded;
        op.View.Finished = now;
        op.View.Step = result;
        if (op.View.Connection == "Connected") op.View.Connection = "Disconnected";
        Info(id, $"{state}: {result}  (elapsed {Elapsed(op.View)})");
        try { op.Cts?.Dispose(); } catch { }
        op.Cts = null;
        Save(op);
    }

    public static string Elapsed(LinuxOperationView v)
    {
        var t = (v.Finished ?? DateTimeOffset.Now) - v.Started;
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    void Save(Op op)
    {
        if (_folder == null) return;
        try
        {
            Directory.CreateDirectory(_folder);
            List<TaskLine> lines;
            lock (op.Lines) lines = op.Lines.ToList();
            File.WriteAllText(Path.Combine(_folder, op.View.Id + ".json"), JsonSerializer.Serialize(new Saved { View = op.View, Lines = lines }, Json.Options));
        }
        catch { }
    }

    public bool Stop(string id)
    {
        if (!_ops.TryGetValue(id, out var op) || !op.View.IsRunning || op.Cts == null) return false;
        try { op.Cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    public bool IsRunningOn(string hostId) => _ops.Values.Any(o => o.View.HostId == hostId && o.View.IsRunning);

    public List<LinuxOperationView> List() => _ops.Values.Select(o => o.View).OrderByDescending(v => v.Started).Take(KeepFinished).ToList();

    public LinuxOperationOutput Output(string id, int from)
    {
        if (!_ops.TryGetValue(id, out var op)) return new LinuxOperationOutput();
        if (!op.LinesLoaded) LoadLines(op);
        lock (op.Lines)
        {
            var start = Math.Max(0, from - op.Dropped);
            return new LinuxOperationOutput
            {
                Lines = op.Lines.Skip(start).Take(2000).ToList(),
                Next = op.Dropped + Math.Min(op.Lines.Count, start + 2000),
                Operation = op.View,
            };
        }
    }

    void LoadLines(Op op)
    {
        op.LinesLoaded = true;
        if (_folder == null) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(Path.Combine(_folder, op.View.Id + ".json")), Json.Options);
            if (saved != null) lock (op.Lines) { op.Lines.Clear(); op.Lines.AddRange(saved.Lines); op.View.LineCount = op.Dropped + op.Lines.Count; }
        }
        catch { }
    }

    void Prune()
    {
        var finished = _ops.Values.Where(o => !o.View.IsRunning).OrderByDescending(o => o.View.Started).Skip(KeepFinished).ToList();
        foreach (var o in finished) _ops.TryRemove(o.View.Id, out _);
        // Keep memory small: finished tasks drop their lines (they're on disk) after an hour.
        foreach (var o in _ops.Values.Where(o => o.View.Finished is { } f && DateTimeOffset.Now - f > TimeSpan.FromHours(1) && o.LinesLoaded && _folder != null))
        {
            lock (o.Lines) o.Lines.Clear();
            o.LinesLoaded = false;
        }
    }
}
