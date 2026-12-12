using System.Diagnostics;
using System.Text.Json;
using Vb6Debugger.Dap;
using Xunit;

namespace Vb6Debugger.Dap.Tests;

/// <summary>
/// A handler failure or a request without "arguments" must always produce a response.
/// Before this was fixed, such a request threw inside the adapter, no response was sent, and
/// the client (VS Code or a Copilot tool) waited until the host cancelled the call.
/// </summary>
public sealed class DapRobustnessTests
{
    private static (Process Server, Func<string, object?, JsonDocument?> Call) StartServer()
    {
        string cli = Path.Combine(AppContext.BaseDirectory, "cli", "vb6dbg.exe");
        var server = Process.Start(new ProcessStartInfo
        {
            FileName = cli,
            Arguments = "serve --dap",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new Xunit.Sdk.XunitException("could not start vb6dbg.exe");

        long seq = 0;
        JsonDocument? Call(string command, object? arguments)
        {
            long id = ++seq;
            var body = arguments == null
                ? (object)new { seq = id, type = "request", command }
                : new { seq = id, type = "request", command, arguments };
            DapFraming.WriteMessage(server.StandardInput.BaseStream, JsonSerializer.Serialize(body));

            var read = Task.Run(() =>
            {
                while (true)
                {
                    string? json = DapFraming.ReadMessage(server.StandardOutput.BaseStream);
                    if (json == null) return null;
                    var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.GetProperty("type").GetString() == "response" &&
                        doc.RootElement.GetProperty("request_seq").GetInt64() == id)
                        return doc;
                }
            });
            return read.Wait(TimeSpan.FromSeconds(20)) ? read.Result : null;
        }

        return (server, Call);
    }

    [Theory]
    [InlineData("vb6/status")]
    [InlineData("vb6/snapshot")]
    [InlineData("vb6/stack")]
    [InlineData("vb6/traces")]
    [InlineData("threads")]
    public void RequestWithoutArguments_GetsAResponse(string command)
    {
        var (server, call) = StartServer();
        try
        {
            Assert.NotNull(call("initialize", new { adapterID = "vb6dbg" }));

            var response = call(command, null);

            Assert.NotNull(response); // null means the adapter never answered
            Assert.Equal(command, response!.RootElement.GetProperty("command").GetString());
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.Dispose();
        }
    }

    /// <summary>
    /// VS Code matches a later "breakpoint changed" event to its breakpoint by id. Before the engine
    /// exists the response used to carry id 0 for every breakpoint, so the breakpoints stayed gray.
    /// The ids must be distinct, non-zero and stable across repeated requests.
    /// </summary>
    [Fact]
    public void SetBreakpoints_BeforeTheEngineExists_ReturnsDistinctStableIds()
    {
        var (server, call) = StartServer();
        try
        {
            Assert.NotNull(call("initialize", new { adapterID = "vb6dbg" }));

            int[] First(string path, int[] lines)
            {
                var response = call("setBreakpoints", new
                {
                    source = new { path },
                    breakpoints = lines.Select(line => new { line }).ToArray(),
                });
                Assert.NotNull(response);
                Assert.True(response!.RootElement.GetProperty("success").GetBoolean());
                return response.RootElement.GetProperty("body").GetProperty("breakpoints").EnumerateArray()
                    .Select(bp => bp.GetProperty("id").GetInt32()).ToArray();
            }

            string classFile = Path.Combine(Path.GetTempPath(), "Vb6dbgIdTest", "Demo.cls");
            int[] ids = First(classFile, new[] { 10, 20 });
            Assert.DoesNotContain(0, ids);
            Assert.Equal(2, ids.Distinct().Count());

            // Same source and lines again (VS Code resends on every edit): identical ids.
            Assert.Equal(ids, First(classFile, new[] { 10, 20 }));

            // A breakpoint elsewhere never reuses an id.
            int[] other = First(Path.Combine(Path.GetTempPath(), "Vb6dbgIdTest", "Other.cls"), new[] { 10 });
            Assert.DoesNotContain(other[0], ids);
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.Dispose();
        }
    }

    /// <summary>
    /// A condition (or logpoint expression) that cannot be parsed is reported unverified with the reason and
    /// is not kept: at run time it would stop on every pass. Valid neighbours are unaffected.
    /// </summary>
    [Fact]
    public void SetBreakpoints_WithAnUnparseableCondition_IsReportedNotInstalled()
    {
        var (server, call) = StartServer();
        try
        {
            Assert.NotNull(call("initialize", new { adapterID = "vb6dbg" }));
            string classFile = Path.Combine(Path.GetTempPath(), "Vb6dbgCondTest", "Demo.cls");
            var response = call("setBreakpoints", new
            {
                source = new { path = classFile },
                breakpoints = new object[]
                {
                    new { line = 10, condition = "n > 3" },
                    new { line = 20, condition = "n >" },
                    new { line = 30, logMessage = "value={Me.}" },
                    new { line = 40 },
                },
            });
            Assert.NotNull(response);
            var results = response!.RootElement.GetProperty("body").GetProperty("breakpoints").EnumerateArray().ToArray();
            Assert.Equal(4, results.Length);
            Assert.False(results[1].GetProperty("verified").GetBoolean());
            Assert.StartsWith("condition error:", results[1].GetProperty("message").GetString());
            Assert.StartsWith("condition error:", results[2].GetProperty("message").GetString());
            Assert.Contains("logpoint expression", results[2].GetProperty("message").GetString());
            Assert.DoesNotContain("condition error", results[0].GetProperty("message").GetString() ?? "");
            Assert.DoesNotContain("condition error", results[3].GetProperty("message").GetString() ?? "");
            // ids stay distinct and keyed by line
            Assert.Equal(4, results.Select(r => r.GetProperty("id").GetInt32()).Distinct().Count());
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.Dispose();
        }
    }

    /// <summary>
    /// Breakpoints requested before the application has activated (no engine yet) are listed by status as
    /// <c>Registered</c>, with the requested line and the reason, and counted as pending in the summary.
    /// </summary>
    [Fact]
    public void Status_ListsRegisteredBreakpoints_BeforeTheEngineExists()
    {
        var (server, call) = StartServer();
        try
        {
            Assert.NotNull(call("initialize", new { adapterID = "vb6dbg" }));
            string classFile = Path.Combine(Path.GetTempPath(), "Vb6dbgRegisteredTest", "Demo.cls");
            Assert.NotNull(call("setBreakpoints", new { source = new { path = classFile }, breakpoints = new[] { new { line = 10 }, new { line = 20 } } }));
            Assert.NotNull(call("setFunctionBreakpoints", new { breakpoints = new[] { new { name = "Demo::Run" } } }));

            var full = call("vb6/status", new { compact = false, breakpoints = "full" })!.RootElement.GetProperty("body");
            var list = full.GetProperty("breakpoints").EnumerateArray().ToArray();
            Assert.Equal(3, list.Length);
            Assert.All(list, bp =>
            {
                Assert.Equal("Registered", bp.GetProperty("state").GetString());
                Assert.False(bp.GetProperty("verified").GetBoolean());
                Assert.Contains("binds when the COM+ application activates", bp.GetProperty("pendingReason").GetString());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, bp.GetProperty("rva").ValueKind);
            });
            Assert.Equal(new[] { 10, 20 }, list.Where(bp => bp.GetProperty("kind").GetString() == "Source")
                .Select(bp => bp.GetProperty("requestedLine").GetInt32()).OrderBy(n => n).ToArray());
            Assert.Equal("Demo::Run", list.Single(bp => bp.GetProperty("kind").GetString() == "Function").GetProperty("functionName").GetString());

            var counts = call("vb6/status", new { compact = true, breakpoints = "summary" })!.RootElement
                .GetProperty("body").GetProperty("breakpointSummary");
            Assert.Equal(3, counts.GetProperty("count").GetInt32());
            Assert.Equal(3, counts.GetProperty("pending").GetInt32());
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.Dispose();
        }
    }

    /// <summary>A poll asks for the summary; the default stays the full list (scripts and the extension read it).</summary>
    [Fact]
    public void Status_BreakpointsSummary_ReplacesTheListOnRequest()
    {
        var (server, call) = StartServer();
        try
        {
            Assert.NotNull(call("initialize", new { adapterID = "vb6dbg" }));
            var full = call("vb6/status", new { compact = true })!.RootElement.GetProperty("body");
            Assert.Equal(System.Text.Json.JsonValueKind.Array, full.GetProperty("breakpoints").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, full.GetProperty("breakpointSummary").ValueKind);

            var summary = call("vb6/status", new { compact = true, breakpoints = "summary" })!.RootElement.GetProperty("body");
            Assert.Equal(System.Text.Json.JsonValueKind.Null, summary.GetProperty("breakpoints").ValueKind);
            var counts = summary.GetProperty("breakpointSummary");
            Assert.Equal(0, counts.GetProperty("count").GetInt32());
            Assert.Equal(0, counts.GetProperty("pending").GetInt32());
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.Dispose();
        }
    }

    [Fact]
    public void SetFunctionBreakpoints_ReturnIds()
    {
        var (server, call) = StartServer();
        try
        {
            Assert.NotNull(call("initialize", new { adapterID = "vb6dbg" }));
            var response = call("setFunctionBreakpoints", new { breakpoints = new[] { new { name = "Demo::Run" } } });
            Assert.NotNull(response);
            int id = response!.RootElement.GetProperty("body").GetProperty("breakpoints")[0].GetProperty("id").GetInt32();
            Assert.NotEqual(0, id);
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.Dispose();
        }
    }
}
