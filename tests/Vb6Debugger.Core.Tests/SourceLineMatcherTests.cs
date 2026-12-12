using Xunit;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Tests;

public class SourceLineMatcherTests
{
    private static SourceLineRecord Line(string file, int number, uint rva, string function)
        => new() { SourceFile = file, LineNumber = number, Rva = rva, FunctionName = function };

    [Fact]
    public void SelectsSingleExactMatch()
    {
        var candidates = new[]
        {
            Line("Customer.cls", 2080, 0x10D000, "Customer::SomeOther"),
            Line("Customer.cls", 2090, 0x10D130, "Customer::Insert"),
        };

        var hit = SourceLineMatcher.Select(2090, null, candidates, out var kind, out var exact);

        Assert.Equal(SourceLineMatcher.Selection.Single, kind);
        Assert.Equal("Customer::Insert", hit!.FunctionName);
        Assert.Single(exact);
    }

    [Fact]
    public void RejectsAmbiguousLineAsPendingWithoutFunctionContext()
    {
        var hit = SourceLineMatcher.Select(2090, null, Duplicate2090(), out var kind, out var exact);

        Assert.Equal(SourceLineMatcher.Selection.Ambiguous, kind);
        Assert.Null(hit);
        Assert.Equal(2, exact.Count);
    }

    [Fact]
    public void FunctionContextDisambiguatesToUpdate()
    {
        var hit = SourceLineMatcher.Select(2090, "Update", Duplicate2090(), out var kind, out _);

        Assert.Equal(SourceLineMatcher.Selection.FunctionContext, kind);
        Assert.Equal("Customer::Update", hit!.FunctionName);
    }

    [Fact]
    public void QualifiedFunctionContextAlsoDisambiguates()
    {
        var hit = SourceLineMatcher.Select(2090, "Customer::Insert", Duplicate2090(), out var kind, out _);

        Assert.Equal("Customer::Insert", hit!.FunctionName);
        Assert.Equal(SourceLineMatcher.Selection.FunctionContext, kind);
    }

    [Fact]
    public void AmbiguousContextKeepsLineRejected()
    {
        var hit = SourceLineMatcher.Select(2090, "SomeUnrelatedFunction", Duplicate2090(), out var kind, out _);

        Assert.Equal(SourceLineMatcher.Selection.Ambiguous, kind);
        Assert.Null(hit);
    }

    [Fact]
    public void MissingLineWithoutCandidatesReportsMissing()
    {
        var candidates = new[]
        {
            Line("Customer.cls", 2070, 0x10C000, "Customer::SomeOther"),
        };

        var hit = SourceLineMatcher.Select(2090, null, candidates, out var kind, out _);

        Assert.Equal(SourceLineMatcher.Selection.Missing, kind);
        Assert.Null(hit);
    }

    [Fact]
    public void FunctionMatchesToleratesDecorations()
    {
        Assert.True(SourceLineMatcher.FunctionMatches("Customer::Update", "Update"));
        Assert.True(SourceLineMatcher.FunctionMatches("Customer::Update", "Customer::Update"));
        Assert.True(SourceLineMatcher.FunctionMatches("Customer::Update", "Customer.Update"));
        Assert.True(SourceLineMatcher.FunctionMatches("Customer::Update", "MyProject!Customer.Update"));
        Assert.True(SourceLineMatcher.FunctionMatches("Customer.DotStyle", "DotStyle"));
        Assert.False(SourceLineMatcher.FunctionMatches("Customer::Insert", "Update"));
        Assert.False(SourceLineMatcher.FunctionMatches("", "Update"));
    }

    [Fact]
    public void IsTruthy_EvaluatesVb6ValuesCorrectly()
    {
        Assert.True(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.Boolean, true)));
        Assert.False(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.Boolean, false)));
        Assert.True(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.Long, -1)));
        Assert.False(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.Long, 0)));
        Assert.True(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.String, "ok")));
        Assert.False(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.String, "")));
        Assert.False(Vb6DebugEngine.IsTruthy(Vb6Value.Create(Vb6DataType.Object, null)));
    }

    private static SourceLineRecord[] Duplicate2090() => new[]
    {
        Line("Customer.cls", 2090, 0x10D130, "Customer::Insert"),
        Line("Customer.cls", 2090, 0x10E130, "Customer::Update"),
    };
}
