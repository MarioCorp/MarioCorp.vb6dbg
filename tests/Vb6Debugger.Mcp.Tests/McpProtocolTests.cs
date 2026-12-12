using System.Text.Json;
using Xunit;

namespace Vb6Debugger.Mcp.Tests;

public class McpProtocolTests
{
    /// <summary>Tool names of the VS Code extension's language-model tools that the MCP server must offer.</summary>
    private static readonly string[] ExtensionTools =
    {
        "vb6_debug_doctor", "vb6_debug_start", "vb6_debug_status", "vb6_debug_set_breakpoints",
        "vb6_debug_clear_breakpoints", "vb6_debug_trace", "vb6_debug_trace_read", "vb6_debug_wait_for_stop",
        "vb6_debug_snapshot", "vb6_debug_step", "vb6_debug_continue", "vb6_debug_stop",
        "vb6_debug_stack", "vb6_debug_scopes", "vb6_debug_variables", "vb6_debug_evaluate",
    };

    private static readonly string[] HelperTools =
    {
        "vb6_list_surrogates", "vb6_locate_component", "vb6_resolve_pdb",
    };

    private static readonly string[] RemovedTools =
    {
        "vb6_start_debug_session", "vb6_set_breakpoint", "vb6_continue", "vb6_stop_debug_session",
        "vb6_debug_invoke", "vb6_debug_invoke_result",
    };

    private static async Task<List<JsonElement>> ListToolsAsync(McpServerHarness h)
    {
        var response = await h.RequestAsync("tools/list");
        return response.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
    }

    [Fact]
    public async Task Initialize_ReturnsProtocolVersionAndServerInfo()
    {
        await using var h = new McpServerHarness();
        var response = await h.RequestAsync("initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1" },
        });

        var result = response.GetProperty("result");
        Assert.Equal(Vb6McpServer.ProtocolVersion, result.GetProperty("protocolVersion").GetString());
        Assert.Equal("2025-06-18", Vb6McpServer.ProtocolVersion);
        Assert.True(result.GetProperty("capabilities").TryGetProperty("tools", out _));

        var info = result.GetProperty("serverInfo");
        Assert.Equal("vb6dbg", info.GetProperty("name").GetString());
        string? version = info.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Equal(Vb6McpServer.ServerVersion, version);
        Assert.NotEqual("0.1.0", version);
    }

    [Fact]
    public async Task ToolsList_HasUniqueNamesAndEveryExtensionToolExceptInvoke()
    {
        await using var h = new McpServerHarness();
        var tools = await ListToolsAsync(h);
        var names = tools.Select(t => t.GetProperty("name").GetString()!).ToList();

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        foreach (string expected in ExtensionTools.Concat(HelperTools))
            Assert.Contains(expected, names);
        foreach (string removed in RemovedTools)
            Assert.DoesNotContain(removed, names);
        Assert.Equal(ExtensionTools.Length + HelperTools.Length, names.Count);
    }

    [Fact]
    public async Task ToolsList_EveryToolHasDescriptionAndAnObjectInputSchema()
    {
        await using var h = new McpServerHarness();
        foreach (var tool in await ListToolsAsync(h))
        {
            string name = tool.GetProperty("name").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()), name);

            var schema = tool.GetProperty("inputSchema");
            Assert.Equal(JsonValueKind.Object, schema.ValueKind);
            Assert.Equal("object", schema.GetProperty("type").GetString());
            if (schema.TryGetProperty("properties", out var props))
                Assert.Equal(JsonValueKind.Object, props.ValueKind);
            if (schema.TryGetProperty("required", out var required))
                foreach (var r in required.EnumerateArray())
                    Assert.True(schema.GetProperty("properties").TryGetProperty(r.GetString()!, out _), $"{name}: required '{r}' not in properties");
        }
    }

    [Fact]
    public async Task Ping_AndUnknownMethod_AreAnswered()
    {
        await using var h = new McpServerHarness();
        var ping = await h.RequestAsync("ping");
        Assert.True(ping.TryGetProperty("result", out _));

        var unknown = await h.RequestAsync("no/such/method");
        Assert.Equal(-32601, unknown.GetProperty("error").GetProperty("code").GetInt32());

        // Still alive.
        Assert.True((await h.RequestAsync("ping")).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task ToolsCall_UnknownTool_IsErrorAndLoopContinues()
    {
        await using var h = new McpServerHarness();
        var result = await h.CallToolAsync("vb6_does_not_exist");
        Assert.True(McpServerHarness.IsError(result));
        Assert.Contains("unknown tool", McpServerHarness.Text(result));

        // The removed invoke tool must behave as unknown.
        var invoke = await h.CallToolAsync("vb6_debug_invoke", new { progId = "MyApp.Customer", method = "Run" });
        Assert.True(McpServerHarness.IsError(invoke));
        Assert.Contains("unknown tool", McpServerHarness.Text(invoke));

        Assert.True((await h.RequestAsync("ping")).TryGetProperty("result", out _));
        Assert.False(h.ServerTask.IsCompleted);
    }

    [Fact]
    public async Task ToolsCall_MissingNameOrMalformedArguments_IsErrorAndLoopContinues()
    {
        await using var h = new McpServerHarness();

        // No tool name at all.
        var noName = await h.RequestAsync("tools/call", new { });
        Assert.True(McpServerHarness.IsError(noName.GetProperty("result")));

        // "arguments" is not an object: treated as no arguments, so the required fields are missing.
        var badArgs = await h.RequestAsync("tools/call", new { name = "vb6_debug_evaluate", arguments = "not-an-object" });
        Assert.True(McpServerHarness.IsError(badArgs.GetProperty("result")));

        // Wrong value type for a required integer.
        var badType = await h.CallToolAsync("vb6_debug_scopes", new { frameId = new { nested = true } });
        Assert.True(McpServerHarness.IsError(badType));

        // A line that is not JSON at all gets a parse error and the loop goes on.
        await h.SendRawLineAsync("{ this is not json");
        var parseError = await h.ReadAsync();
        Assert.Equal(-32700, parseError.GetProperty("error").GetProperty("code").GetInt32());

        Assert.True((await h.RequestAsync("ping")).TryGetProperty("result", out _));
        Assert.False(h.ServerTask.IsCompleted);
    }

    [Theory]
    [InlineData("vb6_debug_evaluate", "{}")]
    [InlineData("vb6_debug_evaluate", "{\"expression\":\"x\"}")]
    [InlineData("vb6_debug_scopes", "{}")]
    [InlineData("vb6_debug_variables", "{}")]
    [InlineData("vb6_debug_set_breakpoints", "{}")]
    [InlineData("vb6_debug_trace", "{\"file\":\"C:\\\\x\\\\MyApp.Customer.cls\"}")]
    [InlineData("vb6_debug_doctor", "{}")]
    [InlineData("vb6_debug_start", "{}")]
    [InlineData("vb6_locate_component", "{}")]
    [InlineData("vb6_resolve_pdb", "{}")]
    public async Task ToolsCall_MissingRequiredField_IsErrorWithPlainMessage(string tool, string argsJson)
    {
        await using var h = new McpServerHarness();
        using var args = JsonDocument.Parse(argsJson);
        var result = await h.CallToolAsync(tool, args.RootElement.Clone());

        Assert.True(McpServerHarness.IsError(result), tool);
        string text = McpServerHarness.Text(result);
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.DoesNotContain("Exception", text);
        Assert.False(h.ServerTask.IsCompleted);
    }

    [Fact]
    public async Task NoSession_StatusAndStack_ReturnAClearNonThrowingError()
    {
        await using var h = new McpServerHarness();
        foreach (string tool in new[] { "vb6_debug_status", "vb6_debug_stack", "vb6_debug_continue" })
        {
            var result = await h.CallToolAsync(tool);
            Assert.True(McpServerHarness.IsError(result), tool);
            Assert.Contains("no active vb6dbg debug session", McpServerHarness.Text(result));
        }
        Assert.False(h.ServerTask.IsCompleted);
    }

    [Fact]
    public async Task NoSession_SnapshotAndWaitForStop_ReturnRecordedFalseResults()
    {
        await using var h = new McpServerHarness();

        var snapshot = await h.CallToolAsync("vb6_debug_snapshot");
        Assert.False(McpServerHarness.IsError(snapshot));
        var snap = McpServerHarness.Payload(snapshot);
        Assert.False(snap.GetProperty("recorded").GetBoolean());
        Assert.Contains("no active vb6dbg session", snap.GetProperty("note").GetString());

        var wait = await h.CallToolAsync("vb6_debug_wait_for_stop", new { timeoutSec = 1 });
        Assert.False(McpServerHarness.IsError(wait));
        var w = McpServerHarness.Payload(wait);
        Assert.Equal("session-ended", w.GetProperty("outcome").GetString());
        Assert.False(w.GetProperty("recorded").GetBoolean());

        var trace = await h.CallToolAsync("vb6_debug_trace_read");
        var t = McpServerHarness.Payload(trace);
        Assert.Equal(0, t.GetProperty("count").GetInt32());
        Assert.False(t.GetProperty("recorded").GetBoolean());
    }

    [Fact]
    public async Task Stop_CalledTwiceWithoutASession_IsSafe()
    {
        await using var h = new McpServerHarness();
        for (int i = 0; i < 2; i++)
        {
            var result = await h.CallToolAsync("vb6_debug_stop");
            Assert.True(McpServerHarness.IsError(result));
            Assert.Contains("no active vb6dbg debug session", McpServerHarness.Text(result));
        }
        Assert.True((await h.RequestAsync("ping")).TryGetProperty("result", out _));
        Assert.False(h.ServerTask.IsCompleted);
    }

    [Fact]
    public async Task ClosingInput_EndsTheServerLoopCleanly()
    {
        var h = new McpServerHarness();
        Assert.True((await h.RequestAsync("ping")).TryGetProperty("result", out _));
        await h.DisposeAsync();
        Assert.True(h.ServerTask.IsCompletedSuccessfully);
    }
}
