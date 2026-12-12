using System.Text;
using System.Runtime.InteropServices;
using Vb6Debugger.Core.Interop;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;

namespace Vb6Debugger.Core.Memory;

/// <summary>
/// Reads and writes memory in a live debugged process using ReadProcessMemory /
/// WriteProcessMemory and interprets VB6 data types.
/// </summary>
public sealed partial class ProcessMemoryReader : IDisposable
{
    private readonly IntPtr _processHandle;
    private readonly bool _ownsHandle;
    private readonly int _pointerSize;
    private readonly Func<IntPtr, int, byte[]>? _readOverride;

    /// <summary>
    /// A reader over an arbitrary memory source (tests, captured dumps). The delegate returns exactly
    /// the requested number of bytes or throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public ProcessMemoryReader(Func<IntPtr, int, byte[]> readBytes, int targetPointerSize)
        : this(IntPtr.Zero, ownsHandle: false, targetPointerSize)
    {
        _readOverride = readBytes ?? throw new ArgumentNullException(nameof(readBytes));
    }

    public ProcessMemoryReader(IntPtr processHandle, bool ownsHandle = false, int? targetPointerSize = null)
    {
        _processHandle = processHandle;
        _ownsHandle = ownsHandle;
        _pointerSize = targetPointerSize ?? IntPtr.Size;
        if (_pointerSize is not (4 or 8))
            throw new ArgumentOutOfRangeException(nameof(targetPointerSize), "Target pointer size must be 4 or 8 bytes.");
    }

    public IntPtr Handle => _processHandle;

    // ---- raw reads -------------------------------------------------------

    public byte[] ReadBytes(IntPtr address, int size)
    {
        if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
        if (size == 0) return Array.Empty<byte>();
        if (_readOverride != null) return _readOverride(address, size);

        var buffer = new byte[size];
        if (!Kernel32.ReadProcessMemory(_processHandle, address, buffer, (nuint)size, out nuint bytesRead)
            || bytesRead != (nuint)size)
        {
            throw new InvalidOperationException(
                $"ReadProcessMemory failed at 0x{address.ToInt64():X} (requested {size}, read {bytesRead}, Win32 {Marshal.GetLastWin32Error():X}).");
        }
        return buffer;
    }

    public int ReadInt32(IntPtr address) => BitConverter.ToInt32(ReadBytes(address, 4), 0);
    public long ReadInt64(IntPtr address) => BitConverter.ToInt64(ReadBytes(address, 8), 0);

    public IntPtr ReadPointer(IntPtr address)
    {
        var b = ReadBytes(address, _pointerSize);
        return _pointerSize == 8 ? new IntPtr(BitConverter.ToInt64(b, 0)) : new IntPtr((long)BitConverter.ToUInt32(b, 0));
    }

    public ushort ReadUInt16(IntPtr address) => BitConverter.ToUInt16(ReadBytes(address, 2), 0);
    public short ReadInt16(IntPtr address) => BitConverter.ToInt16(ReadBytes(address, 2), 0);
    public float ReadSingle(IntPtr address) => BitConverter.ToSingle(ReadBytes(address, 4), 0);
    public double ReadDouble(IntPtr address) => BitConverter.ToDouble(ReadBytes(address, 8), 0);
    public uint ReadUInt32(IntPtr address) => BitConverter.ToUInt32(ReadBytes(address, 4), 0);

    // ---- VB6-wide types --------------------------------------------------

    /// <summary>Read a BSTR given the pointer to the WCHAR data area.</summary>
    public string ReadBstr(IntPtr bstrPointer)
    {
        if (bstrPointer == IntPtr.Zero) return string.Empty;

        IntPtr prefix = BstrHelper.GetLengthPrefixAddress(bstrPointer);
        uint byteLen = ReadUInt32(prefix);
        if (byteLen == 0 || byteLen > 16 * 1024 * 1024) return string.Empty;

        var data = ReadBytes(bstrPointer, (int)byteLen);
        return BstrHelper.Decode(data);
    }

    /// <summary>Interpret a raw VARIANT (pbVariantValue) into a Vb6Value.</summary>
    public Vb6Value ReadVariant(IntPtr pVariant) => ReadVariantCore(pVariant, 0);

    private Vb6Value ReadVariantCore(IntPtr pVariant, int depth)
    {
        // VARIANT layout (16 bytes on x86): vt(0:2) r/w flags(2:4) padding(4:8) data(8:16)
        // On x64 the data field is 8 bytes and vt is the same.
        // vt is flags (0x2000 ARRAY, 0x4000 BYREF) over a 12-bit type; test the flags before the type.
        int vtRaw = ReadUInt16(pVariant);
        bool byRef = (vtRaw & 0x4000) != 0;
        bool isArray = (vtRaw & 0x2000) != 0;
        int baseVt = vtRaw & 0x0FFF;
        var vt = (VariantType)baseVt;

        IntPtr dataAddress = IntPtr.Add(pVariant, 8);
        if (byRef)
        {
            dataAddress = ReadPointer(dataAddress);
            if (dataAddress == IntPtr.Zero)
                return Vb6Value.Create(Vb6DataType.Empty, null);
        }

        if (isArray)
        {
            // ARRAY: the data field holds a SAFEARRAY*. ARRAY|BYREF: it holds a SAFEARRAY** (dereferenced above).
            IntPtr pSa = ReadPointer(dataAddress);
            return Vb6Value.Create(Vb6DataType.Array, ReadSafeArray(pSa, baseVt, depth));
        }

        if (vt == VariantType.VT_VARIANT)
        {
            // BYREF Variant wrapping another Variant (a ByRef Variant argument): follow it, bounded.
            if (!byRef)
                return Vb6Value.Create(Vb6DataType.Variant, "VT_VARIANT");
            if (depth >= MaxVariantDepth)
                return Vb6Value.Create(Vb6DataType.Variant, "<Variant nesting too deep>");
            return ReadVariantCore(dataAddress, depth + 1);
        }

        switch (vt)
        {
            case VariantType.VT_EMPTY:
                return Vb6Value.Create(Vb6DataType.Empty, null);
            case VariantType.VT_NULL:
                return Vb6Value.Create(Vb6DataType.Null, null);
            case VariantType.VT_I2:
                return Vb6Value.Create(Vb6DataType.Integer, ReadInt16(dataAddress));
            case VariantType.VT_I4:
                return Vb6Value.Create(Vb6DataType.Long, ReadInt32(dataAddress));
            case VariantType.VT_I1:
                return Vb6Value.Create(Vb6DataType.Integer, (sbyte)ReadBytes(dataAddress, 1)[0]);
            case VariantType.VT_UI1:
                return Vb6Value.Create(Vb6DataType.Byte, ReadBytes(dataAddress, 1)[0]);
            case VariantType.VT_UI2:
                return Vb6Value.Create(Vb6DataType.Integer, ReadUInt16(dataAddress));
            case VariantType.VT_UI4:
                return Vb6Value.Create(Vb6DataType.Long, ReadUInt32(dataAddress));
            case VariantType.VT_INT:
                return Vb6Value.Create(Vb6DataType.Long, ReadInt32(dataAddress));
            case VariantType.VT_UINT:
                return Vb6Value.Create(Vb6DataType.Long, ReadUInt32(dataAddress));
            case VariantType.VT_R4:
                return Vb6Value.Create(Vb6DataType.Single, ReadSingle(dataAddress));
            case VariantType.VT_R8:
                return Vb6Value.Create(Vb6DataType.Double, ReadDouble(dataAddress));
            case VariantType.VT_CY:
                return Vb6Value.Create(Vb6DataType.Currency, ReadInt64(dataAddress) / 10000m);
            case VariantType.VT_BOOL:
                return Vb6Value.Create(Vb6DataType.Boolean, ReadInt16(dataAddress) != 0);
            case VariantType.VT_ERROR:
                return Vb6Value.Create(Vb6DataType.Error, ReadInt32(dataAddress));
            case VariantType.VT_BSTR:
            {
                IntPtr bstrPtr = ReadPointer(dataAddress);
                return Vb6Value.Create(Vb6DataType.String, bstrPtr == IntPtr.Zero ? null : ReadBstr(bstrPtr));
            }
            case VariantType.VT_DISPATCH:
            case VariantType.VT_UNKNOWN:
            {
                IntPtr obj = ReadPointer(dataAddress);
                return Vb6Value.Create(Vb6DataType.Object, obj == IntPtr.Zero ? null : obj);
            }
            case VariantType.VT_DATE:
            {
                double oa = ReadDouble(dataAddress);
                return Vb6Value.Create(Vb6DataType.Date, OleDate.FromOADate(oa));
            }
            case VariantType.VT_DECIMAL:
                return Vb6Value.Create(Vb6DataType.Decimal, ReadDecimals(byRef ? dataAddress : pVariant));
            default:
                return Vb6Value.Create(Vb6DataType.Variant, $"VT_0x{vtRaw:X4}");
        }
    }

    private decimal ReadDecimals(IntPtr pVariant)
    {
        // Win32 DECIMAL, 16 bytes: wReserved(0, the VARTYPE when it sits in a VARIANT), scale(2), sign(3, 0x80 = negative), Hi32(4), Lo32(8), Mid32(12)
        var bytes = ReadBytes(pVariant, 16);
        return DecimalFromBytes(bytes);
    }

    /// <summary>
    /// Decodes a Windows DECIMAL (also the content of a Variant of subtype Decimal, whose first two bytes hold the VARTYPE):
    /// scale(2), sign(3), Hi32(4), Lo32(8), Mid32(12). This is NOT the .NET <c>decimal.GetBits</c> order (lo, mid, hi, flags);
    /// reading it that way turned a Decimal Variant into its own VARTYPE/scale dword.
    /// </summary>
    internal static decimal DecimalFromBytes(byte[] bytes)
    {
        byte scale = bytes[2];
        if (scale > 28) throw new InvalidOperationException($"not a DECIMAL: scale {scale}");
        bool negative = (bytes[3] & 0x80) != 0;
        int hi = BitConverter.ToInt32(bytes, 4);
        int lo = BitConverter.ToInt32(bytes, 8);
        int mid = BitConverter.ToInt32(bytes, 12);
        return new decimal(lo, mid, hi, negative, scale);
    }

    // ---- typed VB6 value decoding -----------------------------------------

    /// <summary>
    /// Decode a VB6-typed value at a target address. <paramref name="dereferencePointers"/>
    /// is the number of pointer hops to take first (1 for ByRef scalar/Object, 2 for ByRef
    /// String), so the caller can pass the stack slot directly.
    /// </summary>
    public Vb6Value ReadVb6Value(IntPtr address, Vb6DataType dataType, int dereferencePointers = 0)
    {
        if (address == IntPtr.Zero)
            return Vb6Value.Create(dataType == Vb6DataType.Variant ? Vb6DataType.Empty : dataType, null);

        IntPtr cell = address;
        for (int i = 0; i < dereferencePointers; i++)
        {
            cell = ReadPointer(cell);
            if (cell == IntPtr.Zero && i < dereferencePointers - 1)
                return Vb6Value.Create(dataType, null);
        }

        return DecodeCell(cell, dataType);
    }

    /// <summary>Non-throwing form of <see cref="ReadVb6Value"/> (invalid memory yields null + error).</summary>
    public Vb6Value? TryReadVb6Value(IntPtr address, Vb6DataType dataType, int dereferencePointers, out string? error)
    {
        error = null;
        try
        {
            return ReadVb6Value(address, dataType, dereferencePointers);
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
            return null;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Decode a set of class/UDT members out of an object at <paramref name="objectPtr"/>.
    /// Each member is read at <c>objectPtr + Offset</c>. Members whose memory cannot
    /// be read carry a null <see cref="LocalInfo.Value"/> and a human-readable Note.
    /// </summary>
    public IReadOnlyList<LocalInfo> DecodeMembers(IntPtr objectPtr, IReadOnlyList<DataMemberSymbol> members)
    {
        var result = new List<LocalInfo>(members.Count);
        foreach (var symbol in members)
        {
            if (symbol.UnresolvedReason != null)
            {
                result.Add(new LocalInfo
                {
                    Name = symbol.Name, DataType = symbol.DataType, TypeName = symbol.TypeName,
                    Note = $"layout unresolved: {symbol.UnresolvedReason}", LayoutUnresolved = true, CheckLayout = false,
                });
                continue;
            }

            IntPtr slot = new IntPtr(objectPtr.ToInt64() + symbol.Offset);
            if (symbol.NotDecodedReason != null)
            {
                result.Add(new LocalInfo
                {
                    Name = symbol.Name, DataType = symbol.DataType, TypeName = symbol.TypeName, Address = slot,
                    Note = symbol.NotDecodedReason, CheckLayout = false,
                });
                continue;
            }

            // stored inline: a fixed-length string, a fixed-size array, a user-defined Type
            if (symbol.FixedStringLength > 0 || symbol.InlineArrayDimensions > 0 || symbol.RawArray != null || symbol.UdtMembers != null)
            {
                result.Add(DecodeInlineMember(slot, symbol));
                continue;
            }

            Vb6Value? value = TryReadVb6Value(slot, symbol.IsEnum ? Vb6DataType.Long : symbol.DataType, symbol.DerefCount, out string? error);
            if (symbol.ElementUdtMembers != null && value?.Raw is Vb6ArrayInfo udtArray)
                value = Vb6Value.Create(Vb6DataType.Array, DecodeUdtElements(udtArray, symbol.ElementUdtMembers, symbol.ElementUdtSize, symbol.TypeName), value.SampleBytes);
            result.Add(new LocalInfo
            {
                Name = symbol.Name,
                // an object slot that held a small integer was decoded as a Long (an Enum declared in a referenced library)
                DataType = symbol.IsEnum ? Vb6DataType.Long : symbol.DataType == Vb6DataType.Object && value?.DataType == Vb6DataType.Long ? Vb6DataType.Long : symbol.DataType,
                TypeName = symbol.TypeName,
                Value = value,
                Address = slot,
                IsByRef = symbol.DerefCount > 0,
                Note = value == null ? error : null,
                ObjectMembers = (value?.Raw as Vb6ArrayInfo)?.AsObjectRef(),
                CheckLayout = !symbol.IsEnum,
            });
        }
        return result;
    }

    /// <summary>Decodes a member that is stored inline at <paramref name="slot"/> (see <see cref="DataMemberSymbol"/>).</summary>
    public LocalInfo DecodeInlineMember(IntPtr slot, DataMemberSymbol symbol)
    {
        try
        {
            if (symbol.FixedStringLength > 0)
            {
                var bytes = ReadBytes(slot, symbol.FixedStringLength * 2);
                return new LocalInfo
                {
                    Name = symbol.Name, DataType = Vb6DataType.String, TypeName = symbol.TypeName, Address = slot, CheckLayout = false,
                    Value = Vb6Value.Create(Vb6DataType.String, Encoding.Unicode.GetString(bytes), bytes),
                };
            }

            if (symbol.InlineArrayDimensions > 0)
            {
                // a 4-byte element VARTYPE, then the SAFEARRAY descriptor (the element data is elsewhere)
                var array = ReadSafeArray(IntPtr.Add(slot, 4));
                if (symbol.ElementUdtMembers != null) array = DecodeUdtElements(array, symbol.ElementUdtMembers, symbol.ElementUdtSize, symbol.TypeName);
                return new LocalInfo
                {
                    Name = symbol.Name, DataType = Vb6DataType.Array, TypeName = symbol.TypeName, Address = slot, CheckLayout = false,
                    Value = Vb6Value.Create(Vb6DataType.Array, array), ObjectMembers = array.AsObjectRef(),
                };
            }

            if (symbol.RawArray is { } raw)
            {
                var array = ReadRawArray(slot, raw);
                return new LocalInfo
                {
                    Name = symbol.Name, DataType = Vb6DataType.Array, TypeName = symbol.TypeName, Address = slot, CheckLayout = false,
                    Value = Vb6Value.Create(Vb6DataType.Array, array), ObjectMembers = array.AsObjectRef(),
                };
            }

            var nested = DecodeMembers(slot, symbol.UdtMembers!);
            return new LocalInfo
            {
                Name = symbol.Name, DataType = Vb6DataType.Udt, TypeName = symbol.TypeName, Address = slot, CheckLayout = false,
                Value = Vb6Value.Create(Vb6DataType.Udt, $"{symbol.TypeName} {{{nested.Count} member(s)}}"),
                ObjectMembers = new Vb6ObjectRef { Address = slot, TypeName = symbol.TypeName ?? "Type", Members = nested },
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
        {
            return new LocalInfo
            {
                Name = symbol.Name, DataType = symbol.DataType, TypeName = symbol.TypeName, Address = slot, CheckLayout = false,
                Note = ex.Message,
            };
        }
    }

    /// <summary>
    /// Decodes the elements of an array of user-defined Types: element i is at <c>DataPointer + i * cbElements</c>, its fields laid out
    /// from the Type declaration. The descriptor's element size must equal the layout's size, otherwise nothing is decoded and the
    /// array says so (the declaration does not match the memory).
    /// </summary>
    public Vb6ArrayInfo DecodeUdtElements(Vb6ArrayInfo header, IReadOnlyList<DataMemberSymbol> fields, int expectedSize, string? typeName)
    {
        if (header.Unallocated || header.Dimensions.Count == 0 || header.DataPointer == IntPtr.Zero)
            return header;
        string label = typeName ?? "Type";
        Vb6ArrayInfo Failed(string note) => new()
        {
            Descriptor = header.Descriptor, ElementVt = header.ElementVt, ElementType = Vb6DataType.Udt, ElementTypeName = typeName, Dimensions = header.Dimensions,
            TotalElements = header.TotalElements, DataPointer = header.DataPointer, ElementSize = header.ElementSize, Note = note,
        };
        if (header.ElementSize != expectedSize)
            return Failed($"elements are {header.ElementSize} bytes but type '{label}' is {expectedSize} bytes by its declaration: not decoded");

        int toRead = (int)Math.Min(header.TotalElements, MaxArrayElements);
        var values = new List<Vb6Value?>(toRead);
        var objects = new List<Vb6ObjectRef?>(toRead);
        for (int i = 0; i < toRead; i++)
        {
            try
            {
                IntPtr element = IntPtr.Add(header.DataPointer, i * header.ElementSize);
                var members = DecodeMembers(element, fields);
                values.Add(Vb6Value.Create(Vb6DataType.Udt, $"{label} {{{members.Count} member(s)}}"));
                objects.Add(new Vb6ObjectRef { Address = element, TypeName = label, Members = members });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
            {
                values.Add(null);
                objects.Add(null);
            }
        }
        return new Vb6ArrayInfo
        {
            Descriptor = header.Descriptor, ElementVt = header.ElementVt, ElementType = Vb6DataType.Udt, ElementTypeName = typeName, Dimensions = header.Dimensions,
            TotalElements = header.TotalElements, DataPointer = header.DataPointer, ElementSize = header.ElementSize,
            Elements = values, ElementObjects = objects, Truncated = header.TotalElements > toRead,
        };
    }

    /// <summary>A fixed-size array stored as raw elements inside a user-defined Type (no descriptor): the first dimension varies fastest.</summary>
    private Vb6ArrayInfo ReadRawArray(IntPtr start, RawArraySpec spec)
    {
        long total = 1;
        var dimensions = new List<Vb6ArrayDimension>(spec.Bounds.Count);
        foreach (var bound in spec.Bounds)
        {
            dimensions.Add(new Vb6ArrayDimension((int)bound.Lower, (uint)Math.Max(0, bound.Count)));
            total *= Math.Max(0, bound.Count);
        }
        int toRead = (int)Math.Min(total, MaxArrayElements);
        var elements = new List<Vb6Value?>(toRead);
        for (int i = 0; i < toRead; i++)
        {
            try { elements.Add(DecodeCell(IntPtr.Add(start, i * spec.ElementSize), spec.ElementType)); }
            catch (InvalidOperationException) { elements.Add(null); }
        }
        return new Vb6ArrayInfo
        {
            Descriptor = start, ElementType = spec.ElementType, Dimensions = dimensions, TotalElements = total,
            Elements = elements, Truncated = total > toRead,
        };
    }

    private Vb6Value DecodeCell(IntPtr cell, Vb6DataType dataType)
    {
        switch (dataType)
        {
            case Vb6DataType.Byte:
                return Scalar(Vb6DataType.Byte, cell, 1);
            case Vb6DataType.Integer:
                return Scalar(Vb6DataType.Integer, cell, 2);
            case Vb6DataType.Boolean:
            {
                var b = ReadBytes(cell, 2);
                return Vb6Value.Create(Vb6DataType.Boolean, BitConverter.ToInt16(b, 0) != 0, b);
            }
            case Vb6DataType.Long:
                return Scalar(Vb6DataType.Long, cell, 4);
            case Vb6DataType.Single:
                return Scalar(Vb6DataType.Single, cell, 4);
            case Vb6DataType.Double:
                return Scalar(Vb6DataType.Double, cell, 8);
            case Vb6DataType.Currency:
            {
                var b = ReadBytes(cell, 8);
                return Vb6Value.Create(Vb6DataType.Currency, BitConverter.ToInt64(b, 0) / 10000m, b);
            }
            case Vb6DataType.Date:
            {
                var b = ReadBytes(cell, 8);
                return Vb6Value.Create(Vb6DataType.Date, OleDate.FromOADate(BitConverter.ToDouble(b, 0)), b);
            }
            case Vb6DataType.String:
            {
                IntPtr bstr = ReadPointer(cell);
                var sample = ReadBytes(cell, _pointerSize);
                try
                {
                    return Vb6Value.Create(Vb6DataType.String, bstr == IntPtr.Zero ? null : ReadBstr(bstr), sample);
                }
                catch (InvalidOperationException)
                {
                    throw new InvalidOperationException(
                        $"the string pointer 0x{bstr.ToInt64():X} in this slot is not a readable BSTR (if several members look wrong, the member layout may be misaligned)");
                }
            }
            case Vb6DataType.Object:
            {
                IntPtr obj = ReadPointer(cell);
                // Windows reserves the first 64 KB: a slot declared with a non-intrinsic type that holds 1..0xFFFF cannot be an
                // object. It is an Enum (a Long) whose type is declared in a referenced library, so show the number.
                if (obj.ToInt64() is > 0 and < 0x10000)
                    return Vb6Value.Create(Vb6DataType.Long, (int)obj.ToInt64(), ReadBytes(cell, _pointerSize));
                return Vb6Value.Create(Vb6DataType.Object, obj == IntPtr.Zero ? null : obj, ReadBytes(cell, _pointerSize));
            }
            case Vb6DataType.Variant:
            {
                var variant = ReadVariant(cell);
                return Vb6Value.Create(variant.DataType, variant.Raw, ReadBytes(cell, Math.Min(16, variant.DataType is Vb6DataType.Decimal or Vb6DataType.Variant ? 16 : 8)));
            }
            case Vb6DataType.Decimal:
            {
                var b = ReadBytes(cell, 16);
                return Vb6Value.Create(Vb6DataType.Decimal, DecimalFromBytes(b), b);
            }
            case Vb6DataType.Array:
            {
                IntPtr sa = ReadPointer(cell);
                return Vb6Value.Create(Vb6DataType.Array, ReadSafeArray(sa), ReadBytes(cell, _pointerSize));
            }
            case Vb6DataType.Udt:
            {
                var sample = TryReadBytes(cell, 16);
                return Vb6Value.Create(Vb6DataType.Udt, sample, sample);
            }
            default:
                return Vb6Value.Create(dataType, null);
        }
    }

    private Vb6Value Scalar(Vb6DataType type, IntPtr cell, int size)
    {
        var b = ReadBytes(cell, size);
        object raw = type switch
        {
            Vb6DataType.Byte => (object)b[0],
            Vb6DataType.Integer => (object)BitConverter.ToInt16(b, 0),
            Vb6DataType.Long => (object)BitConverter.ToInt32(b, 0),
            Vb6DataType.Single => (object)BitConverter.ToSingle(b, 0),
            Vb6DataType.Double => (object)BitConverter.ToDouble(b, 0),
            _ => b[0],
        };
        return Vb6Value.Create(type, raw, b);
    }

    private byte[] TryReadBytes(IntPtr address, int size)
    {
        try { return ReadBytes(address, size); }
        catch (InvalidOperationException) { return Array.Empty<byte>(); }
    }

    // ---- writes ----------------------------------------------------------

    /// <summary>Write raw bytes (e.g. INT3 patching). Protects the page first.</summary>
    public void WriteBytes(IntPtr address, byte[] bytes)
    {
        if (!Kernel32.VirtualProtectEx(_processHandle, address, (nuint)bytes.Length,
                Kernel32.PAGE_EXECUTE_READWRITE, out uint old))
        {
            throw new InvalidOperationException(
                $"VirtualProtectEx failed at 0x{address.ToInt64():X} (Win32 {Marshal.GetLastWin32Error():X}).");
        }

        try
        {
            if (!Kernel32.WriteProcessMemory(_processHandle, address, bytes, (nuint)bytes.Length, out _))
            {
                throw new InvalidOperationException(
                    $"WriteProcessMemory failed at 0x{address.ToInt64():X} (Win32 {Marshal.GetLastWin32Error():X}).");
            }
        }
        finally
        {
            Kernel32.VirtualProtectEx(_processHandle, address, (nuint)bytes.Length, old, out _);
        }
    }

    public void Dispose()
    {
        if (_ownsHandle && _processHandle != IntPtr.Zero)
            Kernel32.CloseHandle(_processHandle);
    }
}
