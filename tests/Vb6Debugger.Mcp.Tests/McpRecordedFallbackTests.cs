using System.Text.Json;
using Xunit;

namespace Vb6Debugger.Mcp.Tests;

/// <summary>
/// The recorder outlives a session: with no live session, snapshot, wait_for_stop and
/// trace_read answer from what was recorded. The recorder is driven through its internal API.
/// </summary>
public class McpRecordedFallbackTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Payload(object? value) => Parse(JsonSerializer.Serialize(value, Json.Indented));

    private static (DebugTools Tools, SessionRecorder Recorder) NewToolsWithRecorder()
    {
        var recorder = new SessionRecorder();
        var tools = new DebugTools();
        tools.UseRecorder(recorder);
        return (tools, recorder);
    }

    private static JsonElement Args(string json = "{}") => Parse(json);

    [Fact]
    public async Task Snapshot_AfterARecordedStop_UsesTheRecordedSnapshot()
    {
        var (tools, recorder) = NewToolsWithRecorder();
        int seq = recorder.RecordStop(Parse("{\"reason\":\"breakpoint\",\"threadId\":7}"));
        recorder.StoreSnapshot(seq, Parse("{\"state\":\"stopped\",\"frames\":[{\"name\":\"MyApp.Customer.Run\",\"line\":3}]}"));

        var result = Payload(await tools.CallAsync("vb6_debug_snapshot", Args(), CancellationToken.None));

        Assert.True(result.GetProperty("recorded").GetBoolean());
        Assert.Equal(seq, result.GetProperty("stopSequence").GetInt32());
        Assert.Equal("stopped", result.GetProperty("state").GetString());
        Assert.Equal("MyApp.Customer.Run", result.GetProperty("frames")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Snapshot_WithRecordedStopButNoStoredSnapshot_SaysNothingWasRecorded()
    {
        var (tools, recorder) = NewToolsWithRecorder();
        recorder.RecordStop(Parse("{\"reason\":\"step\"}"));

        var result = Payload(await tools.CallAsync("vb6_debug_snapshot", Args(), CancellationToken.None));
        Assert.False(result.GetProperty("recorded").GetBoolean());
    }

    [Fact]
    public async Task WaitForStop_UsesTheRecordedStop_AndHonoursAfterStopSequence()
    {
        var (tools, recorder) = NewToolsWithRecorder();
        int first = recorder.RecordStop(Parse("{\"reason\":\"breakpoint\",\"threadId\":1}"));
        recorder.StoreSnapshot(first, Parse("{\"marker\":\"first\"}"));
        int second = recorder.RecordStop(Parse("{\"reason\":\"step\",\"threadId\":1}"));
        recorder.StoreSnapshot(second, Parse("{\"marker\":\"second\"}"));

        // Without afterStopSequence the current (latest) stop counts.
        var latest = Payload(await tools.CallAsync("vb6_debug_wait_for_stop", Args("{\"timeoutSec\":1}"), CancellationToken.None));
        Assert.Equal("stopped", latest.GetProperty("outcome").GetString());
        Assert.True(latest.GetProperty("recorded").GetBoolean());
        Assert.Equal(second, latest.GetProperty("stop").GetProperty("stopSequence").GetInt32());
        Assert.Equal("step", latest.GetProperty("stop").GetProperty("reason").GetString());
        Assert.Equal("second", latest.GetProperty("snapshot").GetProperty("marker").GetString());

        // A stop newer than the first one is the second one.
        var afterFirst = Payload(await tools.CallAsync("vb6_debug_wait_for_stop", Args($"{{\"afterStopSequence\":{first}}}"), CancellationToken.None));
        Assert.Equal("stopped", afterFirst.GetProperty("outcome").GetString());
        Assert.Equal(second, afterFirst.GetProperty("stop").GetProperty("stopSequence").GetInt32());

        // Nothing newer than the last stop: the session ended without another stop.
        var afterLast = Payload(await tools.CallAsync("vb6_debug_wait_for_stop", Args($"{{\"afterStopSequence\":{second}}}"), CancellationToken.None));
        Assert.Equal("session-ended", afterLast.GetProperty("outcome").GetString());
        Assert.True(afterLast.GetProperty("recorded").GetBoolean());
        Assert.Equal(second, afterLast.GetProperty("lastStop").GetProperty("stopSequence").GetInt32());
    }

    [Fact]
    public async Task TraceRead_UsesRecordedLines_AndAfterSequenceFilters()
    {
        var (tools, recorder) = NewToolsWithRecorder();
        recorder.RecordTrace(Parse("{\"sequence\":1,\"breakpointId\":5,\"threadId\":1}"), "total=1\r\n");
        recorder.RecordTrace(Parse("{\"sequence\":2,\"breakpointId\":5,\"threadId\":1}"), "total=2\n");
        recorder.RecordTrace(Parse("{\"sequence\":2,\"breakpointId\":5,\"threadId\":1}"), "duplicate sequence is skipped");
        recorder.RecordTrace(Parse("{\"sequence\":3}"), "total=3");

        var all = Payload(await tools.CallAsync("vb6_debug_trace_read", Args(), CancellationToken.None));
        Assert.True(all.GetProperty("recorded").GetBoolean());
        Assert.Equal(3, all.GetProperty("count").GetInt32());
        Assert.Equal(3, all.GetProperty("lastSequence").GetInt64());
        var messages = all.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()).ToArray();
        Assert.Equal(new[] { "total=1", "total=2", "total=3" }, messages);

        var tail = Payload(await tools.CallAsync("vb6_debug_trace_read", Args("{\"afterSequence\":2,\"clear\":true}"), CancellationToken.None));
        Assert.Equal(1, tail.GetProperty("count").GetInt32());
        Assert.Equal("total=3", tail.GetProperty("entries")[0].GetProperty("message").GetString());
        // clear only affects the live buffer; recorded lines remain.
        Assert.True(tail.TryGetProperty("note", out _));
        Assert.Equal(3, Payload(await tools.CallAsync("vb6_debug_trace_read", Args(), CancellationToken.None)).GetProperty("count").GetInt32());
    }

    [Fact]
    public void Recorder_IsBounded_ToTwoHundredStopsAndAThousandTraces()
    {
        var recorder = new SessionRecorder();
        for (int i = 0; i < SessionRecorder.MaxStops + 25; i++)
            recorder.RecordStop(Parse("{\"reason\":\"step\"}"));
        for (int i = 1; i <= SessionRecorder.MaxTraces + 25; i++)
            recorder.RecordTrace(Parse($"{{\"sequence\":{i}}}"), $"line {i}");

        Assert.Equal(200, SessionRecorder.MaxStops);
        Assert.Equal(1000, SessionRecorder.MaxTraces);
        Assert.Equal(SessionRecorder.MaxStops + 25, recorder.LatestStop()!.StopSequence);
        // The oldest stops fell out; the first retained one is 26.
        Assert.Equal(26, recorder.StopAfter(0)!.StopSequence);
        var traces = recorder.TracesAfter(0);
        Assert.Equal(SessionRecorder.MaxTraces, traces.Count);
        Assert.Equal(26, traces[0].Sequence);
        Assert.Equal(SessionRecorder.MaxTraces + 25, recorder.LastTraceSequence);
    }

    [Fact]
    public async Task ARecordedSession_IsReplacedByTheNextRecorder()
    {
        var (tools, recorder) = NewToolsWithRecorder();
        recorder.RecordTrace(Parse("{\"sequence\":1}"), "old");

        tools.UseRecorder(new SessionRecorder());
        var result = Payload(await tools.CallAsync("vb6_debug_trace_read", Args(), CancellationToken.None));
        Assert.Equal(0, result.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Stop_CalledTwiceAfterARecordedSession_IsSafeAndKeepsTheRecording()
    {
        var (tools, recorder) = NewToolsWithRecorder();
        int seq = recorder.RecordStop(Parse("{\"reason\":\"breakpoint\"}"));
        recorder.StoreSnapshot(seq, Parse("{\"marker\":\"kept\"}"));

        for (int i = 0; i < 2; i++)
        {
            var ex = await Assert.ThrowsAsync<ToolException>(() => tools.CallAsync("vb6_debug_stop", Args(), CancellationToken.None));
            Assert.Contains("no active", ex.Message);
        }
        await tools.ShutdownAsync();
        await tools.ShutdownAsync();

        var snapshot = Payload(await tools.CallAsync("vb6_debug_snapshot", Args(), CancellationToken.None));
        Assert.True(snapshot.GetProperty("recorded").GetBoolean());
        Assert.Equal("kept", snapshot.GetProperty("marker").GetString());
    }
}
