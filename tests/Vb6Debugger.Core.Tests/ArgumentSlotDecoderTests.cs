using System.Text;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Arguments that a VB6 PDB lists as locals: slot location, ByVal/ByRef, and type from the declaration.
/// A 32-bit target image is faked through the reader's memory seam (pointer size 4).
/// </summary>
public sealed class ArgumentSlotDecoderTests
{
    private const long Ebp = 0x00200000;
    private const long Esp = 0x001FFF00;

    private static LocalSymbol Sym(string name, int offset, Vb6DataType type = Vb6DataType.Unknown, int deref = 0, string? typeName = null)
        => new() { Name = name, Offset = offset, DataType = type, DerefCount = deref, TypeName = typeName };

    private static IReadOnlyDictionary<string, DeclaredVariable> Decl(params DeclaredVariable[] all)
        => all.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

    private static DeclaredVariable Arg(string name, Vb6DataType type, bool byVal, string? typeName = null, bool isArray = false)
        => new(name, type, typeName, true, byVal, isArray);

    [Theory]
    [InlineData("amount", 12, false, true)]
    [InlineData("amount", 8, false, true)]
    [InlineData("amount", 4, false, false)]    // return address
    [InlineData("amount", -4, false, false)]   // a real local
    [InlineData("Me", 8, false, false)]
    [InlineData("unnamed_var1", 12, false, false)]
    [InlineData("amount", 12, true, false)]    // register symbol
    public void IsArgumentSlot_ClassifiesBySlot(string name, int offset, bool inRegister, bool expected)
    {
        var symbol = new LocalSymbol { Name = name, Offset = offset, DataType = Vb6DataType.Unknown, IsInRegister = inRegister };
        Assert.Equal(expected, ArgumentSlotDecoder.IsArgumentSlot(symbol));
    }

    [Fact]
    public void ByValLong_IsReadFromTheSlot()
    {
        var image = new Image();
        image.Int(Ebp + 12, 42);
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(Sym("n", 12), reader, Decl(Arg("n", Vb6DataType.Long, byVal: true)), "C", Ebp, Esp, false, null);

        Assert.Equal(42, result.Value!.Raw);
        Assert.False(result.IsByRef);
        Assert.Equal(new IntPtr(Ebp + 12), result.Address);
    }

    [Fact]
    public void ByRefLong_FollowsThePointerToTheCallersVariable()
    {
        var image = new Image();
        image.Int(Ebp + 12, 0x5000);   // slot holds &callerVariable
        image.Int(0x5000, 77);
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(Sym("n", 12, deref: 1), reader, Decl(Arg("n", Vb6DataType.Long, byVal: false)), "C", Ebp, Esp, false, null);

        Assert.Equal(77, result.Value!.Raw);
        Assert.True(result.IsByRef);
    }

    [Fact]
    public void ByRefString_AndByValString_BothReadTheText()
    {
        var image = new Image();
        image.Bstr(0x6000, "hello");
        image.Int(0x5000, 0x6000);       // caller's String variable holds the BSTR
        image.Int(Ebp + 12, 0x5000);     // ByRef: slot -> variable
        image.Int(Ebp + 16, 0x6000);     // ByVal: slot -> BSTR
        using var reader = image.Reader();
        var decl = Decl(Arg("r", Vb6DataType.String, false), Arg("v", Vb6DataType.String, true));

        Assert.Equal("hello", ArgumentSlotDecoder.Decode(Sym("r", 12), reader, decl, "C", Ebp, Esp, false, null).Value!.Raw);
        Assert.Equal("hello", ArgumentSlotDecoder.Decode(Sym("v", 16), reader, decl, "C", Ebp, Esp, false, null).Value!.Raw);
    }

    [Fact]
    public void ByValDouble_UsesItsOwnOffset_NotTheNextFourByteSlot()
    {
        var image = new Image();
        image.Bytes(Ebp + 12, BitConverter.GetBytes(2.5));   // occupies 12..19
        image.Int(Ebp + 20, 9);                               // the next argument
        using var reader = image.Reader();
        var decl = Decl(Arg("d", Vb6DataType.Double, true), Arg("after", Vb6DataType.Long, true));

        Assert.Equal(2.5, ArgumentSlotDecoder.Decode(Sym("d", 12), reader, decl, "C", Ebp, Esp, false, null).Value!.Raw);
        Assert.Equal(9, ArgumentSlotDecoder.Decode(Sym("after", 20), reader, decl, "C", Ebp, Esp, false, null).Value!.Raw);
    }

    [Fact]
    public void ByRefVariant_ReadsTheVariantInTheCallersVariable()
    {
        var image = new Image();
        image.Variant(0x5000, vt: 3, data: 9);
        image.Int(Ebp + 12, 0x5000);
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(
            Sym("v", 12, Vb6DataType.Variant, deref: 1), reader, Decl(Arg("v", Vb6DataType.Variant, false)), "C", Ebp, Esp, false, null);

        Assert.Equal(Vb6DataType.Long, result.Value!.DataType);
        Assert.Equal(9, result.Value.Raw);
    }

    [Fact]
    public void ByRefArray_ShowsBoundsAndElements()
    {
        var image = new Image();
        // SAFEARRAY(Long, 0 To 1) at 0x16000, data at 0x17000, vt stored before the descriptor
        var sa = new byte[24];
        BitConverter.GetBytes((ushort)1).CopyTo(sa, 0);
        BitConverter.GetBytes((ushort)0x0080).CopyTo(sa, 2);
        BitConverter.GetBytes(4u).CopyTo(sa, 4);
        BitConverter.GetBytes(0x17000u).CopyTo(sa, 12);
        BitConverter.GetBytes(2u).CopyTo(sa, 16);
        BitConverter.GetBytes(0).CopyTo(sa, 20);
        image.Bytes(0x16000, sa);
        image.Int(0x16000 - 4, 3);                 // FADF_HAVEVARTYPE: VT_I4
        image.Int(0x17000, 5);
        image.Int(0x17004, 6);
        image.Int(0x15000, 0x16000);                // caller's array variable -> SAFEARRAY*
        image.Int(Ebp + 12, 0x15000);              // ByRef
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(
            Sym("rows", 12, deref: 1), reader, Decl(Arg("rows", Vb6DataType.Array, false, isArray: true)), "C", Ebp, Esp, false, null);

        Assert.Equal("Long(0 To 1) {5, 6}", result.Value!.DisplayValue);
        Assert.Equal(2, result.ObjectMembers!.Members.Count);
        Assert.Equal("(1)", result.ObjectMembers.Members[1].Name);
    }

    [Fact]
    public void PrologueNotRun_ReadsFromEspRelativeSlot()
    {
        var image = new Image();
        image.Int(Esp + 4 + (12 - 8), 31);        // first stack argument after the return address
        image.Int(Ebp + 12, 999);                  // the caller's EBP-relative slot must NOT be used
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(Sym("n", 12), reader, Decl(Arg("n", Vb6DataType.Long, true)), "C", Ebp, Esp, atEntry: true, null);

        Assert.Equal(31, result.Value!.Raw);
        Assert.Equal(new IntPtr(Esp + 8), result.Address);
    }

    [Fact]
    public void ClassArgument_ByRef_IsExpandedThroughTheCallback()
    {
        var image = new Image();
        image.Int(0x15000, 0x18000);                // caller's object variable holds the object pointer
        image.Int(Ebp + 12, 0x15000);
        using var reader = image.Reader();
        IntPtr? expanded = null;

        var result = ArgumentSlotDecoder.Decode(
            Sym("oSettings", 12, deref: 2), reader, Decl(Arg("oSettings", Vb6DataType.Unknown, false, typeName: "AppSettings")), "C", Ebp, Esp, false,
            (pointer, typeName) =>
            {
                expanded = pointer;
                return new Vb6ObjectRef { Address = pointer, TypeName = typeName };
            });

        Assert.Equal(Vb6DataType.Object, result.DataType);
        Assert.Equal(new IntPtr(0x18000), expanded);
        Assert.Equal("AppSettings", result.ObjectMembers!.TypeName);
    }

    [Fact]
    public void EnumArgument_ByVal_IsALong_NotAnObject()
    {
        var image = new Image();
        image.Int(Ebp + 12, 3);
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(
            Sym("mode", 12, deref: 0), reader, Decl(Arg("mode", Vb6DataType.Unknown, true, typeName: "eMode")), "C", Ebp, Esp, false, null);

        Assert.Equal(Vb6DataType.Long, result.DataType);
        Assert.Equal(3, result.Value!.Raw);
    }

    [Fact]
    public void EnumArgument_ByRef_IsALong_NotAnObject()
    {
        var image = new Image();
        image.Int(0x5000, 2);
        image.Int(Ebp + 12, 0x5000);
        using var reader = image.Reader();

        var result = ArgumentSlotDecoder.Decode(
            Sym("mode", 12, deref: 1), reader, Decl(Arg("mode", Vb6DataType.Unknown, false, typeName: "eMode")), "C", Ebp, Esp, false, null);

        Assert.Equal(Vb6DataType.Long, result.DataType);
        Assert.Equal(2, result.Value!.Raw);
    }

    [Fact]
    public void SlotWithNoDeclaredArgument_IsTheHiddenReturnPointer_AndIsNotDecoded()
    {
        var image = new Image();
        image.Int(Ebp + 16, 0x5000);
        using var reader = image.Reader();
        var decl = Decl(new DeclaredVariable("DoWork", Vb6DataType.Long, null, false, false, false)); // the Function's return variable

        var result = ArgumentSlotDecoder.Decode(Sym("DoWork", 16, deref: 2), reader, decl, "C", Ebp, Esp, false, null);

        Assert.Null(result.Value);
        Assert.Contains("hidden return-value pointer", result.Note);
    }

    [Fact]
    public void UnreadableSlot_ReportsANote_NotAnException()
    {
        using var reader = new Image().Reader();
        var result = ArgumentSlotDecoder.Decode(Sym("n", 12), reader, Decl(Arg("n", Vb6DataType.Long, true)), "C", Ebp, Esp, false, null);
        Assert.Null(result.Value);
        Assert.NotNull(result.Note);
    }

    /// <summary>Sparse image of a 32-bit target's memory.</summary>
    private sealed class Image
    {
        private readonly Dictionary<long, byte> _bytes = new();

        public void Bytes(long address, byte[] data)
        {
            for (int i = 0; i < data.Length; i++) _bytes[address + i] = data[i];
        }

        public void Int(long address, int value) => Bytes(address, BitConverter.GetBytes(value));

        public void Bstr(long pointer, string text)
        {
            var data = Encoding.Unicode.GetBytes(text);
            Bytes(pointer - 4, BitConverter.GetBytes(data.Length));
            Bytes(pointer, data);
        }

        public void Variant(long address, ushort vt, int data)
        {
            Bytes(address, new byte[16]);              // a VARIANT is 16 bytes on x86
            Bytes(address, BitConverter.GetBytes(vt));
            Int(address + 8, data);
        }

        public ProcessMemoryReader Reader() => new((address, size) =>
        {
            var result = new byte[size];
            for (int i = 0; i < size; i++)
            {
                if (!_bytes.TryGetValue(address.ToInt64() + i, out result[i]))
                    throw new InvalidOperationException($"unmapped 0x{address.ToInt64() + i:X}");
            }
            return result;
        }, 4);
    }
}
