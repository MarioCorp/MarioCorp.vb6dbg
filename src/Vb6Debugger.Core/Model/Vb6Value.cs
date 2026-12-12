using System.Globalization;

namespace Vb6Debugger.Core.Model;

/// <summary>
/// A VB6 value: the decoded representation of data read from the
/// target process, together with its VB6 data type.
/// </summary>
public sealed class Vb6Value
{
    public required Vb6DataType DataType { get; init; }
    public required object? Raw { get; init; }

    /// <summary>Raw little-endian bytes read from the target for this value (for inspection).</summary>
    public byte[]? SampleBytes { get; init; }

    /// <summary>Human-readable display value, VB6-flavoured.</summary>
    public string DisplayValue => FormatValue();

    /// <summary>VB6 type name (e.g. "Long", "String", "Variant").</summary>
    public string TypeName => Raw is Vb6ArrayInfo array ? array.TypeText : DataType.ToVbTypeName();

    private string FormatValue()
    {
        if (Raw is Vb6ArrayInfo arrayInfo)
            return arrayInfo.Display;

        if (Raw is null)
        {
            return DataType switch
            {
                Vb6DataType.Null => "Null",
                Vb6DataType.Empty => "Empty",
                Vb6DataType.Variant => "Empty",
                // A null BSTR pointer is how VB6 stores an empty string, so show "" and not Nothing.
                Vb6DataType.String => "\"\"",
                _ => "Nothing",
            };
        }
        return DataType switch
        {
            Vb6DataType.Boolean => (bool)Raw ? "True" : "False",
            // ISO order: "03/04/2026" reads as March 4 or April 3 depending on the reader.
            Vb6DataType.Date when Raw is DateTime dt =>
                dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            // plain number, up to the 4 decimals a Currency holds (no culture-dependent symbol)
            Vb6DataType.Currency when Raw is decimal dc => dc.ToString("0.####", CultureInfo.InvariantCulture),
            Vb6DataType.Array when Raw is System.Array a => $"[Array: {a.Length}]",
            Vb6DataType.Array when Raw is IntPtr p => $"Array<0x{p.ToInt64():X}>",
            Vb6DataType.Object when Raw is IntPtr p => $"Object<0x{p.ToInt64():X}>",
            Vb6DataType.Udt when Raw is byte[] bytes => DumpHex(bytes),
            Vb6DataType.Udt when Raw is string text => text,
            Vb6DataType.Error when Raw is int scode => FormatError(scode),
            Vb6DataType.Decimal when Raw is decimal d => d.ToString(CultureInfo.InvariantCulture),
            Vb6DataType.String => $"\"{Raw}\"",
            _ when Raw is IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Raw.ToString() ?? string.Empty,
        };
    }

    /// <summary>A Variant of subtype Error holds an HRESULT; <c>CVErr(n)</c> stores 0x800A0000 | n, which VB6 shows as "Error n".</summary>
    private static string FormatError(int scode)
    {
        if ((scode & unchecked((int)0xFFFF0000)) == unchecked((int)0x800A0000)) return $"Error {scode & 0xFFFF}";
        if (scode == unchecked((int)0x80020004)) return "Error 448";   // DISP_E_PARAMNOTFOUND: an omitted optional argument
        return $"Error 0x{scode:X8}";
    }

    private static string DumpHex(byte[] bytes)
    {
        var sb = new System.Text.StringBuilder("UDT{");
        for (int i = 0; i < bytes.Length; i++)
            sb.Append(i == 0 ? $"{bytes[i]:X2}" : $" {bytes[i]:X2}");
        return sb.Append('}').ToString();
    }

    public static Vb6Value Create(Vb6DataType type, object? raw, byte[]? sampleBytes = null) =>
        new() { DataType = type, Raw = raw, SampleBytes = sampleBytes };
}
