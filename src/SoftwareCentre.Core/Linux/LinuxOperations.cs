using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace SoftwareCentre.Core.Linux;

public enum LinuxOperationState { Running = 0, Succeeded = 1, Failed = 2, Stopped = 3 }

/// <summary>Summary of something the server is doing (or did) on a Linux computer, for the activity bar.</summary>
public sealed class LinuxOperationView
{
    public string Id { get; set; } = "";
    public string HostId { get; set; } = "";
    public string HostName { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>The current step, e.g. "Installing htop".</summary>
    public string Step { get; set; } = "";
    public string Trigger { get; set; } = "";
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public LinuxOperationState State { get; set; }
    /// <summary>One-line outcome once finished, e.g. "12 updates installed. A restart is needed."</summary>
    public string? Result { get; set; }
    public bool RestartNeeded { get; set; }
    public int LineCount { get; set; }
    [JsonIgnore] public bool IsRunning => State == LinuxOperationState.Running;
}

public sealed class LinuxOperationOutput
{
    public List<string> Lines { get; set; } = new();
    /// <summary>Pass back as "from" to get only newer lines.</summary>
    public int Next { get; set; }
    public LinuxOperationView? Operation { get; set; }
}

/// <summary>
/// Live operations on Linux computers: their steps, terminal output (kept in memory, last 4,000 lines each) and a way
/// to stop them. Finished operations are kept for two hours; the lasting record is the computer's history and the
/// activity log.
/// </summary>
public sealed class LinuxOperations
{
    const int MaxLines = 4000;

    sealed class Op
    {
        public LinuxOperationView View = new();
        public readonly List<string> Lines = new();
        public int Dropped;
        public CancellationTokenSource Cts = new();
    }

    readonly ConcurrentDictionary<string, Op> _ops = new();

    public (string Id, CancellationToken Token) Start(string hostId, string hostName, string title, string trigger, CancellationToken stopping)
    {
        Prune();
        var op = new Op { Cts = CancellationTokenSource.CreateLinkedTokenSource(stopping) };
        op.View = new LinuxOperationView
        {
            Id = Guid.NewGuid().ToString("N")[..12], HostId = hostId, HostName = hostName, Title = title, Step = title, Trigger = trigger,
            Started = DateTimeOffset.Now, State = LinuxOperationState.Running,
        };
        _ops[op.View.Id] = op;
        Write(op.View.Id, $"── {DateTime.Now:HH:mm:ss}  {title} on {hostName} ({trigger})");
        return (op.View.Id, op.Cts.Token);
    }

    public void Write(string id, string line)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        lock (op.Lines)
        {
            op.Lines.Add(line.TrimEnd('\r'));
            if (op.Lines.Count > MaxLines)
            {
                op.Lines.RemoveRange(0, 500);
                op.Dropped += 500;
            }
            op.View.LineCount = op.Dropped + op.Lines.Count;
        }
    }

    public void Step(string id, string step)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        op.View.Step = step;
        Write(id, $"── {DateTime.Now:HH:mm:ss}  {step}");
    }

    public void Finish(string id, LinuxOperationState state, string result, bool restartNeeded = false)
    {
        if (!_ops.TryGetValue(id, out var op)) return;
        op.View.State = state;
        op.View.Result = result;
        op.View.RestartNeeded = restartNeeded;
        op.View.Finished = DateTimeOffset.Now;
        op.View.Step = result;
        Write(id, $"── {DateTime.Now:HH:mm:ss}  {state}: {result}");
        op.Cts.Dispose();
    }

    public bool Stop(string id)
    {
        if (!_ops.TryGetValue(id, out var op) || !op.View.IsRunning) return false;
        try { op.Cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    public bool IsRunningOn(string hostId) => _ops.Values.Any(o => o.View.HostId == hostId && o.View.IsRunning);

    public List<LinuxOperationView> List() => _ops.Values.Select(o => o.View).OrderByDescending(v => v.Started).ToList();

    public LinuxOperationOutput Output(string id, int from)
    {
        if (!_ops.TryGetValue(id, out var op)) return new LinuxOperationOutput();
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

    void Prune()
    {
        foreach (var (id, op) in _ops)
            if (op.View.Finished is { } f && DateTimeOffset.Now - f > TimeSpan.FromHours(2)) _ops.TryRemove(id, out _);
    }
}
