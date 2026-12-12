using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Vb6Debugger.Mcp;

namespace Vb6Debugger.Mcp.Tests;

/// <summary>
/// Runs a real <see cref="Vb6McpServer"/> over in-memory anonymous pipes (newline-delimited
/// JSON-RPC, like stdio). Nothing here touches a live target.
/// </summary>
internal sealed class McpServerHarness : IAsyncDisposable
{
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.Out);
    private readonly AnonymousPipeClientStream _serverIn;
    private readonly AnonymousPipeServerStream _fromServer = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream _serverOut;
    private readonly StreamReader _reader;
    private readonly CancellationTokenSource _cts = new();
    private int _nextId;

    public Task ServerTask { get; }

    public McpServerHarness()
    {
        _serverIn = new AnonymousPipeClientStream(PipeDirection.In, _toServer.ClientSafePipeHandle);
        _serverOut = new AnonymousPipeClientStream(PipeDirection.Out, _fromServer.ClientSafePipeHandle);
        _reader = new StreamReader(_fromServer, new UTF8Encoding(false));

        var server = new Vb6McpServer(_serverIn, _serverOut, _cts.Token);
        ServerTask = Task.Run(server.RunAsync);
    }

    public async Task SendRawLineAsync(string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _toServer.WriteAsync(bytes);
        await _toServer.FlushAsync();
    }

    public Task SendAsync(object message) => SendRawLineAsync(JsonSerializer.Serialize(message));

    /// <summary>Reads the next message from the server, failing the test after a timeout.</summary>
    public async Task<JsonElement> ReadAsync()
    {
        using var timeout = new CancellationTokenSource(ReplyTimeout);
        string? line = await _reader.ReadLineAsync(timeout.Token);
        if (line == null) throw new InvalidOperationException("server closed its output");
        return JsonDocument.Parse(line).RootElement.Clone();
    }

    /// <summary>Sends a request and reads messages until the response with the matching id arrives.</summary>
    public async Task<JsonElement> RequestAsync(string method, object? parameters = null)
    {
        int id = Interlocked.Increment(ref _nextId);
        await SendAsync(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        });
        while (true)
        {
            var msg = await ReadAsync();
            if (msg.TryGetProperty("id", out var got) && got.ValueKind == JsonValueKind.Number && got.GetInt32() == id)
                return msg;
        }
    }

    /// <summary>Calls a tool and returns its MCP result object (the "result" of the response).</summary>
    public async Task<JsonElement> CallToolAsync(string name, object? arguments = null)
    {
        var args = arguments ?? new { };
        var response = await RequestAsync("tools/call", new { name, arguments = args });
        return response.GetProperty("result");
    }

    public static bool IsError(JsonElement toolResult)
        => toolResult.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;

    public static string Text(JsonElement toolResult)
        => toolResult.GetProperty("content")[0].GetProperty("text").GetString() ?? "";

    /// <summary>Parses the JSON document carried in the result's text part.</summary>
    public static JsonElement Payload(JsonElement toolResult)
        => JsonDocument.Parse(Text(toolResult)).RootElement.Clone();

    public async ValueTask DisposeAsync()
    {
        try { _toServer.Dispose(); } catch { }
        try { await ServerTask.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch { _cts.Cancel(); }
        _cts.Dispose();
        _reader.Dispose();
        _fromServer.Dispose();
        _serverIn.Dispose();
        _serverOut.Dispose();
    }
}
