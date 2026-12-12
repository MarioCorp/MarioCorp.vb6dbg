using System.Runtime.InteropServices;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Decoder tests for the VB6 typed memory reader. Values are staged in a pinned
/// byte buffer inside THIS (the debugger's) process; the reader uses ReadProcessMemory
/// against our own process handle, mirroring exactly what it does against a target.
/// </summary>
public sealed class ProcessMemoryReaderDecodingTests
{
    private const uint PROCESS_VM_READ = 0x0010;

    [Fact]
    public void ReadLong_FromPinnedBuffer_DecodesInt32()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes(0x12345678).CopyTo(buf.Bytes, 0);

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Long);

        Assert.Equal(Vb6DataType.Long, value.DataType);
        Assert.Equal(0x12345678, (int)value.Raw!);
        Assert.Equal("305419896", value.DisplayValue);
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, value.SampleBytes);
    }

    [Fact]
    public void ReadInteger_FromPinnedBuffer_DecodesShort()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes((short)-1234).CopyTo(buf.Bytes, 0);

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Integer);

        Assert.Equal((short)-1234, (short)value.Raw!);
    }

    [Fact]
    public void ReadBoolean_FromPinnedBuffer_DecodesVbTrueFalse()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes((short)-1).CopyTo(buf.Bytes, 0); // VB6 True = -1
        BitConverter.GetBytes((short)0).CopyTo(buf.Bytes, 2);  // VB6 False = 0

        var trueValue = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Boolean);
        var falseValue = reader.ReadVb6Value(IntPtr.Add(buf.Ptr, 2), Vb6DataType.Boolean);

        Assert.True((bool)trueValue.Raw!);
        Assert.False((bool)falseValue.Raw!);
        Assert.Equal("True", trueValue.DisplayValue);
    }

    [Fact]
    public void ReadSingleAndDouble_DecodeIeee754()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes(1.5f).CopyTo(buf.Bytes, 0);
        BitConverter.GetBytes(-2.25d).CopyTo(buf.Bytes, 8);

        Assert.Equal(1.5f, (float)reader.ReadVb6Value(buf.Ptr, Vb6DataType.Single).Raw!);
        Assert.Equal(-2.25d, (double)reader.ReadVb6Value(IntPtr.Add(buf.Ptr, 8), Vb6DataType.Double).Raw!);
    }

    [Fact]
    public void ReadCurrency_ScalesRawCyByTenThousand()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        const long cy = 1_000_000; // = 100.0000 (CY has 4 decimal places)
        BitConverter.GetBytes(cy).CopyTo(buf.Bytes, 0);

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Currency);

        Assert.Equal(100m, (decimal)value.Raw!);
        Assert.Equal("100", value.DisplayValue);   // plain number: no currency symbol, no culture-dependent separators
    }

    [Fact]
    public void ReadDate_DecodesOleAutomationDate()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes(366.0d).CopyTo(buf.Bytes, 0);

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Date);

        Assert.IsType<DateTime>(value.Raw);
        Assert.Equal(new DateTime(1900, 12, 31), (DateTime)value.Raw!);
    }

    [Fact]
    public void ReadString_ReadsRealBstrFromSlot()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        var bstr = Marshal.StringToBSTR("Ava Meighan");
        try
        {
            Marshal.WriteIntPtr(buf.Ptr, bstr); // slot holds the BSTR pointer

            var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.String);

            Assert.Equal("Ava Meighan", (string)value.Raw!);
            Assert.Equal("\"Ava Meighan\"", value.DisplayValue);
        }
        finally
        {
            Marshal.FreeBSTR(bstr);
        }
    }

    [Fact]
    public void ReadObject_ReturnsInterfacePointerValue()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        IntPtr fakeObject = new(0x01020304);
        Marshal.WriteIntPtr(buf.Ptr, fakeObject);

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Object);

        Assert.Equal(fakeObject, (IntPtr)value.Raw!);
        Assert.StartsWith("Object<0x", value.DisplayValue, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadVariant_VtI4DecodesAsLong()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes((short)3).CopyTo(buf.Bytes, 0);  // VT_I4
        BitConverter.GetBytes(1003022).CopyTo(buf.Bytes, 8);   // union data

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Variant);

        Assert.Equal(Vb6DataType.Long, value.DataType);
        Assert.Equal(1003022, (int)value.Raw!);
    }

    [Fact]
    public void ReadVariant_VtBoolDecodesAsBoolean()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes((short)11).CopyTo(buf.Bytes, 0); // VT_BOOL
        BitConverter.GetBytes((short)-1).CopyTo(buf.Bytes, 8); // True

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Variant);

        Assert.Equal(Vb6DataType.Boolean, value.DataType);
        Assert.True((bool)value.Raw!);
    }

    [Fact]
    public void ReadVariant_VtBstrDecodesString()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        var bstr = Marshal.StringToBSTR("carrier P01043");
        try
        {
            BitConverter.GetBytes((short)8).CopyTo(buf.Bytes, 0); // VT_BSTR
            Marshal.WriteIntPtr(buf.Ptr + 8, bstr);               // union holds BSTR pointer

            var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Variant);

            Assert.Equal(Vb6DataType.String, value.DataType);
            Assert.Equal("carrier P01043", (string)value.Raw!);
        }
        finally
        {
            Marshal.FreeBSTR(bstr);
        }
    }

    [Fact]
    public void ReadByRefLong_DereferencesSlotPointer()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes(0x0BADF00D).CopyTo(buf.Bytes, 16);
        Marshal.WriteIntPtr(buf.Ptr, buf.Ptr + 16); // slot -> target

        var value = reader.ReadVb6Value(buf.Ptr, Vb6DataType.Long, dereferencePointers: 1);

        Assert.Equal(0x0BADF00D, (int)value.Raw!);
    }

    [Fact]
    public void TryReadVb6Value_OnUnmappedAddress_ReturnsNullWithError()
    {
        using var reader = new ProcessMemoryReader(OpenSelf(), ownsHandle: true, targetPointerSize: 4);
        var value = reader.TryReadVb6Value(new IntPtr(1), Vb6DataType.Long, 0, out string? error);

        Assert.Null(value);
        Assert.NotNull(error);
    }

    [Fact]
    public void DecodeMembers_ReadsClassFieldsAtObjectOffsets()
    {
        using var buf = new PinnedBuf();
        using var reader = NewReader(out _);
        BitConverter.GetBytes(1003022).CopyTo(buf.Bytes, 0);
        var bstr = Marshal.StringToBSTR("Ava");
        try
        {
            Marshal.WriteIntPtr(buf.Ptr + 8, bstr);

            var members = new[]
            {
                new DataMemberSymbol { Name = "m_lId", DataType = Vb6DataType.Long, Offset = 0 },
                new DataMemberSymbol { Name = "m_sFirstName", DataType = Vb6DataType.String, Offset = 8 },
            };

            var decoded = reader.DecodeMembers(buf.Ptr, members);

            Assert.Equal(2, decoded.Count);
            var id = decoded[0];
            Assert.Equal("m_lId", id.Name);
            Assert.Equal(1003022, (int)id.Value!.Raw!);
            Assert.Equal(buf.Ptr.ToInt64(), id.Address.ToInt64());
            Assert.Null(id.Note);

            var name = decoded[1];
            Assert.Equal("m_sFirstName", name.Name);
            Assert.Equal("Ava", (string)name.Value!.Raw!);
            Assert.Equal(buf.Ptr.ToInt64() + 8, name.Address.ToInt64());
        }
        finally
        {
            Marshal.FreeBSTR(bstr);
        }
    }

    [Fact]
    public void DecodeMembers_UnreadableField_ReportsNoteNotThrow()
    {
        using var reader = NewReader(out _);
        var members = new[]
        {
            new DataMemberSymbol { Name = "m_lId", DataType = Vb6DataType.Long, Offset = 0 },
        };

        var decoded = reader.DecodeMembers(new IntPtr(4), members);

        Assert.Single(decoded);
        Assert.Null(decoded[0].Value);
        Assert.NotNull(decoded[0].Note);
    }

    private static ProcessMemoryReader NewReader(out IntPtr self)
    {
        self = OpenSelf();
        return new ProcessMemoryReader(self, ownsHandle: true, targetPointerSize: Marshal.SizeOf<IntPtr>());
    }

    private static IntPtr OpenSelf()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return Kernel32Ex.OpenProcess(PROCESS_VM_READ, false, (uint)process.Id);
    }

    /// <summary>Pinned byte buffer whose address can be decoded by the reader.</summary>
    private sealed class PinnedBuf : IDisposable
    {
        public byte[] Bytes { get; } = new byte[64];
        private readonly GCHandle _handle;

        public PinnedBuf() => _handle = GCHandle.Alloc(Bytes, GCHandleType.Pinned);

        public IntPtr Ptr => Marshal.UnsafeAddrOfPinnedArrayElement(Bytes, 0);

        public void Dispose() => _handle.Free();
    }
}

/// <summary>Minimal P/Invoke surface for the decoder tests (own-process reads).</summary>
internal static class Kernel32Ex
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);
}