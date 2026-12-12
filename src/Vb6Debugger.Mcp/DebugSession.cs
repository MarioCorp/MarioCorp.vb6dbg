using System.Text.Json;

namespace Vb6Debugger.Mcp;

/// <summary>Arguments of the attach request that starts a session.</summary>
internal sealed record AttachOptions(
    string? ComPlusApplication,
    string? ApplicationId,
    string? Component,
    string? SymbolSearchPath,
    JsonElement? SourceFileMap,
    int TimeoutSec,
    int? MaxStopSeconds = null,
    string? ArrayPreview = null);

/// <summary>
/// One debug session: an in-process DAP adapter, the client talking to it and the recorder that
/// keeps its stops and trace lines. The MCP server holds at most one at a time.
/// </summary>
internal sealed class DebugSession
{
    private static readonly TimeSpan InitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AttachWait = TimeSpan.FromSeconds(20);

    private readonly Task<JsonElement> _attachTask;
    private string? _attachError;

    public DapClient Client { get; }
    public SessionRecorder Recorder { get; }

    public bool IsAlive => Client.IsAlive;


    /// <summary>Set when the attach request failed after start returned (it was still resolving).</summary>
    public string? AttachError => Volatile.Read(ref _attachError);

    /// <summary>True while the attach request has not been answered yet.</summary>
    public bool AttachPending { get; private set; }

    private DebugSession(DapClient client, SessionRecorder recorder, Task<JsonElement> attachTask)
    {
        Client = client;
        Recorder = recorder;
        _attachTask = attachTask;
    }

    /// <summary>
    /// Starts the adapter and runs the same sequence VS Code does: initialize, attach, then the
    /// buffered breakpoints, then configurationDone. The adapter handles requests one at a time,
    /// so the requests are queued back to back.
    /// </summary>
    public static async Task<(DebugSession Session, string? Note)> StartAsync(
        AttachOptions options, BreakpointRegistry breakpoints, string? journalPath, CancellationToken ct)
    {
        var recorder = new SessionRecorder();
        var client = new DapClient(journalPath);
        DebugSession? session = null;
        try
        {
            client.EventReceived += (name, body) => OnEvent(client, recorder, name, body);

            await client.SendRequestAsync("initialize", new
            {
                clientID = "vb6dbg-mcp",
                clientName = "vb6dbg MCP server",
                adapterID = "vb6dbg",
                linesStartAt1 = true,
                columnsStartAt1 = true,
                pathFormat = "path",
                supportsRunInTerminalRequest = false,
            }, InitTimeout, ct).ConfigureAwait(false);

            var attachArgs = new Dictionary<string, object?>
            {
                ["type"] = "vb6dbg",
                ["request"] = "attach",
                ["name"] = "VB6 COM+ (MCP)",
                ["timeoutSec"] = options.TimeoutSec,
            };
            if (!string.IsNullOrEmpty(options.ComPlusApplication)) attachArgs["comPlusApplication"] = options.ComPlusApplication;
            if (!string.IsNullOrEmpty(options.ApplicationId)) attachArgs["applicationId"] = options.ApplicationId;
            if (!string.IsNullOrEmpty(options.Component)) attachArgs["component"] = options.Component;
            if (!string.IsNullOrEmpty(options.SymbolSearchPath)) attachArgs["symbolSearchPath"] = options.SymbolSearchPath;
            if (options.SourceFileMap is { ValueKind: JsonValueKind.Object } map) attachArgs["sourceFileMap"] = map;
            // Reading the target's variables is the purpose of the tool, so arrays show their first elements by default.
            // "bounds" is an opt-out for someone who wants only type and bounds in the summary.
            attachArgs["arrayPreview"] = options.ArrayPreview == "bounds" ? "bounds" : "values";
            // The adapter continues a stop that outlives this limit (so VS Code and Copilot get the same safety net).
            if (options.MaxStopSeconds is { } stopLimit) attachArgs["maxStopSeconds"] = stopLimit;

            var attachTask = client.BeginRequest("attach", attachArgs);
            session = new DebugSession(client, recorder, attachTask) { AttachPending = true };

            // Queue the buffered breakpoints and configurationDone behind attach.
            var queued = new List<Task<JsonElement>>();
            foreach (string file in breakpoints.Files())
            {
                var specs = breakpoints.ForFile(file);
                if (specs.Count > 0)
                    queued.Add(client.BeginRequest("setBreakpoints", BreakpointRegistry.SourceArguments(file, specs)));
            }
            var functions = breakpoints.Functions();
            if (functions.Count > 0)
                queued.Add(client.BeginRequest("setFunctionBreakpoints", BreakpointRegistry.FunctionArguments(functions)));
            queued.Add(client.BeginRequest("configurationDone", new { }));

            // Wait for attach: quick when the application name is given, but it can block for the
            // whole timeout when only a component is given and nothing is running yet.
            string? note = null;
            try
            {
                await attachTask.WaitAsync(AttachWait, ct).ConfigureAwait(false);
                session.AttachPending = false;
            }
            catch (TimeoutException)
            {
                note = $"attach is still resolving the target (up to {options.TimeoutSec}s); breakpoints are queued and bind when it completes. " +
                       "Trigger the client call, then use vb6_debug_wait_for_stop.";
                session.ObserveAttach();
            }

            if (!session.AttachPending)
            {
                // The queued requests are answered once the adapter works through them.
                try { await Task.WhenAll(queued).WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
                catch (TimeoutException) { note = "breakpoint replay is still in progress"; }
                catch (OperationCanceledException) { throw; }
                catch { /* a rejected breakpoint is reported through status.breakpoints */ }
            }
            else
            {
                foreach (var t in queued) _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }

            return (session, note);
        }
        catch
        {
            // Includes a failed attach: do not leave an adapter behind.
            await TearDownAsync(client, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Records a late attach failure so vb6_debug_status can report it.</summary>
    private void ObserveAttach()
    {
        _ = _attachTask.ContinueWith(t =>
        {
            AttachPending = false;
            if (t.IsFaulted)
                Volatile.Write(ref _attachError, t.Exception!.GetBaseException().Message);
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Detaches the debugger (vb6/stop), closes the pipes and waits a bounded time for the adapter
    /// loop to finish. Never throws.
    /// </summary>
    public async Task<(bool Detached, bool LoopEnded, string? Message)> StopAsync(TimeSpan detachTimeout, TimeSpan loopTimeout)
    {
        bool detached = false;
        string? message = null;
        try
        {
            await Client.SendRequestAsync("vb6/stop", new { }, detachTimeout).ConfigureAwait(false);
            detached = true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
        }
        bool ended = await Client.ShutdownAsync(loopTimeout).ConfigureAwait(false);
        return (detached, ended, message);
    }

    /// <summary>Asks the adapter to detach and tears the transport down. Never throws.</summary>
    private static async Task TearDownAsync(DapClient client, TimeSpan timeout)
    {
        try { await client.SendRequestAsync("vb6/stop", new { }, TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { }
        try { await client.ShutdownAsync(timeout).ConfigureAwait(false); }
        catch { }
    }

    private static void OnEvent(DapClient client, SessionRecorder recorder, string name, JsonElement body)
    {
        if (name == "stopped")
        {
            int stopSequence = recorder.RecordStop(body);
            // Not awaited: the stop is recorded even when the snapshot fails (the target may already have resumed).
            _ = client.SendRequestAsync("vb6/snapshot", new { maxFrames = 64 }, TimeSpan.FromSeconds(20)).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) recorder.StoreSnapshot(stopSequence, t.Result);
            }, TaskScheduler.Default);
        }
        else if (name == "output"
            && body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("vb6Trace", out var trace))
        {
            string? output = body.TryGetProperty("output", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            recorder.RecordTrace(trace, output);
        }
    }
}
