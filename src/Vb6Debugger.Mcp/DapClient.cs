using System.Collections.Concurrent;
using System.Text.Json;
using Vb6Debugger.Dap;

namespace Vb6Debugger.Mcp;

/// <summary>A DAP request that came back with success=false (or could not be delivered).</summary>
internal sealed class DapException : Exception
{
    public DapException(string message) : base(message) { }
}

/// <summary>
/// Hosts a <see cref="Vb6DebugAdapter"/> in-process over two in-memory pipes and speaks DAP to it:
/// send a request, await the response with the matching seq, dispatch events.
///
/// A dedicated thread drains the adapter's output continuously, so adapter writes (including
/// those from engine callback threads) never wait on this client.
/// </summary>
internal sealed class DapClient
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly BlockingPipeStream _toAdapter = new();
    private readonly BlockingPipeStream _fromAdapter = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly object _writeLock = new();
    private readonly Task _adapterTask;
    private readonly Thread _reader;
    private int _seq;
    private int _disposed;

    /// <summary>Raised on the reader thread for every adapter event. Handlers must not block.</summary>
    public event Action<string, JsonElement>? EventReceived;

    public DapClient(string? journalPath = null)
    {
        var adapter = new Vb6DebugAdapter(_toAdapter, _fromAdapter, _cts.Token, journalPath);

        // The reader must be running before the adapter can emit its first event.
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "vb6dbg-mcp-dap-reader" };
        _reader.Start();

        _adapterTask = Task.Run(async () =>
        {
            try { await adapter.RunAsync().ConfigureAwait(false); }
            catch { /* the loop ending is all the caller needs to know */ }
        });
    }

    /// <summary>True while the adapter loop is running and the client has not been shut down.</summary>
    public bool IsAlive => Volatile.Read(ref _disposed) == 0 && !_adapterTask.IsCompleted;

    /// <summary>Sends a request and returns a task for its response body. No timeout.</summary>
    public Task<JsonElement> BeginRequest(string command, object? arguments)
    {
        if (!IsAlive)
            return Task.FromException<JsonElement>(new DapException("the vb6dbg adapter is not running"));

        int seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        try
        {
            string json = JsonSerializer.Serialize(new { seq, type = "request", command, arguments });
            lock (_writeLock)
                DapFraming.WriteMessage(_toAdapter, json);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(seq, out _);
            tcs.TrySetException(new DapException($"could not send '{command}' to the adapter: {ex.Message}"));
        }
        return tcs.Task;
    }

    /// <summary>Sends a request and waits for its response, a timeout or cancellation.</summary>
    public async Task<JsonElement> SendRequestAsync(string command, object? arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        var task = BeginRequest(command, arguments);
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new DapException(
                $"the adapter did not answer '{command}' within {timeout.TotalSeconds:0.#}s " +
                "(it may be busy resolving the attach target; see vb6_debug_status)");
        }
    }

    /// <summary>
    /// Ends the session's transport: closes the request pipe (the adapter sees end of stream),
    /// cancels its background work and waits a bounded time for its loop to finish.
    /// Returns true when the adapter loop ended in time.
    /// </summary>
    public async Task<bool> ShutdownAsync(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return _adapterTask.IsCompleted;

        _toAdapter.CompleteWriting();
        try { _cts.Cancel(); } catch { }

        bool ended;
        try
        {
            await _adapterTask.WaitAsync(timeout).ConfigureAwait(false);
            ended = true;
        }
        catch (TimeoutException) { ended = false; }

        _fromAdapter.CompleteWriting();
        _reader.Join(TimeSpan.FromSeconds(2));
        FailPending("the vb6dbg adapter stopped");
        return ended;
    }

    private void ReadLoop()
    {
        try
        {
            while (true)
            {
                string? raw = DapFraming.ReadMessage(_fromAdapter);
                if (raw == null) break;
                try { Dispatch(raw); }
                catch { /* a malformed message must not kill the reader */ }
            }
        }
        catch { /* fall through to cleanup */ }
        FailPending("the vb6dbg adapter stopped");
    }

    private void Dispatch(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

        if (type == "response")
        {
            if (!root.TryGetProperty("request_seq", out var rs) || rs.ValueKind != JsonValueKind.Number || !rs.TryGetInt32(out int requestSeq)) return;
            if (!_pending.TryRemove(requestSeq, out var tcs)) return;

            bool success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            if (success)
            {
                tcs.TrySetResult(root.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null
                    ? body.Clone()
                    : EmptyObject);
            }
            else
            {
                string? message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                string command = root.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "request";
                tcs.TrySetException(new DapException(string.IsNullOrWhiteSpace(message) ? $"'{command}' failed" : message!));
            }
        }
        else if (type == "event")
        {
            string name = root.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
            var body = root.TryGetProperty("body", out var b) ? b.Clone() : EmptyObject;
            try { EventReceived?.Invoke(name, body); }
            catch { /* handlers are best effort */ }
        }
    }

    private void FailPending(string reason)
    {
        foreach (var key in _pending.Keys)
            if (_pending.TryRemove(key, out var tcs))
                tcs.TrySetException(new DapException(reason));
    }
}
