using System.Text;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Memory;

/// <summary>
/// Read-only SAFEARRAY decoding. Everything read here comes from a frozen target and may be stale
/// or garbage (a wrong frame, an uninitialised slot), so every size is validated before it is used,
/// every read is bounded, and failures become a note on the result instead of an exception.
/// </summary>
public sealed partial class ProcessMemoryReader
{
    /// <summary>Most elements decoded per array.</summary>
    public const int MaxArrayElements = 100;

    /// <summary>Most characters kept from a string element or a Variant-held string.</summary>
    public const int MaxElementStringChars = 128;

    /// <summary>Largest total element count accepted as a plausible array.</summary>
    private const long MaxPlausibleElements = int.MaxValue;

    private const int MaxVariantDepth = 3;
    private const int MaxDimensions = 60; // the oleaut32 / VB6 limit

    // SAFEARRAY feature flags
    private const ushort FADF_RECORD = 0x0020;
    private const ushort FADF_HAVEVARTYPE = 0x0080;
    private const ushort FADF_BSTR = 0x0100;
    private const ushort FADF_UNKNOWN = 0x0200;
    private const ushort FADF_DISPATCH = 0x0400;
    private const ushort FADF_VARIANT = 0x0800;

    /// <summary>
    /// Decode the SAFEARRAY at <paramref name="pSafeArray"/>. <paramref name="elementVtHint"/> is the
    /// element VARTYPE when the caller knows it (a Variant's vt without the flag bits), otherwise -1.
    /// </summary>
    public Vb6ArrayInfo ReadSafeArray(IntPtr pSafeArray, int elementVtHint = -1) =>
        ReadSafeArray(pSafeArray, elementVtHint, 0);

    private Vb6ArrayInfo ReadSafeArray(IntPtr pSafeArray, int elementVtHint, int depth)
    {
        if (pSafeArray == IntPtr.Zero)
            return new Vb6ArrayInfo { Unallocated = true, ElementVt = elementVtHint, ElementType = TypeOfVt(elementVtHint) };

        try
        {
            return ReadSafeArrayCore(pSafeArray, elementVtHint, depth);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException
                                       or IndexOutOfRangeException or OutOfMemoryException)
        {
            return new Vb6ArrayInfo
            {
                Descriptor = pSafeArray,
                ElementVt = elementVtHint,
                ElementType = TypeOfVt(elementVtHint),
                Note = $"unreadable SAFEARRAY at 0x{pSafeArray.ToInt64():X}: {ex.Message}",
            };
        }
    }

    private Vb6ArrayInfo ReadSafeArrayCore(IntPtr pSa, int elementVtHint, int depth)
    {
        // x86: cDims@0 fFeatures@2 cbElements@4 cLocks@8 pvData@12 rgsabound@16
        // x64: cDims@0 fFeatures@2 cbElements@4 cLocks@8 (pad) pvData@16 rgsabound@24
        int pvDataOffset = _pointerSize == 8 ? 16 : 12;
        int boundsOffset = pvDataOffset + _pointerSize;

        var header = ReadBytes(pSa, boundsOffset);
        ushort cDims = BitConverter.ToUInt16(header, 0);
        ushort features = BitConverter.ToUInt16(header, 2);
        uint cbElements = BitConverter.ToUInt32(header, 4);
        IntPtr pvData = _pointerSize == 8
            ? new IntPtr(BitConverter.ToInt64(header, pvDataOffset))
            : new IntPtr((long)BitConverter.ToUInt32(header, pvDataOffset));

        if (cDims == 0 || cDims > MaxDimensions)
            return Invalid(pSa, $"invalid SAFEARRAY: {cDims} dimension(s)");

        // The descriptor lists bounds right-to-left: rgsabound[0] is the LAST declared dimension and
        // rgsabound[cDims-1] the first, which is the one that varies fastest in memory. Reverse them
        // so Dimensions reads like the VB6 declaration (and like Ubound(a, n)).
        var boundBytes = ReadBytes(IntPtr.Add(pSa, boundsOffset), 8 * cDims);
        var dims = new List<Vb6ArrayDimension>(cDims);
        long total = 1;
        for (int d = cDims - 1; d >= 0; d--)
        {
            uint count = BitConverter.ToUInt32(boundBytes, d * 8);
            int lbound = BitConverter.ToInt32(boundBytes, d * 8 + 4);
            dims.Add(new Vb6ArrayDimension(lbound, count));
            total = checked(total * count);
            if (total > MaxPlausibleElements)
            {
                return new Vb6ArrayInfo
                {
                    Descriptor = pSa,
                    Dimensions = dims,
                    Note = $"invalid SAFEARRAY: more than {MaxPlausibleElements} elements",
                };
            }
        }

        // Element type: the caller's hint, else the vt stored just before the descriptor, else the flags.
        int vt = elementVtHint > 0 ? elementVtHint : -1;
        if (vt < 0 && (features & FADF_HAVEVARTYPE) != 0)
        {
            try { vt = ReadInt32(IntPtr.Subtract(pSa, 4)) & 0x0FFF; }
            catch (InvalidOperationException) { vt = -1; }
        }
        if (vt < 0)
        {
            if ((features & FADF_BSTR) != 0) vt = 8;
            else if ((features & FADF_VARIANT) != 0) vt = 12;
            else if ((features & FADF_DISPATCH) != 0) vt = 9;
            else if ((features & FADF_UNKNOWN) != 0) vt = 13;
        }

        var elementType = (features & FADF_RECORD) != 0 ? Vb6DataType.Udt : TypeOfVt(vt);
        int expected = (features & FADF_RECORD) != 0 ? (int)cbElements : ElementSizeOf(vt);

        Vb6ArrayInfo Header(string? note, IReadOnlyList<Vb6Value?>? elements = null, bool truncated = false) => new()
        {
            Descriptor = pSa,
            ElementVt = vt,
            ElementType = elementType,
            Dimensions = dims,
            TotalElements = total,
            DataPointer = pvData,
            ElementSize = (int)Math.Min(cbElements, int.MaxValue),
            Elements = elements ?? Array.Empty<Vb6Value?>(),
            Truncated = truncated,
            Note = note,
        };

        if (total == 0) return Header(null);
        if (vt < 0 || (features & FADF_RECORD) != 0)
            return Header((features & FADF_RECORD) != 0
                ? "elements are user-defined types (not decoded)"
                : $"element type unknown (cbElements={cbElements})");
        if (cbElements == 0 || expected <= 0 || cbElements != (uint)expected)
            return Header($"cbElements={cbElements} does not match element size {expected} for VT_{vt}; elements not decoded");
        if (pvData == IntPtr.Zero)
            return Header("array has no data pointer");

        int toRead = (int)Math.Min(total, MaxArrayElements);
        bool truncated2 = total > toRead;
        var elements2 = new List<Vb6Value?>(toRead);
        try
        {
            if (vt == 12)
            {
                // Variant elements are decoded one by one (each may itself hold a string or an array).
                for (int i = 0; i < toRead; i++)
                    elements2.Add(ReadVariantCore(IntPtr.Add(pvData, i * expected), depth + 1));
            }
            else
            {
                var block = ReadBytes(pvData, checked(toRead * expected));
                for (int i = 0; i < toRead; i++)
                    elements2.Add(DecodeScalarElement(vt, block, i * expected, depth));
            }
        }
        catch (InvalidOperationException ex)
        {
            // Keep what was decoded; the rest is unreadable.
            return Header($"element read failed after {elements2.Count} of {toRead}: {ex.Message}", elements2, truncated2);
        }

        return Header(null, elements2, truncated2);
    }

    private Vb6ArrayInfo Invalid(IntPtr pSa, string note) => new() { Descriptor = pSa, Note = note };

    private Vb6Value DecodeScalarElement(int vt, byte[] block, int offset, int depth)
    {
        switch (vt)
        {
            case 2: return Vb6Value.Create(Vb6DataType.Integer, BitConverter.ToInt16(block, offset));
            case 3:
            case 22: return Vb6Value.Create(Vb6DataType.Long, BitConverter.ToInt32(block, offset));
            case 19:
            case 23: return Vb6Value.Create(Vb6DataType.Long, BitConverter.ToUInt32(block, offset));
            case 4: return Vb6Value.Create(Vb6DataType.Single, BitConverter.ToSingle(block, offset));
            case 5: return Vb6Value.Create(Vb6DataType.Double, BitConverter.ToDouble(block, offset));
            case 6: return Vb6Value.Create(Vb6DataType.Currency, BitConverter.ToInt64(block, offset) / 10000m);
            case 7: return Vb6Value.Create(Vb6DataType.Date, OleDate.FromOADate(BitConverter.ToDouble(block, offset)));
            case 10: return Vb6Value.Create(Vb6DataType.Error, BitConverter.ToInt32(block, offset));
            case 11: return Vb6Value.Create(Vb6DataType.Boolean, BitConverter.ToInt16(block, offset) != 0);
            case 14:
            {
                var bytes = new byte[16];
                Array.Copy(block, offset, bytes, 0, 16);
                return Vb6Value.Create(Vb6DataType.Decimal, DecimalFromBytes(bytes));
            }
            case 16: return Vb6Value.Create(Vb6DataType.Integer, (short)(sbyte)block[offset]);
            case 17: return Vb6Value.Create(Vb6DataType.Byte, block[offset]);
            case 18: return Vb6Value.Create(Vb6DataType.Integer, (int)BitConverter.ToUInt16(block, offset));
            case 8:
            {
                IntPtr bstr = PointerFrom(block, offset);
                return Vb6Value.Create(Vb6DataType.String, bstr == IntPtr.Zero ? null : ReadBstrTruncated(bstr, MaxElementStringChars));
            }
            case 9:
            case 13:
            {
                IntPtr obj = PointerFrom(block, offset);
                return Vb6Value.Create(Vb6DataType.Object, obj == IntPtr.Zero ? null : obj);
            }
            default:
                return Vb6Value.Create(Vb6DataType.Unknown, null);
        }
    }

    private IntPtr PointerFrom(byte[] block, int offset) => _pointerSize == 8
        ? new IntPtr(BitConverter.ToInt64(block, offset))
        : new IntPtr((long)BitConverter.ToUInt32(block, offset));

    /// <summary>BSTR read that never pulls more than <paramref name="maxChars"/> characters.</summary>
    private string ReadBstrTruncated(IntPtr bstrPointer, int maxChars)
    {
        uint byteLen = ReadUInt32(BstrHelper.GetLengthPrefixAddress(bstrPointer));
        if (byteLen == 0) return string.Empty;
        if (byteLen > 16 * 1024 * 1024) return "<invalid string length>";

        int wanted = (int)Math.Min(byteLen, (uint)maxChars * 2);
        string text = BstrHelper.Decode(ReadBytes(bstrPointer, wanted & ~1));
        return byteLen > wanted ? text + "…" : text;
    }

    internal static Vb6DataType TypeOfVt(int vt) => vt switch
    {
        2 or 16 or 18 => Vb6DataType.Integer,
        3 or 19 or 22 or 23 => Vb6DataType.Long,
        4 => Vb6DataType.Single,
        5 => Vb6DataType.Double,
        6 => Vb6DataType.Currency,
        7 => Vb6DataType.Date,
        8 => Vb6DataType.String,
        9 or 13 => Vb6DataType.Object,
        10 => Vb6DataType.Error,
        11 => Vb6DataType.Boolean,
        12 => Vb6DataType.Variant,
        14 => Vb6DataType.Decimal,
        17 => Vb6DataType.Byte,
        _ => Vb6DataType.Unknown,
    };

    private int ElementSizeOf(int vt) => vt switch
    {
        16 or 17 => 1,
        2 or 11 or 18 => 2,
        3 or 4 or 10 or 19 or 22 or 23 => 4,
        5 or 6 or 7 => 8,
        8 or 9 or 13 => _pointerSize,
        12 => _pointerSize == 8 ? 24 : 16, // sizeof(VARIANT)
        14 => 16,
        _ => 0,
    };
}
