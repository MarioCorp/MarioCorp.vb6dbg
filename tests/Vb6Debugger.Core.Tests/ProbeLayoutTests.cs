using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// The member layout rules, checked against a real instance. The probe class (tests/probe/src/ProbeTypes.cls) was run in a
/// COM+ surrogate and its instance memory read: every offset below was FOUND in that memory by searching for the known
/// values (sentinel Longs 4001.. sit after each group), not computed. If the probe source changes, re-measure.
/// </summary>
public sealed class ProbeLayoutTests
{
    private static string ProbeSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, "tests", "probe", "src", "ProbeTypes.cls");
            if (File.Exists(path)) return File.ReadAllText(path, System.Text.Encoding.Latin1);
        }
        throw new FileNotFoundException("tests/probe/src/ProbeTypes.cls not found above " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// SHA-256 (line endings normalised to LF) of the probe source at the time the offsets below were measured in live memory.
    /// </summary>
    private const string MeasuredProbeSourceSha256 = "6c89d93fe64a73fd863432003b73408f520c6d9ee2201b4aadbe50f3726fe8df";

    /// <summary>
    /// Tells the two kinds of failure apart. If THIS test fails, the probe source changed after the offsets in this file were
    /// measured: the other tests in this class compare against stale numbers, so a failure there says nothing about the code.
    /// Re-measure: rebuild the probe (tests/probe/Build-Probe.ps1), run capture-probe.js with VB6DBG_PROBE_MEMDUMP=1, find each
    /// member in instance.bin, update the offsets and this hash. If this test passes and an offset test fails, the layout
    /// code regressed.
    /// </summary>
    [Fact]
    public void ProbeSource_IsTheOneTheOffsetsWereMeasuredOn()
    {
        string text = ProbeSource().Replace("\r\n", "\n");
        string actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.Latin1.GetBytes(text))).ToLowerInvariant();
        Assert.True(actual == MeasuredProbeSourceSha256,
            "tests/probe/src/ProbeTypes.cls changed after the member offsets in ProbeLayoutTests were measured in live memory " +
            $"(hash now {actual}). The offset tests below are OUTDATED, not necessarily failing code: re-measure them " +
            "(see the comment above this test), then update MeasuredProbeSourceSha256.");
    }

    private static Dictionary<string, DataMemberSymbol> Layout()
    {
        string text = ProbeSource();
        var members = Vb6SourceObjectLayoutProvider.Layout(
            Vb6SourceDeclarations.ParseModuleFields(text),
            Vb6SourceObjectLayoutProvider.TypesDeclaredIn(text, null));
        return members.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("PublicLong", 0x34)]       // Public variables come first, although declared last
    [InlineData("PublicStr", 0x38)]
    [InlineData("m_byte", 0x3C)]
    [InlineData("m_bool", 0x3E)]
    [InlineData("m_int", 0x40)]
    [InlineData("m_long", 0x44)]
    [InlineData("m_single", 0x48)]
    [InlineData("m_double", 0x4C)]         // a Double is aligned to 4, not 8
    [InlineData("m_cur", 0x54)]
    [InlineData("m_date", 0x5C)]
    [InlineData("m_byte2", 0x64)]
    [InlineData("m_double2", 0x68)]
    [InlineData("m_str", 0x70)]
    [InlineData("m_afterScalars", 0x80)]
    [InlineData("m_vEmpty", 0x84)]         // a Variant is 16 bytes
    [InlineData("m_afterVariants", 0x184)]
    [InlineData("m_enumZero", 0x188)]      // an Enum is a Long
    [InlineData("m_udt", 0x194)]           // a user-defined Type is inline: Long, Double (4-aligned), String, Byte, Currency = 28 bytes
    [InlineData("m_afterUdt", 0x1B0)]
    [InlineData("m_fixedStr", 0x1B4)]      // String * 10 is 20 bytes inline
    [InlineData("m_afterFixedStr", 0x1C8)]
    [InlineData("m_fixLong", 0x1CC)]       // a fixed-size array is 28 bytes: VARTYPE + 24-byte SAFEARRAY descriptor
    [InlineData("m_afterFixLong", 0x1E8)]
    [InlineData("m_fixDbl", 0x1EC)]        // two dimensions: 36 bytes
    [InlineData("m_fixByte", 0x210)]
    [InlineData("m_afterFixArrays", 0x22C)]
    [InlineData("m_dynLong", 0x230)]       // dynamic arrays are pointers
    [InlineData("m_afterArrays", 0x264)]
    [InlineData("m_child", 0x268)]
    [InlineData("m_afterObjects", 0x27C)]
    [InlineData("m_afterEvents", 0x280)]   // the WithEvents variable takes no slot
    [InlineData("m_fs3", 0x284)]           // String * 3 is 6 bytes
    [InlineData("m_byteAfterFs3", 0x28A)]
    [InlineData("m_longAfterFs3", 0x28C)]
    [InlineData("m_small", 0x290)]         // a Type of three Bytes is 3 bytes (not rounded up)
    [InlineData("m_byteAfterSmall", 0x293)]
    [InlineData("m_longAfterSmall", 0x294)]
    [InlineData("m_nested", 0x298)]        // Integer, Type of 3 Bytes, Integer(1 To 3) raw, String * 3, Long = 24 bytes
    [InlineData("m_afterNested", 0x2B0)]
    [InlineData("m_fixInt", 0x2B4)]
    [InlineData("m_fixStrArr", 0x2D0)]
    [InlineData("m_fixCur", 0x2EC)]
    [InlineData("m_afterEdge", 0x308)]
    [InlineData("m_align", 0x30C)]         // Byte, Double (+4), Byte, Currency (+16), Integer, Variant, Byte = 48 bytes
    [InlineData("m_afterAlign", 0x33C)]
    [InlineData("m_score", 0x340)]
    public void Offsets_MatchTheRealInstance(string member, int offset)
    {
        var layout = Layout();
        Assert.True(layout.TryGetValue(member, out var symbol), $"{member} is not in the layout (if ProbeSource_IsTheOneTheOffsetsWereMeasuredOn also fails, the probe changed: re-measure)");
        Assert.Null(symbol!.UnresolvedReason);
        Assert.True(offset == symbol.Offset,
            $"{member}: the layout puts it at 0x{symbol.Offset:X}, the live instance had it at 0x{offset:X}. " +
            "If ProbeSource_IsTheOneTheOffsetsWereMeasuredOn passes, the layout rules regressed; if it fails, this number is outdated.");
    }

    [Fact]
    public void WithEventsVariable_IsNotInTheLayout() => Assert.DoesNotContain("m_ev", Layout().Keys);

    [Fact]
    public void UdtMembers_AreLaidOutInside_WithNaturalAlignmentUpTo4()
    {
        var align = Layout()["m_align"];
        var inner = align.UdtMembers!.ToDictionary(m => m.Name);
        Assert.Equal(0, inner["A"].Offset);
        Assert.Equal(4, inner["D"].Offset);     // Double at +4, measured
        Assert.Equal(12, inner["B"].Offset);
        Assert.Equal(16, inner["C"].Offset);
        Assert.Equal(24, inner["I"].Offset);
        Assert.Equal(28, inner["V"].Offset);
        Assert.Equal(44, inner["E"].Offset);
        Assert.Equal(48, align.Size);
    }

    [Fact]
    public void EnumsAndTypes_AreRecognised()
    {
        var layout = Layout();
        Assert.True(layout["m_enumBig"].IsEnum);
        Assert.Equal(Vb6DataType.Long, layout["m_enumBig"].DataType);
        Assert.Equal(Vb6DataType.Udt, layout["m_udt"].DataType);
        Assert.Equal(3, layout["m_fixDbl"].InlineArrayDimensions + 1);   // 2 dimensions
        Assert.Equal(10, layout["m_fixedStr"].FixedStringLength);
    }

    [Fact]
    public void UnknownConstantInABound_MakesTheMemberAndTheRestUnresolved_NotWrong()
    {
        var fields = Vb6SourceDeclarations.ParseModuleFields("""
            Private m_a As Long
            Private m_b(1 To MAX_ITEMS) As Long
            Private m_c As Long
            Public Sub Foo()
            End Sub
            """);
        var layout = Vb6SourceObjectLayoutProvider.Layout(fields);
        Assert.Null(layout[0].UnresolvedReason);
        Assert.NotNull(layout[1].UnresolvedReason);
        Assert.Contains("MAX_ITEMS", layout[1].UnresolvedReason);
        Assert.NotNull(layout[2].UnresolvedReason);        // its offset depends on the unknown size
    }

    [Fact]
    public void ConstantFromTheSameModule_ResolvesTheBound()
    {
        var fields = Vb6SourceDeclarations.ParseModuleFields("""
            Private Const MAX_ITEMS = 4
            Private m_b(1 To MAX_ITEMS) As Long
            Private m_c As Long
            Public Sub Foo()
            End Sub
            """);
        var layout = Vb6SourceObjectLayoutProvider.Layout(fields);
        Assert.All(layout, m => Assert.Null(m.UnresolvedReason));
        Assert.Equal(0x34 + 28, layout[1].Offset);
    }

    [Fact]
    public void ConstantDeclaredInAnotherModule_ResolvesABoundAndAFixedStringLength()
    {
        var project = new Vb6SourceTypeIndex();
        project.Add("Public Const MAX_ITEMS = 4\nPublic Const NAME_LEN = 6\n");       // a standard module of the project
        var fields = Vb6SourceDeclarations.ParseModuleFields("""
            Private m_b(1 To MAX_ITEMS) As Long
            Private m_name As String * NAME_LEN
            Private m_c As Long
            Public Sub Foo()
            End Sub
            """, project.Constants);
        var layout = Vb6SourceObjectLayoutProvider.Layout(fields);
        Assert.All(layout, m => Assert.Null(m.UnresolvedReason));
        Assert.Equal(0x34 + 28, layout[1].Offset);              // after the 28-byte inline array
        Assert.Equal(12, layout[1].Size);                       // String * 6 = 12 bytes
        Assert.Equal(0x34 + 28 + 12, layout[2].Offset);
    }
}
