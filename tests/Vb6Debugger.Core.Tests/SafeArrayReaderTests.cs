using System.Runtime.InteropServices;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// SAFEARRAY decoding. Real descriptors made by oleaut32 (SafeArrayCreate/PutElement/GetElement) are
/// the oracle for layout and element order; synthetic byte images cover the x86 layout (the VB6
/// target) and hostile descriptors that a stale pointer could produce.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SafeArrayReaderTests
{
    private const ushort VT_I2 = 2, VT_I4 = 3, VT_R8 = 5, VT_CY = 6, VT_BSTR = 8, VT_BOOL = 11, VT_VARIANT = 12, VT_UI1 = 17;

    // ---- real descriptors (x64 test host, oleaut32 as oracle) ---------------------------------

    [Fact]
    public void ReadVariant_VtArrayOfVariant_0x200C_DecodesBoundsAndElements()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_VARIANT, (0, 3));
        mem.PutVariant(sa, new[] { 0 }, 10);
        mem.PutVariant(sa, new[] { 1 }, "a");
        mem.PutVariant(sa, new[] { 2 }, true);

        IntPtr variant = mem.VariantWith(0x200C, sa);
        using var reader = mem.NewReader();
        var value = reader.ReadVariant(variant);

        Assert.Equal(Vb6DataType.Array, value.DataType);
        var info = Assert.IsType<Vb6ArrayInfo>(value.Raw);
        Assert.Equal(new[] { new Vb6ArrayDimension(0, 3) }, info.Dimensions);
        Assert.Equal(Vb6DataType.Variant, info.ElementType);
        Assert.Equal(3, info.Elements.Count);
        Assert.Equal(10, info.Elements[0]!.Raw);
        Assert.Equal("a", info.Elements[1]!.Raw);
        Assert.Equal(true, info.Elements[2]!.Raw);
        Assert.Equal("Variant(0 To 2) {10, \"a\", True}", value.DisplayValue);
        Assert.DoesNotContain("VT_8204", value.DisplayValue);
    }

    [Fact]
    public void ReadVariant_ByRefArray_0x600C_DereferencesPointerToDescriptor()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_VARIANT, (0, 2));
        mem.PutVariant(sa, new[] { 0 }, 5);
        mem.PutVariant(sa, new[] { 1 }, 6);

        IntPtr slot = mem.Alloc(8);               // a SAFEARRAY* slot owned by the caller
        Marshal.WriteIntPtr(slot, sa);
        IntPtr variant = mem.VariantWith(0x600C, slot); // data = SAFEARRAY**

        using var reader = mem.NewReader();
        var info = Assert.IsType<Vb6ArrayInfo>(reader.ReadVariant(variant).Raw);
        Assert.Equal(2, info.Elements.Count);
        Assert.Equal(6, info.Elements[1]!.Raw);
    }

    [Fact]
    public void ReadVariant_ByRefVariantWrapper_0x400C_FollowsToInnerVariant()
    {
        using var mem = new Native();
        IntPtr inner = mem.VariantWith(VT_I4, (IntPtr)7);
        IntPtr outer = mem.VariantWith(0x400C, inner);

        using var reader = mem.NewReader();
        var value = reader.ReadVariant(outer);
        Assert.Equal(Vb6DataType.Long, value.DataType);
        Assert.Equal(7, value.Raw);
    }

    [Fact]
    public void ReadVariant_ByRefVariantCycle_StopsAtDepthLimit()
    {
        using var mem = new Native();
        IntPtr cyc = mem.VariantWith(0x400C, IntPtr.Zero);
        Marshal.WriteIntPtr(cyc, 8, cyc); // points at itself

        using var reader = mem.NewReader();
        var value = reader.ReadVariant(cyc);
        Assert.Equal(Vb6DataType.Variant, value.DataType);
        Assert.Contains("nesting", value.DisplayValue);
    }

    [Fact]
    public void ReadVariant_ArrayFlagWithNullDescriptor_IsUnallocated()
    {
        using var mem = new Native();
        IntPtr variant = mem.VariantWith(0x2003, IntPtr.Zero);
        using var reader = mem.NewReader();
        var value = reader.ReadVariant(variant);
        Assert.Equal("<unallocated array>", value.DisplayValue);
    }

    [Fact]
    public void ReadVariant_UnknownVt_StillReportsVtText()
    {
        using var mem = new Native();
        IntPtr variant = mem.VariantWith(0x00FF, IntPtr.Zero);
        using var reader = mem.NewReader();
        var value = reader.ReadVariant(variant);
        Assert.Equal(Vb6DataType.Variant, value.DataType);
        Assert.Equal("VT_0x00FF", value.Raw);
    }

    [Fact]
    public void TwoDimensional_ElementOrderMatchesSafeArrayGetElement()
    {
        using var mem = new Native();
        // rgsabound[0] = (lb 1, 3 elements), rgsabound[1] = (lb 0, 2 elements)
        IntPtr sa = mem.CreateArray(VT_I4, (1, 3), (0, 2));
        for (int i = 1; i <= 3; i++)
            for (int j = 0; j <= 1; j++)
                mem.PutInt(sa, new[] { i, j }, i * 10 + j);

        using var reader = mem.NewReader();
        var info = reader.ReadSafeArray(sa);

        Assert.Equal(new[] { new Vb6ArrayDimension(1, 3), new Vb6ArrayDimension(0, 2) }, info.Dimensions);
        Assert.Equal(6, info.TotalElements);
        Assert.Equal("Long(1 To 3, 0 To 1) {10, 20, 30, 11, 21, 31}", info.Display);
        for (int i = 1; i <= 3; i++)
        {
            for (int j = 0; j <= 1; j++)
            {
                Assert.True(info.TryGetElement(new[] { i, j }, out var element, out string error), error);
                Assert.Equal(mem.GetInt(sa, new[] { i, j }), element!.Raw);
            }
        }
        Assert.False(info.TryGetElement(new[] { 4, 0 }, out _, out string outOfRange));
        Assert.Contains("subscript out of range", outOfRange);
        Assert.False(info.TryGetElement(new[] { 1 }, out _, out string wrongRank));
        Assert.Contains("2 dimension", wrongRank);
    }

    [Fact]
    public void NegativeAndNonZeroLowerBounds_AreReported()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_I4, (-2, 5));
        for (int i = -2; i <= 2; i++) mem.PutInt(sa, new[] { i }, i);

        using var reader = mem.NewReader();
        var info = reader.ReadSafeArray(sa);
        Assert.Equal("Long(-2 To 2) {-2, -1, 0, 1, 2}", info.Display);
        Assert.True(info.TryGetElement(new[] { -2 }, out var first, out _));
        Assert.Equal(-2, first!.Raw);
    }

    [Fact]
    public void ElementTypes_DecodeTyped()
    {
        using var mem = new Native();
        using var reader = mem.NewReader();

        IntPtr bytes = mem.CreateArray(VT_UI1, (0, 3));
        for (int i = 0; i < 3; i++) mem.PutRaw(bytes, new[] { i }, (byte)(0xA0 + i));
        Assert.Equal("Byte(0 To 2) {A0 A1 A2}", reader.ReadSafeArray(bytes).Display);

        IntPtr shorts = mem.CreateArray(VT_I2, (0, 2));
        mem.PutRaw(shorts, new[] { 0 }, (short)-5);
        mem.PutRaw(shorts, new[] { 1 }, (short)300);
        Assert.Equal("Integer(0 To 1) {-5, 300}", reader.ReadSafeArray(shorts).Display);

        IntPtr doubles = mem.CreateArray(VT_R8, (0, 1));
        mem.PutRaw(doubles, new[] { 0 }, 2.5);
        Assert.Equal("Double(0 To 0) {2.5}", reader.ReadSafeArray(doubles).Display);

        IntPtr money = mem.CreateArray(VT_CY, (0, 1));
        mem.PutRaw(money, new[] { 0 }, 12_3400L); // 12.34 scaled by 10000
        Assert.Contains("12.34", reader.ReadSafeArray(money).Display.Replace("$", ""));

        IntPtr bools = mem.CreateArray(VT_BOOL, (0, 2));
        mem.PutRaw(bools, new[] { 0 }, (short)-1);
        mem.PutRaw(bools, new[] { 1 }, (short)0);
        Assert.Equal("Boolean(0 To 1) {True, False}", reader.ReadSafeArray(bools).Display);

        IntPtr strings = mem.CreateArray(VT_BSTR, (0, 2));
        mem.PutBstr(strings, new[] { 0 }, "x");
        mem.PutBstr(strings, new[] { 1 }, "yz");
        Assert.Equal("String(0 To 1) {\"x\", \"yz\"}", reader.ReadSafeArray(strings).Display);
    }

    [Fact]
    public void LargeByteArray_ReadsOnlyTheWindow_AndSaysTruncated()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_UI1, (0, 1000));
        using var reader = mem.NewReader();

        var info = reader.ReadSafeArray(sa);
        Assert.Equal(1000, info.TotalElements);
        Assert.Equal(ProcessMemoryReader.MaxArrayElements, info.Elements.Count);
        Assert.True(info.Truncated);
        Assert.True(info.Display.Length < 400);
        Assert.EndsWith("…}", info.Display);
    }

    [Fact]
    public void LongStringElement_IsTruncated()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_BSTR, (0, 1));
        mem.PutBstr(sa, new[] { 0 }, new string('q', 100_000));
        using var reader = mem.NewReader();

        var info = reader.ReadSafeArray(sa);
        string text = (string)info.Elements[0]!.Raw!;
        Assert.True(text.Length <= ProcessMemoryReader.MaxElementStringChars + 1);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void ZeroElements_IsAnEmptyArray_NotAnError()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_I4, (0, 0));
        using var reader = mem.NewReader();
        var info = reader.ReadSafeArray(sa);
        Assert.Equal(0, info.TotalElements);
        Assert.Null(info.Note);
        Assert.Equal("Long(0 To -1)", info.Display);
    }

    [Fact]
    public void BoundsPreviewMode_PrintsNoElementValues_ButTheElementsStayAsChildren()
    {
        using var mem = new Native();
        IntPtr sa = mem.CreateArray(VT_BSTR, (0, 2));
        mem.PutBstr(sa, new[] { 0 }, "secret-one");
        mem.PutBstr(sa, new[] { 1 }, "secret-two");
        using var reader = mem.NewReader();
        var info = reader.ReadSafeArray(sa);

        bool before = Vb6ArrayInfo.ShowValuesInPreview;
        try
        {
            Vb6ArrayInfo.ShowValuesInPreview = true;
            Assert.Contains("secret-one", info.Display);

            Vb6ArrayInfo.ShowValuesInPreview = false;
            Assert.Equal("String(0 To 1)", info.Display);
            Assert.DoesNotContain("secret", Vb6Value.Create(Vb6DataType.Array, info).DisplayValue);

            // the data is still reachable one level down
            var children = info.AsObjectRef()!.Members;
            Assert.Equal("secret-one", children[0].Value!.Raw);
        }
        finally { Vb6ArrayInfo.ShowValuesInPreview = before; }
    }

    // ---- synthetic images: x86 layout and hostile descriptors ------------------------------------

    [Fact]
    public void X86Layout_UsesPvDataAtOffset12_AndBoundsAtOffset16()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(cDims: 1, features: 0x0080, cb: 4, pvData: 0x3000, bounds: new[] { (3u, 5) }));
        image.WriteVt(0x2000, VT_I4);
        image.Write(0x3000, BitConverter.GetBytes(100), BitConverter.GetBytes(200), BitConverter.GetBytes(300));

        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0x2000));

        Assert.Equal("Long(5 To 7) {100, 200, 300}", info.Display);
    }

    [Fact]
    public void X86Layout_VariantElementsAre16BytesApart()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(1, 0x0880, 16, 0x3000, new[] { (2u, 0) }));
        // Two VARIANTs: I4 41 then I4 42, 16 bytes each.
        image.Write(0x3000, VariantI4(41), VariantI4(42));

        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0x2000));

        Assert.Equal(Vb6DataType.Variant, info.ElementType);
        Assert.Equal("Variant(0 To 1) {41, 42}", info.Display);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    [InlineData(0xFFFF)]
    public void InvalidDimensionCount_IsReportedNotThrown(int dims)
    {
        var image = new Image();
        var header = Sa86(1, 0x0080, 4, 0x3000, new[] { (1u, 0) });
        BitConverter.GetBytes((ushort)dims).CopyTo(header, 0);
        image.Write(0x2000, header);

        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0x2000));
        Assert.Empty(info.Dimensions);
        Assert.Contains("invalid SAFEARRAY", info.Display);
    }

    [Fact]
    public void HugeBounds_AreRejected_WithoutAllocationOrOverflow()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(1, 0x0080, 4, 0x3000, new[] { (0xFFFFFFFFu, 0) }));
        image.WriteVt(0x2000, VT_I4);

        int requested = 0;
        using var reader = new ProcessMemoryReader((a, n) => { requested += n; return image.Read(a, n); }, 4);
        var info = reader.ReadSafeArray(new IntPtr(0x2000));

        Assert.Empty(info.Elements);
        Assert.Contains("more than", info.Note);
        Assert.True(requested < 1024, $"read {requested} bytes for a hostile descriptor");
    }

    [Fact]
    public void ManyDimensionsOverflowingTheProduct_AreRejected()
    {
        var image = new Image();
        var bounds = Enumerable.Repeat((0x10000u, 0), 60).ToArray();
        image.Write(0x2000, Sa86(60, 0x0080, 4, 0x3000, bounds));

        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0x2000));
        Assert.Contains("more than", info.Note);
    }

    [Fact]
    public void CbElementsMismatch_KeepsHeader_SkipsElements()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(1, 0x0080, 7, 0x3000, new[] { (3u, 0) }));
        image.WriteVt(0x2000, VT_I4);

        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0x2000));
        Assert.Equal(3, info.TotalElements);
        Assert.Empty(info.Elements);
        Assert.Contains("cbElements=7", info.Display);
    }

    [Fact]
    public void NullDataPointer_AndUnreadableDataPointer_KeepTheHeader()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(1, 0x0080, 4, 0, new[] { (3u, 0) }));
        image.WriteVt(0x2000, VT_I4);
        image.Write(0x2100, Sa86(1, 0x0080, 4, 0x9000 /* unmapped */, new[] { (3u, 0) }));
        image.WriteVt(0x2100, VT_I4);

        using var reader = image.Reader();
        var nullData = reader.ReadSafeArray(new IntPtr(0x2000));
        Assert.Equal(3, nullData.TotalElements);
        Assert.Contains("no data pointer", nullData.Display);

        var unreadable = reader.ReadSafeArray(new IntPtr(0x2100));
        Assert.Equal(3, unreadable.TotalElements);
        Assert.Empty(unreadable.Elements);
        Assert.Contains("element read failed", unreadable.Note);
    }

    [Fact]
    public void UnreadableDescriptor_ReturnsNoteNotException()
    {
        var image = new Image();
        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0xDEAD0000));
        Assert.Contains("unreadable SAFEARRAY", info.Display);
    }

    [Fact]
    public void UnknownElementType_ShowsHeaderOnly()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(1, 0x0000, 4, 0x3000, new[] { (3u, 0) })); // no HAVEVARTYPE, no flags
        using var reader = image.Reader();
        var info = reader.ReadSafeArray(new IntPtr(0x2000));
        Assert.Equal(3, info.TotalElements);
        Assert.Contains("element type unknown", info.Display);
    }

    [Fact]
    public void CellDecode_OfArrayTypedSlot_ReadsTheDescriptor()
    {
        var image = new Image();
        image.Write(0x2000, Sa86(1, 0x0080, 4, 0x3000, new[] { (2u, 0) }));
        image.WriteVt(0x2000, VT_I4);
        image.Write(0x3000, BitConverter.GetBytes(7), BitConverter.GetBytes(8));
        image.Write(0x4000, BitConverter.GetBytes(0x2000)); // the variable's slot holds SAFEARRAY*
        image.Write(0x4010, BitConverter.GetBytes(0));      // an unallocated one

        using var reader = image.Reader();
        Assert.Equal("Long(0 To 1) {7, 8}", reader.ReadVb6Value(new IntPtr(0x4000), Vb6DataType.Array).DisplayValue);
        Assert.Equal("<unallocated array>", reader.ReadVb6Value(new IntPtr(0x4010), Vb6DataType.Array).DisplayValue);
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static byte[] Sa86(ushort cDims, ushort features, uint cb, uint pvData, (uint count, int lb)[] bounds)
    {
        var bytes = new byte[16 + 8 * bounds.Length];
        BitConverter.GetBytes(cDims).CopyTo(bytes, 0);
        BitConverter.GetBytes(features).CopyTo(bytes, 2);
        BitConverter.GetBytes(cb).CopyTo(bytes, 4);
        BitConverter.GetBytes(pvData).CopyTo(bytes, 12);
        for (int i = 0; i < bounds.Length; i++)
        {
            BitConverter.GetBytes(bounds[i].count).CopyTo(bytes, 16 + i * 8);
            BitConverter.GetBytes(bounds[i].lb).CopyTo(bytes, 20 + i * 8);
        }
        return bytes;
    }

    private static byte[] VariantI4(int value)
    {
        var bytes = new byte[16];
        BitConverter.GetBytes((ushort)VT_I4).CopyTo(bytes, 0);
        BitConverter.GetBytes(value).CopyTo(bytes, 8);
        return bytes;
    }

    /// <summary>Sparse little image of a 32-bit target's memory.</summary>
    private sealed class Image
    {
        private readonly Dictionary<long, byte> _bytes = new();

        public void Write(long address, params byte[][] chunks)
        {
            foreach (var chunk in chunks)
            {
                for (int i = 0; i < chunk.Length; i++) _bytes[address + i] = chunk[i];
                address += chunk.Length;
            }
        }

        /// <summary>FADF_HAVEVARTYPE stores the element VARTYPE in the 4 bytes before the descriptor.</summary>
        public void WriteVt(long descriptor, ushort vt) => Write(descriptor - 4, BitConverter.GetBytes((uint)vt));

        public byte[] Read(IntPtr address, int size)
        {
            var result = new byte[size];
            for (int i = 0; i < size; i++)
            {
                if (!_bytes.TryGetValue(address.ToInt64() + i, out result[i]))
                    throw new InvalidOperationException($"unmapped 0x{address.ToInt64() + i:X}");
            }
            return result;
        }

        public ProcessMemoryReader Reader() => new(Read, 4);
    }

    private sealed class Native : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SafeArrayBound { public uint Elements; public int LBound; }

        [DllImport("oleaut32.dll")] private static extern IntPtr SafeArrayCreate(ushort vt, uint cDims, SafeArrayBound[] bounds);
        [DllImport("oleaut32.dll")] private static extern int SafeArrayPutElement(IntPtr psa, int[] indices, IntPtr pv);
        [DllImport("oleaut32.dll")] private static extern int SafeArrayGetElement(IntPtr psa, int[] indices, IntPtr pv);
        [DllImport("oleaut32.dll")] private static extern int SafeArrayDestroy(IntPtr psa);

        private readonly List<IntPtr> _arrays = new();
        private readonly List<IntPtr> _blocks = new();
        private readonly List<IntPtr> _bstrs = new();

        public IntPtr Alloc(int size)
        {
            var p = Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0);
            _blocks.Add(p);
            return p;
        }

        public IntPtr CreateArray(ushort vt, params (int lb, uint count)[] dims)
        {
            var bounds = dims.Select(d => new SafeArrayBound { LBound = d.lb, Elements = d.count }).ToArray();
            var sa = SafeArrayCreate(vt, (uint)bounds.Length, bounds);
            Assert.NotEqual(IntPtr.Zero, sa);
            _arrays.Add(sa);
            return sa;
        }

        // (lb, count) tuples are given as (int, int) literals by callers
        public IntPtr CreateArray(ushort vt, params (int lb, int count)[] dims) =>
            CreateArray(vt, dims.Select(d => (d.lb, (uint)d.count)).ToArray());

        public void PutInt(IntPtr sa, int[] indices, int value) => PutRaw(sa, indices, value);

        public int GetInt(IntPtr sa, int[] indices)
        {
            IntPtr pv = Alloc(8);
            Assert.Equal(0, SafeArrayGetElement(sa, indices, pv));
            return Marshal.ReadInt32(pv);
        }

        public void PutRaw<T>(IntPtr sa, int[] indices, T value) where T : unmanaged
        {
            IntPtr pv = Alloc(Marshal.SizeOf<T>());
            Marshal.StructureToPtr(value, pv, false);
            Assert.Equal(0, SafeArrayPutElement(sa, indices, pv));
        }

        public void PutBstr(IntPtr sa, int[] indices, string text)
        {
            IntPtr bstr = Marshal.StringToBSTR(text);
            _bstrs.Add(bstr);
            Assert.Equal(0, SafeArrayPutElement(sa, indices, bstr)); // the BSTR itself; the array copies it
        }

        public void PutVariant(IntPtr sa, int[] indices, object value)
        {
            IntPtr variant = Alloc(24);
            Marshal.GetNativeVariantForObject(value, variant);
            Assert.Equal(0, SafeArrayPutElement(sa, indices, variant));
        }

        /// <summary>A 24-byte x64 VARIANT with the given vt and data-field pointer value.</summary>
        public IntPtr VariantWith(ushort vt, IntPtr data)
        {
            IntPtr variant = Alloc(24);
            Marshal.WriteInt16(variant, (short)vt);
            Marshal.WriteIntPtr(variant, 8, data);
            return variant;
        }

        public ProcessMemoryReader NewReader()
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var handle = Kernel32Ex.OpenProcess(0x0010, false, (uint)process.Id);
            return new ProcessMemoryReader(handle, ownsHandle: true, targetPointerSize: Marshal.SizeOf<IntPtr>());
        }

        public void Dispose()
        {
            foreach (var sa in _arrays) SafeArrayDestroy(sa);
            foreach (var b in _bstrs) Marshal.FreeBSTR(b);
            foreach (var p in _blocks) Marshal.FreeHGlobal(p);
        }
    }
}
