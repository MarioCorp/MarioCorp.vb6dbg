using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vb6Debugger.Runtime.ComPlus;

namespace Vb6Debugger.Mcp;

/// <summary>
/// JSON-RPC message envelope (MCP transport is plain JSON-RPC 2.0).
/// The id is kept as raw JSON so a string or numeric id is echoed back unchanged.
/// </summary>
internal sealed class RpcMessage
{
    public string? jsonrpc { get; set; } = "2.0";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? id { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? method { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? @params { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? result { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? error { get; set; }
}

/// <summary>MCP protocol error codes (spec, Error Codes).</summary>
public static class McpError
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
}

/// <summary>
/// An MCP (Model Context Protocol) server over stdio that lets an AI agent drive a VB6 COM+
/// debug session.
///
/// MCP stdio speaks newline-delimited JSON-RPC (no Content-Length framing). stdout carries MCP
/// messages only.
///
/// The debugger itself is the same DAP adapter the VS Code extension uses, hosted in-process
/// (see DapClient). The vb6_debug_* tools mirror the extension's language-model tools by name
/// and input schema; see ToolCatalog. vb6_debug_invoke is intentionally absent. Three read-only
/// helpers need no session: vb6_list_surrogates, vb6_locate_component, vb6_resolve_pdb.
/// </summary>
public sealed class Vb6McpServer
{
    /// <summary>The MCP protocol revision this server speaks.</summary>
    public const string ProtocolVersion = "2025-06-18";

    /// <summary>The real version of this assembly, reported in the initialize result.</summary>
    public static string ServerVersion { get; } = Vb6Debugger.Core.ProductVersion.Current;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly CancellationToken _ct;
    private readonly ComPlusTargetResolver _resolver = new();
    private readonly DebugTools _tools;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();

    public Vb6McpServer(Stream input, Stream output, CancellationToken ct, string? journalPath = null)
    {
        _input = input;
        _output = output;
        _ct = ct;
        _tools = new DebugTools(journalPath);
    }

    public async Task RunAsync()
    {
        // MCP stdio: each JSON-RPC message is a single line of JSON.
        using var reader = new StreamReader(_input, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        try
        {
            while (!_ct.IsCancellationRequested)
            {
                string? line;
                try { line = await reader.ReadLineAsync(_ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    await SendNotificationAsync("notifications/message", new { level = "error", logger = "vb6dbg", data = ex.Message }).ConfigureAwait(false);
                    break;
                }

                if (line == null) break; // EOF
                line = line.Trim();
                if (line.Length == 0) continue;

                RpcMessage? msg;
                try { msg = JsonSerializer.Deserialize<RpcMessage>(line, Json.Options); }
                catch (JsonException)
                {
                    await SendErrorAsync(NullId(), McpError.ParseError, "invalid JSON-RPC message").ConfigureAwait(false);
                    continue;
                }
                if (msg == null) continue;

                if (msg.method is null)
                {
                    // A response to something we never asked, or garbage.
                    if (msg.id != null && msg.result == null && msg.error == null)
                        await SendErrorAsync(msg.id, McpError.InvalidRequest, "method required").ConfigureAwait(false);
                    continue;
                }

                try { await HandleAsync(msg).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (msg.id != null)
                        await SendErrorAsync(msg.id, McpError.InternalError, ex.Message).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // Client gone or server cancelled: stop waiting tool calls, then detach from any live session.
            foreach (var cts in _inFlight.Values)
            {
                try { cts.Cancel(); } catch { }
            }
            try { await Task.WhenAll(_running.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { }
            await _tools.ShutdownAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(RpcMessage msg)
    {
        switch (msg.method)
        {
            case "initialize":
                await SendResultAsync(msg.id, new
                {
                    protocolVersion = ProtocolVersion,
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "vb6dbg", version = ServerVersion },
                }).ConfigureAwait(false);
                break;

            case "ping":
                await SendResultAsync(msg.id, new { }).ConfigureAwait(false);
                break;

            case "notifications/initialized":
                break;

            case "notifications/cancelled":
                CancelRequest(msg);
                break;

            case "tools/list":
                await SendResultAsync(msg.id, new { tools = ToolCatalog.All() }).ConfigureAwait(false);
                break;

            case "tools/call":
                StartToolCall(msg);
                break;

            default:
                if (msg.id != null) // a notification never gets a reply
                    await SendErrorAsync(msg.id, McpError.MethodNotFound, $"Unknown method: {msg.method}").ConfigureAwait(false);
                break;
        }
    }

    // ------------------------------------------------------------- tool calls

    /// <summary>
    /// Tool calls run as tasks so a long vb6_debug_wait_for_stop does not block ping, cancellation
    /// or other calls (for example vb6_debug_continue while another call waits).
    /// </summary>
    private void StartToolCall(RpcMessage msg)
    {
        string? key = msg.id is { } id ? id.GetRawText() : null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        if (key != null) _inFlight[key] = cts;

        Task? task = null;
        task = Task.Run(async () =>
        {
            try { await HandleToolCallAsync(msg, cts.Token).ConfigureAwait(false); }
            catch { /* never throw out of a tool call */ }
            finally
            {
                if (key != null) _inFlight.TryRemove(key, out _);
                cts.Dispose();
                if (task != null) _running.TryRemove(task, out _);
            }
        });
        _running[task] = 0;
        if (task.IsCompleted) _running.TryRemove(task, out _);
    }

    private void CancelRequest(RpcMessage msg)
    {
        if (msg.@params is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("requestId", out var requestId)
            && _inFlight.TryGetValue(requestId.GetRawText(), out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task HandleToolCallAsync(RpcMessage msg, CancellationToken ct)
    {
        string name = string.Empty;
        JsonElement input = EmptyObject;

        if (msg.@params is { ValueKind: JsonValueKind.Object } p)
        {
            if (p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString() ?? string.Empty;
            if (p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object) input = a;
        }

        object? content;
        bool isError = false;
        try
        {
            content = name switch
            {
                "vb6_list_surrogates" => ListSurrogates(),
                "vb6_locate_component" => await LocateComponentAsync(input, ct).ConfigureAwait(false),
                "vb6_resolve_pdb" => ResolvePdb(input),
                _ when DebugTools.Handles(name) => await _tools.CallAsync(name, input, ct).ConfigureAwait(false),
                _ => throw new ToolException($"unknown tool: {name}"),
            };
        }
        catch (OperationCanceledException)
        {
            return; // cancelled by the client or by shutdown: no response is expected
        }
        catch (Exception ex)
        {
            isError = true;
            content = ex.Message; // plain message
        }

        await SendToolResultAsync(msg.id, content, isError).ConfigureAwait(false);
    }

    // ------------------------------------------------------- read-only helpers

    private static object ListSurrogates()
    {
        var locator = new ComPlusProcessLocator();
        var hosts = locator.GetRunningDllHosts();
        return new
        {
            surrogates = hosts.Select(h => new
            {
                pid = h.ProcessId,
                wow64 = h.IsWow64,
                appId = h.AppId,
                commandLine = h.CommandLine,
                components = h.LoadedModules.Where(m =>
                    m.IndexOf("ComPlus", StringComparison.OrdinalIgnoreCase) >= 0).ToList(),
                modules = h.LoadedModules.Count,
            }).ToList(),
        };
    }

    private async Task<object> LocateComponentAsync(JsonElement input, CancellationToken ct)
    {
        string component = Args.NonEmpty(input, "component") ?? string.Empty;
        if (component.Length == 0)
            throw new ToolException("missing 'component' parameter, e.g. MyComponent.dll");

        int timeoutSec = Args.Int(input, "timeoutSec") ?? 10;
        var hit = timeoutSec <= 0
            ? _resolver.Resolve(component)
            : await _resolver.ResolveWithRetryAsync(component, TimeSpan.FromSeconds(timeoutSec), ct).ConfigureAwait(false);

        if (hit == null)
        {
            return new
            {
                found = false,
                message = $"No live dllhost.exe has '{component}' loaded yet. " +
                          "COM+ surrogates get a random PID at activation time; trigger a client " +
                          "call that activates the component, then retry.",
            };
        }

        return new
        {
            found = true,
            pid = hit.Process.ProcessId,
            wow64 = hit.Process.IsWow64,
            appId = hit.Process.AppId,
            commandLine = hit.Process.CommandLine,
            startedUtc = hit.Process.StartTimeUtcTicks == 0 ? null : new DateTime(hit.Process.StartTimeUtcTicks, DateTimeKind.Utc).ToString("O"),
        };
    }

    private static object ResolvePdb(JsonElement input)
    {
        string pdb = Args.NonEmpty(input, "pdb") ?? string.Empty;
        if (pdb.Length == 0 || !File.Exists(pdb))
            throw new ToolException("pdb file not found");

        var provider = new Vb6Debugger.Symbols.Dia.DiaSymbolProvider();
        try
        {
            provider.Load(pdb, pdb);
            var functions = provider.EnumerateFunctions()
                .Select(f => new { name = f.Name, rva = f.RelativeVirtualAddress, size = f.Size })
                .ToArray();
            return new
            {
                pdb,
                provider = provider.ProviderDll,
                count = functions.Length,
                functions,
            };
        }
        catch (Exception ex)
        {
            throw new ToolException(
                ex.Message + " | This box has no registered DIA engine that understands VB6 PDBs. " +
                "Drop msdia100.dll (VS2010 DIA SDK, redistributable) next to vb6dbg to enable PDB symbols.");
        }
        finally
        {
            provider.Dispose();
        }
    }

    // --------------------------------------------------------------- plumbing

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private static JsonElement NullId() => JsonDocument.Parse("null").RootElement.Clone();

    private Task SendResultAsync(JsonElement? id, object result)
        => id == null ? Task.CompletedTask : WriteAsync(new RpcMessage { id = id, result = Json.ToElement(result) });

    private Task SendErrorAsync(JsonElement? id, int code, string message)
        => WriteAsync(new RpcMessage { id = id ?? NullId(), error = Json.ToElement(new { code, message }) });

    private Task SendNotificationAsync(string method, object? parameters)
        => WriteAsync(new RpcMessage { method = method, @params = parameters == null ? null : Json.ToElement(parameters) });

    /// <summary>
    /// A tool result is one text part holding the JSON of the value (indented, like the
    /// extension). For an error the text is the plain message and isError is true.
    /// </summary>
    private Task SendToolResultAsync(JsonElement? id, object? content, bool isError)
    {
        string text = isError
            ? (content as string ?? "tool failed")
            : JsonSerializer.Serialize(content, Json.Indented);

        var payload = new Dictionary<string, object?>
        {
            ["content"] = new[] { new { type = "text", text } },
        };
        if (isError) payload["isError"] = true;
        return SendResultAsync(id, payload);
    }

    private async Task WriteAsync(RpcMessage msg)
    {
        string json = JsonSerializer.Serialize(msg, Json.Options) + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(bytes).ConfigureAwait(false);
            await _output.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The client closed its end; the read loop will see EOF.
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
