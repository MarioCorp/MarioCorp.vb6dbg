using System.Text;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Decoding of structures whose layout was MEASURED in a live VB6 process (probe component, tests/probe), not documented:
/// the Collection, inline user-defined Types, fixed-size arrays, arrays of Types. The bytes below are the ones read from that process.
/// If one of these fails, either the decoder regressed or the layout assumption is outdated (a different msvbvm60 version?):
/// re-measure with tests/probe (capture-probe.js + explore-object.py) before changing the expectation.
/// </summary>
public sealed class RuntimeStructureDecodingTests
{
    private sealed class Fake
    {
        public readonly Dictionary<long, byte> Bytes = new();
        public void Put(long address, params byte[] data) { for (int i = 0; i < data.Length; i++) Bytes[address + i] = data[i]; }
        public void PutU32(long address, long value) => Put(address, BitConverter.GetBytes((uint)value));
        public void PutBstr(long address, string text)
        {
            var data = Encoding.Unicode.GetBytes(text);
            Put(address - 4, BitConverter.GetBytes(data.Length));
            Put(address, data);
            Put(address + data.Length, 0, 0);
        }
        public ProcessMemoryReader Reader() => new((address, size) =>
        {
            var buffer = new byte[size];
            for (int i = 0; i < size; i++)
                if (!Bytes.TryGetValue(address.ToInt64() + i, out buffer[i]))
                    throw new InvalidOperationException($"ReadProcessMemory failed at 0x{address.ToInt64() + i:X}");
            return buffer;
        }, 4);
    }

    // ---- Collection: header +0x10 count, +0x18 first, +0x1C last; node +0x00 Variant, +0x10 key BSTR, +0x14 previous, +0x18 next ----

    private static Fake CollectionOfThree()
    {
        var f = new Fake();
        const long coll = 0x10000, n1 = 0x20000, n2 = 0x20100, n3 = 0x20200;
        foreach (long block in new[] { coll, n1, n2, n3 }) f.Put(block, new byte[0x20]);   // the decoder reads the whole header / node
        f.PutU32(coll + 0x10, 3); f.PutU32(coll + 0x18, n1); f.PutU32(coll + 0x1C, n3);
        // item 1: Integer 10, key "k1"
        f.Put(n1, 2, 0); f.PutU32(n1 + 8, 10); f.PutU32(n1 + 0x10, 0x30000); f.PutBstr(0x30000, "k1"); f.PutU32(n1 + 0x14, 0); f.PutU32(n1 + 0x18, n2);
        // item 2: String "two", no key
        f.Put(n2, 8, 0); f.PutU32(n2 + 8, 0x30100); f.PutBstr(0x30100, "two"); f.PutU32(n2 + 0x10, 0); f.PutU32(n2 + 0x14, n1); f.PutU32(n2 + 0x18, n3);
        // item 3: Double 3.5, no key
        f.Put(n3, 5, 0); f.Put(n3 + 8, BitConverter.GetBytes(3.5)); f.PutU32(n3 + 0x10, 0); f.PutU32(n3 + 0x14, n2); f.PutU32(n3 + 0x18, 0);
        return f;
    }

    [Fact]
    public void Collection_ShowsCountItemsAndKeys()
    {
        var obj = CollectionOfThree().Reader().DecodeCollection(new IntPtr(0x10000));
        Assert.Null(obj.LayoutWarning);
        var members = obj.Members.ToDictionary(m => m.Name);
        Assert.Equal("3", members["Count"].Value!.DisplayValue);
        Assert.Equal("10", members["(1)"].Value!.DisplayValue);
        Assert.Equal(Vb6DataType.Integer, members["(1)"].DataType);
        Assert.Equal("\"two\"", members["(2)"].Value!.DisplayValue);
        Assert.Equal("3.5", members["(3)"].Value!.DisplayValue);
        Assert.Equal("\"k1\"", members["Key(1)"].Value!.DisplayValue);
        Assert.DoesNotContain("Key(2)", members.Keys);                 // unkeyed items have no key entry
    }

    [Fact]
    public void Collection_Empty_HasCountZeroAndNoItems()
    {
        var f = new Fake();
        f.Put(0x10000, new byte[0x20]);
        var obj = f.Reader().DecodeCollection(new IntPtr(0x10000));
        Assert.Null(obj.LayoutWarning);
        Assert.Equal("0", Assert.Single(obj.Members).Value!.DisplayValue);
    }

    [Fact]
    public void Collection_WithABrokenBackLink_ShowsNoItems_NotWrongOnes()
    {
        var f = CollectionOfThree();
        f.PutU32(0x20100 + 0x14, 0xDEAD0);                             // node 2 no longer links back to node 1
        var obj = f.Reader().DecodeCollection(new IntPtr(0x10000));
        Assert.Contains("link back", obj.LayoutWarning);               // rejected by the integrity check itself, not by a read failure
        Assert.DoesNotContain(obj.Members, m => m.Name.StartsWith("(", StringComparison.Ordinal));
    }

    [Fact]
    public void Collection_WhoseCountDisagreesWithTheChain_IsRejected()
    {
        var f = CollectionOfThree();
        f.PutU32(0x10010, 5);                                          // header says 5, the chain has 3
        Assert.Contains("the chain has 3 node(s)", f.Reader().DecodeCollection(new IntPtr(0x10000)).LayoutWarning);
    }

    [Fact]
    public void Collection_WhoseLastPointerDisagrees_IsRejected()
    {
        var f = CollectionOfThree();
        f.PutU32(0x1001C, 0x20100);
        Assert.Contains("last node", f.Reader().DecodeCollection(new IntPtr(0x10000)).LayoutWarning);
    }

    // ---- inline user-defined Type (the probe's tAlign: Byte, Double, Byte, Currency, Integer, Variant, Byte = 48 bytes) ----

    private const string AlignSource = """
        Private Type tAlign
            A As Byte
            D As Double
            B As Byte
            C As Currency
            I As Integer
            V As Variant
            E As Byte
        End Type
        Private m_align As tAlign
        Public Sub Foo()
        End Sub
        """;

    private static DataMemberSymbol AlignSymbol()
    {
        var types = Vb6SourceObjectLayoutProvider.TypesDeclaredIn(AlignSource, null);
        var field = Vb6SourceDeclarations.ParseModuleFields(AlignSource).Single();
        return Vb6SourceObjectLayoutProvider.DescribeInline(field, types)!;
    }

    [Fact]
    public void InlineUdt_DecodesEveryField_FromTheBytesOfARealInstance()
    {
        var f = new Fake();
        // the 48 bytes read from the probe process (offsets: A 0, D 4, B 12, C 16, I 24, V 28, E 44)
        f.Put(0x5000, 0x15, 0, 0, 0, /*D*/ 0, 0, 0, 0, 0, 0, 0x06, 0x40, /*B*/ 0x16, 0, 0, 0, /*C*/ 0xB8, 0x88, 0, 0, 0, 0, 0, 0,
            /*I*/ 0x17, 0, 0, 0, /*V: vt=8 (BSTR), data=pointer*/ 0x08, 0, 0, 0, 0, 0, 0, 0, 0xE4, 0x4A, 0xB0, 0x02, 0, 0, 0, 0, /*E*/ 0x18, 0, 0, 0);
        f.PutBstr(0x02B04AE4, "uv");

        var symbol = AlignSymbol();
        Assert.Equal(48, symbol.Size);
        var udt = f.Reader().DecodeInlineMember(new IntPtr(0x5000), symbol);
        Assert.Equal(Vb6DataType.Udt, udt.DataType);
        var fields = udt.ObjectMembers!.Members.ToDictionary(m => m.Name, m => m.Value!.DisplayValue);
        Assert.Equal("21", fields["A"]);
        Assert.Equal("2.75", fields["D"]);
        Assert.Equal("22", fields["B"]);
        Assert.Equal("3.5", fields["C"]);
        Assert.Equal("23", fields["I"]);
        Assert.Equal("\"uv\"", fields["V"]);
        Assert.Equal("24", fields["E"]);
    }

    // ---- fixed-size array: a 4-byte element VARTYPE, then the SAFEARRAY descriptor; the elements are elsewhere ----

    [Fact]
    public void FixedArray_IsReadThroughItsInlineDescriptor()
    {
        var f = new Fake();
        // m_fixLong(1 To 5) As Long, as read from the probe: vt=3, cDims=1, features=0x92, cb=4, locks=0, pvData, cElements=5, lBound=1
        f.Put(0x6000, 3, 0, 0, 0, 1, 0, 0x92, 0, 4, 0, 0, 0, 0, 0, 0, 0);
        f.PutU32(0x6000 + 4 + 12, 0x7000); f.PutU32(0x6000 + 4 + 16, 5); f.PutU32(0x6000 + 4 + 20, 1);
        for (int i = 0; i < 5; i++) f.PutU32(0x7000 + 4 * i, 100 * (i + 1));

        var field = Vb6SourceDeclarations.ParseModuleFields("Private m_fixLong(1 To 5) As Long\nPublic Sub Foo()\nEnd Sub").Single();
        var symbol = Vb6SourceObjectLayoutProvider.DescribeInline(field, null)!;
        Assert.Equal(28, symbol.Size);
        var local = f.Reader().DecodeInlineMember(new IntPtr(0x6000), symbol);
        var array = Assert.IsType<Vb6ArrayInfo>(local.Value!.Raw);
        Assert.Equal("Long(1 To 5) {100, 200, 300, 400, 500}", array.Display);
        Assert.Equal("300", local.ObjectMembers!.Members.Single(m => m.Name == "(3)").Value!.DisplayValue);
    }

    // ---- array of user-defined Types: SAFEARRAY with FADF_RECORD, elements behind the data pointer ----

    private static Vb6ArrayInfo UdtArray(Fake f, int cbElements)
    {
        // Private Type tItem: Id As Long, Label As String, Amount As Currency (16 bytes)
        f.Put(0x8000, 1, 0, 0x20, 0, (byte)cbElements, 0, 0, 0, 0, 0, 0, 0);          // cDims=1, features=FADF_RECORD, cb, locks
        f.PutU32(0x8000 + 12, 0x9000); f.PutU32(0x8000 + 16, 2); f.PutU32(0x8000 + 20, 0);
        f.PutU32(0x9000, 1); f.PutU32(0x9004, 0xA004); f.PutBstr(0xA004, "first"); f.Put(0x9008, BitConverter.GetBytes(15000L));
        f.PutU32(0x9010, 2); f.PutU32(0x9014, 0xA104); f.PutBstr(0xA104, "second"); f.Put(0x9018, BitConverter.GetBytes(25000L));
        return f.Reader().ReadSafeArray(new IntPtr(0x8000));
    }

    private const string ItemSource = """
        Private Type tItem
            Id As Long
            Label As String
            Amount As Currency
        End Type
        Private m_items() As tItem
        Public Sub Foo()
        End Sub
        """;

    [Fact]
    public void ArrayOfUdt_DecodesEachElement_WhenTheDeclaredSizeMatchesTheDescriptor()
    {
        var f = new Fake();
        var header = UdtArray(f, 16);
        var field = Vb6SourceDeclarations.ParseModuleFields(ItemSource).Single();
        var (members, size) = Vb6SourceObjectLayoutProvider.DescribeUdtElement(field, Vb6SourceObjectLayoutProvider.TypesDeclaredIn(ItemSource, null))!.Value;
        Assert.Equal(16, size);

        var array = f.Reader().DecodeUdtElements(header, members, size, "tItem");
        Assert.Null(array.Note);
        Assert.Equal(2, array.Elements.Count);
        Assert.StartsWith("tItem(0 To 1)", array.Display);              // the Type's own name, not "UDT"
        Assert.Equal("tItem()", array.TypeText);
        var second = array.AsObjectRef()!.Members[1].ObjectMembers!.Members.ToDictionary(m => m.Name, m => m.Value!.DisplayValue);
        Assert.Equal("2", second["Id"]);
        Assert.Equal("\"second\"", second["Label"]);
        Assert.Equal("2.5", second["Amount"]);
    }

    [Fact]
    public void ArrayOfUdt_WhoseElementSizeDiffersFromTheDeclaration_IsNotDecoded()
    {
        var f = new Fake();
        var header = UdtArray(f, 20);                                  // memory says 20 bytes, the declaration computes 16
        var field = Vb6SourceDeclarations.ParseModuleFields(ItemSource).Single();
        var (members, size) = Vb6SourceObjectLayoutProvider.DescribeUdtElement(field, Vb6SourceObjectLayoutProvider.TypesDeclaredIn(ItemSource, null))!.Value;
        var array = f.Reader().DecodeUdtElements(header, members, size, "tItem");
        Assert.Contains("20 bytes", array.Note);
        Assert.Empty(array.Elements);
    }

    // ---- declarations ----

    [Fact]
    public void StaticLocals_AreMarked()
    {
        var declarations = Vb6SourceDeclarations.Parse("""
            Public Function Calc() As Long
                Dim a As Long
                Static sCount As Long, sName As String
            End Function
            """, "Calc")!;
        Assert.False(declarations["a"].IsStatic);
        Assert.True(declarations["sCount"].IsStatic);
        Assert.True(declarations["sName"].IsStatic);
    }

    [Fact]
    public void ModuleVariable_FixedArray_UsesThePdbOffsetMinus4ForItsVartype()
    {
        // the PDB reports the offset of the SAFEARRAY descriptor; the slot (VARTYPE dword first) starts 4 bytes earlier
        var field = Vb6SourceDeclarations.ParseModuleFields("Public g_arr(1 To 3) As Long\nPublic Sub Foo()\nEnd Sub").Single();
        Assert.Equal(16, Vb6SourceObjectLayoutProvider.DescribeAt(field, null, 20)!.Offset);
        var scalar = Vb6SourceDeclarations.ParseModuleFields("Public g_long As Long\nPublic Sub Foo()\nEnd Sub").Single();
        Assert.Equal(0, Vb6SourceObjectLayoutProvider.DescribeAt(scalar, null, 0)!.Offset);
    }
}
