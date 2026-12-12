using System.Text;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// A class instance as VB6 really lays it out (found by comparing a debugger read with the values a component exports):
/// data starts at +0x34, members follow in declaration order, and a Double/Currency/Date is packed to 4 bytes, not 8.
/// With 8-byte padding every member after the first Double that follows an odd 4-byte slot was read 4 bytes too far.
/// </summary>
public sealed class SourceLayoutAccuracyTests
{
    private const string Source = """
        Private m_sCode          As String
        Private m_lId            As Long
        Private m_bActive        As Boolean
        Private m_lStatus        As Long
        Private m_dPercent       As Double
        Private m_dAmount        As Double
        Private m_lCharNo        As Long
        Private m_sDescr         As String
        Private m_dAvailable     As Double
        Public Sub Foo()
        End Sub
        """;

    /// <summary>Fake target memory: an object at 0x1000 whose slots are laid out the VB6 way, plus BSTRs elsewhere.</summary>
    private sealed class FakeProcess
    {
        public readonly Dictionary<long, byte> Bytes = new();
        public const long Object = 0x1000;

        public void Put(long address, byte[] data) { for (int i = 0; i < data.Length; i++) Bytes[address + i] = data[i]; }
        public void PutLong(long address, int value) => Put(address, BitConverter.GetBytes(value));
        public void PutDouble(long address, double value) => Put(address, BitConverter.GetBytes(value));

        /// <summary>A BSTR at <paramref name="address"/> (the data pointer): length prefix, UTF-16 data, terminator.</summary>
        public long PutBstr(long address, string text)
        {
            var data = Encoding.Unicode.GetBytes(text);
            Put(address - 4, BitConverter.GetBytes(data.Length));
            Put(address, data);
            Put(address + data.Length, new byte[] { 0, 0 });
            return address;
        }

        public ProcessMemoryReader Reader() => new((address, size) =>
        {
            var buffer = new byte[size];
            for (int i = 0; i < size; i++)
            {
                if (!Bytes.TryGetValue(address.ToInt64() + i, out buffer[i]))
                    throw new InvalidOperationException($"ReadProcessMemory failed at 0x{address.ToInt64() + i:X}");
            }
            return buffer;
        }, 4);
    }

    /// <summary>Instance of <see cref="Source"/> the way VB6 stores it: Doubles directly after the previous member (4-aligned).</summary>
    private static FakeProcess RealInstance()
    {
        var p = new FakeProcess();
        long o = FakeProcess.Object;
        p.PutLong(o, 0x11000000);                                   // vtable pointer (not part of the members)
        p.Put(o + 0x00, BitConverter.GetBytes(0x2000));             // pointer to a vtable-like block
        p.PutLong(0x2000, 0x11000100);
        p.PutLong(o + 0x34, (int)p.PutBstr(0x3000, "ABC"));          // m_sCode
        p.PutLong(o + 0x38, 1003020);                               // m_lId
        p.Put(o + 0x3C, BitConverter.GetBytes((short)-1));          // m_bActive  (2 bytes)
        p.PutLong(o + 0x40, 9);                                     // m_lStatus  (next 4-aligned slot after the 2-byte Boolean + padding)
        p.PutDouble(o + 0x44, 100.0);                               // m_dPercent: +0x44 is 4-aligned, NOT 8-aligned
        p.PutDouble(o + 0x4C, 35000000.0);                          // m_dAmount
        p.PutLong(o + 0x54, 71);                                    // m_lCharNo
        p.PutLong(o + 0x58, (int)p.PutBstr(0x3100, "Overall"));     // m_sDescr
        p.PutDouble(o + 0x5C, 35000000.0);                          // m_dAvailable
        return p;
    }

    [Fact]
    public void Layout_PacksDoublesToFourBytes()
    {
        var members = Vb6SourceObjectLayoutProvider.Layout(Vb6SourceDeclarations.ParseModuleFields(Source));
        Assert.Equal(new[] { 0x34, 0x38, 0x3C, 0x40, 0x44, 0x4C, 0x54, 0x58, 0x5C }, members.Select(m => m.Offset));
    }

    [Fact]
    public void RealInstance_EveryMemberDecodesToTheStoredValue()
    {
        var p = RealInstance();
        using var reader = p.Reader();
        var members = Vb6SourceObjectLayoutProvider.Layout(Vb6SourceDeclarations.ParseModuleFields(Source));

        var decoded = reader.VerifySourceLayout(reader.DecodeMembers(new IntPtr(FakeProcess.Object), members), out string? warning);

        Assert.Null(warning);
        object? V(string name) => decoded.Single(m => m.Name == name).Value!.Raw;
        Assert.Equal("ABC", V("m_sCode"));
        Assert.Equal(1003020, V("m_lId"));
        Assert.Equal(true, V("m_bActive"));
        Assert.Equal(9, V("m_lStatus"));
        Assert.Equal(100.0, V("m_dPercent"));
        Assert.Equal(35000000.0, V("m_dAmount"));
        Assert.Equal(71, V("m_lCharNo"));
        Assert.Equal("Overall", V("m_sDescr"));
        Assert.Equal(35000000.0, V("m_dAvailable"));
    }

    /// <summary>The old behaviour: 8-byte padding. The check must now refuse to show the drifted members.</summary>
    [Fact]
    public void DriftedLayout_IsDetected_AndLaterMembersAreNotShown()
    {
        var p = RealInstance();
        using var reader = p.Reader();
        // The layout the provider used to produce (Doubles padded to 8): every member after the first Double is 4 bytes too far.
        var drifted = new[]
        {
            Member("m_sCode", Vb6DataType.String, 0x34), Member("m_lId", Vb6DataType.Long, 0x38), Member("m_bActive", Vb6DataType.Boolean, 0x3C),
            Member("m_lStatus", Vb6DataType.Long, 0x40), Member("m_dPercent", Vb6DataType.Double, 0x48), Member("m_dAmount", Vb6DataType.Double, 0x50),
            Member("m_lCharNo", Vb6DataType.Long, 0x58), Member("m_sDescr", Vb6DataType.String, 0x5C), Member("m_dAvailable", Vb6DataType.Double, 0x60),
        };

        var decoded = reader.VerifySourceLayout(reader.DecodeMembers(new IntPtr(FakeProcess.Object), drifted), out string? warning);

        Assert.NotNull(warning);
        Assert.Contains("m_dPercent", warning);
        // before the first implausible slot: still shown and correct
        Assert.Equal("ABC", decoded[0].Value!.Raw);
        Assert.Equal(9, decoded[3].Value!.Raw);
        // the first bad member and everything after it: no value, an explanation
        for (int i = 4; i < decoded.Count; i++)
        {
            Assert.Null(decoded[i].Value);
            Assert.StartsWith("layout unverified", decoded[i].Note);
        }
    }

    [Fact]
    public void Plausibility_Bstr_AcceptsRealOnes_AndRejectsGarbage()
    {
        var p = new FakeProcess();
        p.PutBstr(0x3000, "Hello");
        p.PutBstr(0x3100, "");
        p.PutLong(0x3204, 0x7FFFFFF1);                                   // garbage length prefix at 0x3200? (data at 0x3204)
        p.Put(0x3200, BitConverter.GetBytes(0x7FFFFFF1));
        p.Put(0x3300, BitConverter.GetBytes(7)); p.Put(0x3304, new byte[16]);   // odd length
        p.PutBstr(0x3400, "NoTerminator"); p.Put(0x3400 + 24, new byte[] { 0x41, 0x00 });
        using var reader = p.Reader();

        Assert.True(reader.IsPlausibleBstr(IntPtr.Zero, out _));
        Assert.True(reader.IsPlausibleBstr(new IntPtr(0x3000), out _));
        Assert.True(reader.IsPlausibleBstr(new IntPtr(0x3100), out _));
        Assert.False(reader.IsPlausibleBstr(new IntPtr(0x3204), out string r1)); Assert.Contains("length", r1);
        Assert.False(reader.IsPlausibleBstr(new IntPtr(0x3304), out _));
        Assert.False(reader.IsPlausibleBstr(new IntPtr(0x3400), out string r3)); Assert.Contains("terminator", r3);
        Assert.False(reader.IsPlausibleBstr(new IntPtr(0x3001), out string r4)); Assert.Contains("aligned", r4);
        Assert.False(reader.IsPlausibleBstr(new IntPtr(0x9999990), out string r5)); Assert.Contains("cannot be read", r5);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(5.3338E-315)]
    [InlineData(1.0083E-286)]
    public void Plausibility_Double_RejectsNaNInfiniteAndSubnormalGarbage(double garbage)
    {
        var p = new FakeProcess();
        p.PutDouble(0x1000, garbage);
        using var reader = p.Reader();
        Assert.NotNull(reader.CheckSlotPlausibility(new IntPtr(0x1000), Vb6DataType.Double));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(100.0)]
    [InlineData(-35000000.25)]
    [InlineData(0.0001)]
    public void Plausibility_Double_AcceptsRealBusinessValues(double value)
    {
        var p = new FakeProcess();
        p.PutDouble(0x1000, value);
        using var reader = p.Reader();
        Assert.Null(reader.CheckSlotPlausibility(new IntPtr(0x1000), Vb6DataType.Double));
    }

    [Fact]
    public void UnreadableString_SaysThePointerIsNotABstr_NotARawReadError()
    {
        var p = new FakeProcess();
        p.PutLong(0x1000, unchecked((int)0xFFFFFFFB));
        using var reader = p.Reader();
        var decoded = reader.DecodeMembers(new IntPtr(0x1000), new[] { Member("m_sCodePar", Vb6DataType.String, 0) });
        Assert.Null(decoded[0].Value);
        Assert.Contains("not a readable BSTR", decoded[0].Note);
        Assert.DoesNotContain("ReadProcessMemory", decoded[0].Note);
    }

    /// <summary>
    /// A member declared with a type from a referenced library (an Enum such as "udeRateTypes") is not an object: its slot holds
    /// a small integer. It is decoded as a Long, and it must not be taken for layout drift (which would withhold every later member).
    /// </summary>
    [Fact]
    public void EnumDeclaredAsUnknownType_IsDecodedAsLong_AndIsNotDrift()
    {
        var p = RealInstance();
        long o = FakeProcess.Object;
        p.PutLong(o + 0x34, 3);                       // the first member now holds an enum value in an object-typed slot
        using var reader = p.Reader();
        var members = new[]
        {
            new DataMemberSymbol { Name = "m_eRateType", DataType = Vb6DataType.Object, TypeName = "udeRateTypes", Offset = 0x34 },
            Member("m_lId", Vb6DataType.Long, 0x38),
            Member("m_dPercent", Vb6DataType.Double, 0x44),
        };

        var decoded = reader.VerifySourceLayout(reader.DecodeMembers(new IntPtr(o), members), out string? warning);

        Assert.Null(warning);
        Assert.Equal(Vb6DataType.Long, decoded[0].DataType);
        Assert.Equal(3, decoded[0].Value!.Raw);
        Assert.Equal(1003020, decoded[1].Value!.Raw);
        Assert.Equal(100.0, decoded[2].Value!.Raw);
    }

    /// <summary>A Windows DECIMAL as it sits in memory: reserved/VARTYPE(2) scale(1) sign(1) Hi32 Lo32 Mid32.</summary>
    private static byte[] Win32Decimal(decimal value)
    {
        int[] bits = decimal.GetBits(value);                    // .NET order: lo, mid, hi, flags
        var b = new byte[16];
        BitConverter.GetBytes((ushort)14).CopyTo(b, 0);          // VT_DECIMAL where the DECIMAL overlays a VARIANT
        b[2] = (byte)((bits[3] >> 16) & 0xFF);                   // scale
        b[3] = (byte)((bits[3] & unchecked((int)0x80000000)) != 0 ? 0x80 : 0);
        BitConverter.GetBytes(bits[2]).CopyTo(b, 4);             // Hi32
        BitConverter.GetBytes(bits[0]).CopyTo(b, 8);             // Lo32
        BitConverter.GetBytes(bits[1]).CopyTo(b, 12);            // Mid32
        return b;
    }

    [Theory]
    [InlineData("0")]
    [InlineData("123.45")]
    [InlineData("-1.5")]
    [InlineData("35000000.00")]
    [InlineData("-9876543210.123456")]
    [InlineData("79228162514264337593543950335")]
    public void Decimal_InAVariant_IsDecodedWithTheWin32Layout(string text)
    {
        decimal value = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var p = new FakeProcess();
        p.Put(0x1000, Win32Decimal(value));
        using var reader = p.Reader();

        var decoded = reader.ReadVariant(new IntPtr(0x1000));

        Assert.Equal(Vb6DataType.Decimal, decoded.DataType);
        Assert.Equal(value, (decimal)decoded.Raw!);
    }

    /// <summary>The bytes a real Variant(Decimal 0, scale 8) held: 0E 00 08 00 ... the old reader returned 524302 (its first dword).</summary>
    [Fact]
    public void Decimal_ZeroWithScale_IsZero_NotTheVarTypeDword()
    {
        var p = new FakeProcess();
        p.Put(0x1000, new byte[] { 0x0E, 0x00, 0x08, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        using var reader = p.Reader();
        Assert.Equal(0m, (decimal)reader.ReadVariant(new IntPtr(0x1000)).Raw!);
    }

    private static DataMemberSymbol Member(string name, Vb6DataType type, int offset) =>
        new() { Name = name, DataType = type, Offset = offset };
}
