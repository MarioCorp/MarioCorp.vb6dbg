using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public class BreakpointHitPolicyTests
{
    [Theory]
    [InlineData(null, 1, true)]
    [InlineData("", 7, true)]
    [InlineData("3", 3, true)]
    [InlineData("3", 2, false)]
    [InlineData("==3", 3, true)]
    [InlineData(">= 3", 2, false)]
    [InlineData(">= 3", 5, true)]
    [InlineData("> 3", 3, false)]
    [InlineData("< 3", 2, true)]
    [InlineData("<= 3", 4, false)]
    [InlineData("% 2", 4, true)]
    [InlineData("% 2", 5, false)]
    [InlineData("garbage", 1, true)]
    public void ShouldStop_FollowsDapHitConditionSemantics(string? condition, int hit, bool expected) =>
        Assert.Equal(expected, BreakpointHitPolicy.ShouldStop(condition, hit));

    [Fact]
    public void FormatLogMessage_SubstitutesPlaceholdersAndSurvivesEvaluatorErrors()
    {
        string text = BreakpointHitPolicy.FormatLogMessage("id={Me.m_lId} sql={sSql} {bad}", expr => expr switch
        {
            "Me.m_lId" => "42",
            "sSql" => "\"SELECT 1\"",
            _ => throw new InvalidOperationException("nope"),
        });
        Assert.Equal("id=42 sql=\"SELECT 1\" <error: nope>", text);
    }

    [Fact]
    public void BreakpointManager_CarriesHitConditionAndLogMessage()
    {
        var manager = new BreakpointManager();
        var source = manager.AddSourceBreakpoint("a.cls", 10, "x = 1", null, "%3", "log {x}");
        var function = manager.AddFunctionBreakpoint("C.M", null, ">2", "m");
        Assert.Equal("%3", source.HitCondition);
        Assert.Equal("log {x}", source.LogMessage);
        Assert.Equal(">2", function.HitCondition);
        Assert.Equal("m", function.LogMessage);
    }
}

public class Vb6ProjectInfoTests
{
    [Fact]
    public void Parse_NativeNoOptimization()
    {
        var info = Vb6ProjectInfo.Parse("x.vbp", "Name=\"MyProject\"\r\nCompilationType=0\r\nOptimizationType=2\r\n");
        Assert.Equal("MyProject", info.Name);
        Assert.True(info.IsNativeCode);
        Assert.True(info.IsUnoptimized);
    }

    [Fact]
    public void Parse_FastCodeIsNotUnoptimized()
    {
        var info = Vb6ProjectInfo.Parse("x.vbp", "CompilationType=\"0\"\nOptimizationType=\"0\"\n");
        Assert.True(info.IsNativeCode);
        Assert.False(info.IsUnoptimized);
    }

    [Fact]
    public void Parse_MissingCompilationTypeIsPCode()
    {
        var info = Vb6ProjectInfo.Parse("x.vbp", "Name=\"P\"\n");
        Assert.False(info.IsNativeCode);
        Assert.Null(info.IsUnoptimized);
    }

    [Fact]
    public void FindFor_LocatesProjectReferencingTheSource()
    {
        string root = Path.Combine(Path.GetTempPath(), "vb6proj-" + Guid.NewGuid().ToString("N"));
        string sub = Path.Combine(root, "src");
        Directory.CreateDirectory(sub);
        try
        {
            File.WriteAllText(Path.Combine(root, "other.vbp"), "Class=Other; other.cls\n");
            File.WriteAllText(Path.Combine(root, "mine.vbp"), "Class=Foo; src\\Foo.cls\nCompilationType=0\nOptimizationType=2\n");
            string source = Path.Combine(sub, "Foo.cls");
            File.WriteAllText(source, "");
            var found = Vb6ProjectInfo.FindFor(source);
            Assert.NotNull(found);
            Assert.EndsWith("mine.vbp", found!.Path);
            Assert.Null(Vb6ProjectInfo.FindFor(Path.Combine(sub, "Missing.cls")));
        }
        finally { Directory.Delete(root, true); }
    }
}
