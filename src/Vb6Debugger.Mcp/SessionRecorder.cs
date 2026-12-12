using System.Text.Json;

namespace Vb6Debugger.Mcp;

internal sealed class RecordedStop
{
    public int StopSequence { get; init; }
    public string Reason { get; init; } = "unknown";
    public long? ThreadId { get; init; }
    public string Time { get; init; } = "";
    public JsonElement? Snapshot { get; set; }
}

internal sealed class RecordedTrace
{
    public long Sequence { get; init; }
    public JsonElement? BreakpointId { get; init; }
    public JsonElement? ThreadId { get; init; }
    public string Message { get; init; } = "";
    public string Time { get; init; } = "";
}

/// <summary>
/// Records, for one debug session, every stopped event and every logpoint output event, in
/// bounded buffers. It is kept after the session ends so wait_for_stop, snapshot and
/// trace_read can still answer; the next session gets a new recorder.
///
/// The stop counter is the recorder's own (it starts at 1) and is unrelated to the adapter's
/// stopSequence.
/// </summary>
internal sealed class SessionRecorder
{
    public const int MaxStops = 200;
    public const int MaxTraces = 1000;

    private readonly object _gate = new();
    private readonly List<RecordedStop> _stops = new();
    private readonly List<RecordedTrace> _traces = new();
    private int _stopCounter;
    private long _lastTraceSequence;
    private bool _anyTrace;

    /// <summary>Records a stop and returns its recorder sequence number.</summary>
    public int RecordStop(JsonElement body)
    {
        string reason = body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString()!
                : "unknown";
        long? threadId = body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("threadId", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var tid)
                ? tid
                : null;

        lock (_gate)
        {
            int seq = ++_stopCounter;
            _stops.Add(new RecordedStop
            {
                StopSequence = seq,
                Reason = reason,
                ThreadId = threadId,
                Time = DateTime.UtcNow.ToString("O"),
            });
            if (_stops.Count > MaxStops) _stops.RemoveRange(0, _stops.Count - MaxStops);
            return seq;
        }
    }

    /// <summary>Stores the snapshot for a stop, but only while that stop is still the newest.</summary>
    public void StoreSnapshot(int stopSequence, JsonElement snapshot)
    {
        lock (_gate)
        {
            if (_stops.Count == 0 || _stops[^1].StopSequence != stopSequence) return;
            _stops[^1].Snapshot = snapshot;
        }
    }

    /// <summary>Records an output event that carries data.vb6Trace. Duplicates and bad sequences are skipped.</summary>
    public void RecordTrace(JsonElement trace, string? output)
    {
        if (trace.ValueKind != JsonValueKind.Object) return;
        if (!trace.TryGetProperty("sequence", out var seqEl)) return;

        long sequence;
        if (seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt64(out var n)) sequence = n;
        else if (seqEl.ValueKind == JsonValueKind.String && long.TryParse(seqEl.GetString(), out var parsed)) sequence = parsed;
        else return;

        string message = output ?? "";
        if (message.EndsWith("\r\n", StringComparison.Ordinal)) message = message[..^2];
        else if (message.EndsWith('\n')) message = message[..^1];

        lock (_gate)
        {
            if (_anyTrace && sequence <= _lastTraceSequence) return;
            _anyTrace = true;
            _lastTraceSequence = sequence;
            _traces.Add(new RecordedTrace
            {
                Sequence = sequence,
                BreakpointId = trace.TryGetProperty("breakpointId", out var b) ? b.Clone() : null,
                ThreadId = trace.TryGetProperty("threadId", out var t) ? t.Clone() : null,
                Message = message,
                Time = DateTime.UtcNow.ToString("O"),
            });
            if (_traces.Count > MaxTraces) _traces.RemoveRange(0, _traces.Count - MaxTraces);
        }
    }

    public RecordedStop? LatestStop()
    {
        lock (_gate) return _stops.Count == 0 ? null : _stops[^1];
    }

    /// <summary>The oldest recorded stop with a sequence greater than <paramref name="after"/>.</summary>
    public RecordedStop? StopAfter(int after)
    {
        lock (_gate) return _stops.FirstOrDefault(s => s.StopSequence > after);
    }

    /// <summary>The newest stop that has a stored snapshot.</summary>
    public RecordedStop? LatestSnapshot()
    {
        lock (_gate) return _stops.LastOrDefault(s => s.Snapshot != null);
    }

    public long LastTraceSequence
    {
        get { lock (_gate) return _anyTrace ? _lastTraceSequence : 0; }
    }

    public IReadOnlyList<RecordedTrace> TracesAfter(long afterSequence)
    {
        lock (_gate) return _traces.Where(t => t.Sequence > afterSequence).ToList();
    }
}
