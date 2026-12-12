using Vb6Debugger.Mcp;
using Xunit;

namespace Vb6Debugger.Mcp.Tests;

/// <summary>One source file must be one registry key however its path is spelled.</summary>
public sealed class BreakpointRegistryPathTests
{
    [Fact]
    public void SlashAndBackslashSpellings_AreTheSameFile_ForSetClearAndReplay()
    {
        var registry = new BreakpointRegistry();
        registry.AddSource("C:/src/app/Customer.cls", new[] { 10 }, null, null, null);
        registry.AddSource(@"C:\src\app\Customer.cls", new[] { 20 }, null, null, null);
        registry.AddSource(@"c:\SRC\app\customer.cls", new[] { 30 }, null, null, null);

        Assert.Single(registry.Files());
        Assert.Equal(new[] { 10, 20, 30 }, registry.ForFile("C:/src/app/Customer.cls").Select(s => s.Line));

        var (removed, files, _) = registry.Clear(@"C:\src\app\Customer.cls");
        Assert.Equal(3, removed);
        Assert.Single(files);
        Assert.Empty(registry.Files());
    }

    [Fact]
    public void ClearWithForwardSlashes_RemovesWhatWasSetWithBackslashes()
    {
        var registry = new BreakpointRegistry();
        registry.AddSource(@"C:\src\app\A.cls", new[] { 5 }, null, null, null);
        Assert.Equal(1, registry.Clear("C:/src/app/A.cls").Removed);
        Assert.Empty(registry.ForFile(@"C:\src\app\A.cls"));
    }

    [Fact]
    public void DotSegmentsCollapse()
    {
        Assert.True(BreakpointRegistry.TryCanonicalize(@"C:\src\app\..\app\A.cls", out string canonical, out _));
        Assert.Equal(@"C:\src\app\A.cls", canonical);
    }

    [Theory]
    [InlineData("A.cls")]
    [InlineData("src/A.cls")]
    [InlineData(@"src\A.cls")]
    [InlineData("C:A.cls")]
    [InlineData(@"\A.cls")]
    [InlineData("")]
    [InlineData("   ")]
    public void RelativeOrEmptyPaths_AreRejectedWithAnActionableMessage(string path)
    {
        Assert.False(BreakpointRegistry.TryCanonicalize(path, out _, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void IllegalCharacters_AreRejectedNotThrown()
    {
        Assert.False(BreakpointRegistry.TryCanonicalize("C:/src/bad" + (char)0 + "name.cls", out _, out string error));
        Assert.Contains("invalid", error);
    }
}
