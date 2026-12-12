using System.Text.Json;
using Vb6Debugger.Mcp;
using Xunit;

namespace Vb6Debugger.Mcp.Tests;

public sealed class ResponseShapingTests
{
    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    private static JsonElement Snapshot(int meMembers) => Json(new
    {
        state = "stopped",
        frames = new[] { new { name = "C::M", line = 10 } },
        meType = "C",
        meVariablesReference = 7,
        me = Enumerable.Range(0, meMembers).Select(i => new { name = $"m_{i:D3}", value = "x", variablesReference = 0 }).ToArray(),
        arguments = new[] { new { name = "cn" } },
        locals = Array.Empty<object>(),
    });

    [Fact]
    public void LargeMe_IsReturnedWhole_ByDefault()
    {
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.ShapeSnapshot(Snapshot(98), Array.Empty<string>(), null));
        Assert.Equal(98, shaped.GetProperty("me").GetArrayLength());
        Assert.False(shaped.TryGetProperty("meNote", out _)); // nothing was left out, so nothing to explain
        Assert.Equal(7, shaped.GetProperty("meVariablesReference").GetInt32());
        Assert.Equal("C::M", shaped.GetProperty("frames")[0].GetProperty("name").GetString());
        Assert.Equal(1, shaped.GetProperty("arguments").GetArrayLength());
    }

    [Fact]
    public void MaxMembers_TrimsOnRequest_AndSaysWhatWasLeftOut()
    {
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.ShapeSnapshot(Snapshot(98), Array.Empty<string>(), 20));
        Assert.Equal(20, shaped.GetProperty("me").GetArrayLength());
        Assert.Equal(98, shaped.GetProperty("meMemberCount").GetInt32());
        Assert.Contains("98", shaped.GetProperty("meNote").GetString());
    }

    [Fact]
    public void SmallMe_IsLeftAlone_WithoutANote()
    {
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.ShapeSnapshot(Snapshot(5), Array.Empty<string>(), null));
        Assert.Equal(5, shaped.GetProperty("me").GetArrayLength());
        Assert.False(shaped.TryGetProperty("meNote", out _));
    }

    [Fact]
    public void MaxMembers_AndNameFilters_Work()
    {
        Assert.Equal(50, JsonSerializer.SerializeToElement(ResponseShaping.ShapeSnapshot(Snapshot(98), Array.Empty<string>(), 50)).GetProperty("me").GetArrayLength());
        Assert.Equal(5000, ResponseShaping.MaxMembersLimit);

        var byName = JsonSerializer.SerializeToElement(ResponseShaping.ShapeSnapshot(Snapshot(98), new[] { "M_003", "m_01*" }, null));
        var names = byName.GetProperty("me").EnumerateArray().Select(m => m.GetProperty("name").GetString()).ToArray();
        Assert.Equal(11, names.Length);            // m_003 + m_010..m_019
        Assert.Contains("m_003", names);
        Assert.Contains("m_019", names);
    }

    [Fact]
    public void SnapshotWithoutMe_PassesThrough()
    {
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.ShapeSnapshot(Json(new { state = "running" }), Array.Empty<string>(), null));
        Assert.Equal("running", shaped.GetProperty("state").GetString());
    }

    private static JsonElement Status() => Json(new
    {
        breakpoints = new object[]
        {
            new { kind = "Source", sourceFile = @"C:\src\A.cls", sourceLine = 10, requestedLine = 10, verified = true },
            new { kind = "Source", sourceFile = @"C:\src\A.cls", sourceLine = 20, requestedLine = 20, verified = false },
            new { kind = "Source", sourceFile = @"C:\src\B.cls", sourceLine = 10, requestedLine = 10, verified = true },
            new { kind = "Function", functionName = "C::M", verified = true },
            new { kind = "Function", functionName = "C::Other", verified = false },
        },
    });

    [Fact]
    public void OnlyTouchedBreakpoints_AreReturned_WithACountOfTheRest()
    {
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.TouchedBreakpoints(
            Status(), new[] { "C:/src/a.cls" }, new[] { 10 }, new[] { "c::m" }, all: false));
        Assert.Equal(2, shaped.GetProperty("touched").GetArrayLength());
        var others = shaped.GetProperty("otherBreakpoints");
        Assert.Equal(3, others.GetProperty("count").GetInt32());
        Assert.Equal(2, others.GetProperty("pending").GetInt32());
    }

    [Fact]
    public void AllBreakpointsFlag_ReturnsTheFullList()
    {
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.TouchedBreakpoints(
            Status(), new[] { @"C:\src\A.cls" }, new[] { 10 }, Array.Empty<string>(), all: true));
        Assert.Equal(JsonValueKind.Array, shaped.ValueKind);
        Assert.Equal(5, shaped.GetArrayLength());
    }

    [Fact]
    public void SnappedBreakpoint_IsMatchedByItsRequestedLine()
    {
        var status = Json(new
        {
            breakpoints = new object[]
            {
                new { kind = "Source", sourceFile = @"C:\src\A.cls", sourceLine = 1527, requestedLine = 1527, boundLine = 1531, bindKind = "snapped", verified = true },
            },
        });
        var shaped = JsonSerializer.SerializeToElement(ResponseShaping.TouchedBreakpoints(
            status, new[] { @"C:\src\A.cls" }, new[] { 1527 }, Array.Empty<string>(), all: false));
        Assert.Equal(1, shaped.GetProperty("touched").GetArrayLength());
    }
}
