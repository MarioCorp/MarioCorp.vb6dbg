using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Binding of a requested line that has no PDB line record: snap forward inside one procedure,
/// refuse everywhere else, never fall back to a procedure entry.
/// </summary>
public sealed class SourceLineSnapTests
{
    private static SourceLineRecord L(int line, uint rva, string fn, uint fnRva = 0)
        => new() { SourceFile = "A.cls", LineNumber = line, Rva = rva, FunctionName = fn, FunctionRva = fnRva };

    // Proc A records at 10, 12, 15 (RVA block 0x1000); proc B at 25, 30, 40 (0x2000).
    private static SourceLineRecord[] Sample() => new[]
    {
        L(10, 0x1010, "C::A", 0x1000), L(12, 0x1020, "C::A", 0x1000), L(15, 0x1030, "C::A", 0x1000),
        L(25, 0x2010, "C::B", 0x2000), L(30, 0x2020, "C::B", 0x2000), L(40, 0x2030, "C::B", 0x2000),
    };

    [Fact]
    public void ContinuationLineInsideProcedure_SnapsToNextRecord()
    {
        var r = SourceLineMatcher.SnapForward(11, null, Sample());
        Assert.Equal(12, r.Bound!.LineNumber);
        Assert.Null(r.Refusal);
    }

    [Fact]
    public void BlankOrCommentBetweenStatements_Snaps()
    {
        Assert.Equal(15, SourceLineMatcher.SnapForward(13, null, Sample()).Bound!.LineNumber);
        Assert.Equal(15, SourceLineMatcher.SnapForward(14, null, Sample()).Bound!.LineNumber);
    }

    [Theory]
    [InlineData(16)]  // after the last record of A, before B
    [InlineData(20)]  // between two procedures
    [InlineData(24)]  // B's signature/Dim lines: never pulled into B
    public void LineBetweenProcedures_IsRefused_NotBoundToEitherEntry(int line)
    {
        var r = SourceLineMatcher.SnapForward(line, null, Sample());
        Assert.Null(r.Bound);
        Assert.Contains("not inside one procedure", r.Refusal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(5)]  // before the first record of the file
    public void LineBeforeFirstRecord_IsRefused(int line)
    {
        Assert.Null(SourceLineMatcher.SnapForward(line, null, Sample()).Bound);
    }

    [Theory]
    [InlineData(41)]
    [InlineData(99999)]
    public void LineAfterLastRecord_IsRefused(int line)
    {
        var r = SourceLineMatcher.SnapForward(line, null, Sample());
        Assert.Null(r.Bound);
        Assert.Contains("no executable line", r.Refusal);
    }

    [Fact]
    public void NoRecords_IsRefused()
    {
        Assert.Null(SourceLineMatcher.SnapForward(10, null, Array.Empty<SourceLineRecord>()).Bound);
    }

    [Fact]
    public void FunctionContext_ConstrainsTheTargetProcedure()
    {
        // Line 24 lies between the procedures; with the caller naming B it snaps into B.
        var ok = SourceLineMatcher.SnapForward(24, "B", Sample());
        Assert.Equal(25, ok.Bound!.LineNumber);

        // A context naming a different procedure than the one below refuses.
        var refused = SourceLineMatcher.SnapForward(11, "B", Sample());
        Assert.Null(refused.Bound);
    }

    [Fact]
    public void SameNameProceduresAreTold_ApartByRva()
    {
        // Property Get / Let share a name; interleaved only by RVA.
        var records = new[]
        {
            L(10, 0x1010, "C::P", 0x1000), L(12, 0x1020, "C::P", 0x1000),
            L(14, 0x2010, "C::P", 0x2000), L(16, 0x2020, "C::P", 0x2000),
        };
        var r = SourceLineMatcher.SnapForward(13, null, records);
        Assert.Null(r.Bound); // 12 is in the first, 14 in the second
    }

    [Fact]
    public void TwoRecordsOnTheSnapLine_InOneProcedure_IsRefusedAsAmbiguous()
    {
        var records = new[]
        {
            L(10, 0x1010, "C::A", 0x1000),
            L(12, 0x1020, "C::A", 0x1000), L(12, 0x1030, "C::A", 0x1000),
        };
        var r = SourceLineMatcher.SnapForward(11, null, records);
        Assert.Null(r.Bound);
        Assert.Contains("2 records", r.Refusal);
    }

    [Fact]
    public void Sweep_NeverBindsOutsideTheProcedure_AndNeverBeforeTheRequest()
    {
        var records = Sample();
        for (int line = -2; line <= 120; line++)
        {
            var r = SourceLineMatcher.SnapForward(line, null, records);
            if (r.Bound is not { } bound) continue;
            Assert.True(bound.LineNumber > line, $"line {line} bound to {bound.LineNumber}");
            var above = records.Where(x => x.LineNumber < line).OrderBy(x => x.LineNumber).Last();
            Assert.Equal(above.FunctionRva, bound.FunctionRva);
        }
    }
}

public sealed class BlockKeywordLineTests
{
    [Theory]
    [InlineData("    Else")]
    [InlineData("  ElseIf x > 1 Then")]
    [InlineData("Case 3")]
    [InlineData("    Case Else")]
    [InlineData("Next i")]
    [InlineData("  Next")]
    [InlineData("Loop Until done")]
    [InlineData("Wend")]
    [InlineData("    End If")]
    [InlineData("End Select")]
    [InlineData("end with")]
    public void BlockKeywordLines_AreRecognised(string text)
        => Assert.True(Vb6Debugger.Core.Engine.SourceLineMatcher.IsBlockKeywordLine(text));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("    Elsewhere = 1")]
    [InlineData("    Nextval = 2")]
    [InlineData("    sLoopName = \"x\"")]
    [InlineData("    End Sub")]
    [InlineData("    x = 1 ' Else")]
    [InlineData("    Dim a As Long")]
    public void OrdinaryLines_AreNot(string? text)
        => Assert.False(Vb6Debugger.Core.Engine.SourceLineMatcher.IsBlockKeywordLine(text));
}
