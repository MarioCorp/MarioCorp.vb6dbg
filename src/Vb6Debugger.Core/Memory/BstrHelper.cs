using System.Text;

namespace Vb6Debugger.Core.Memory;

/// <summary>
/// BSTR helpers. A BSTR is a 4-byte length prefix (number of bytes,
/// excluding the trailing null) followed by WCHAR data and a null terminator.
/// Stored pointer points to the WCHAR data (after the length prefix).
/// </summary>
public static class BstrHelper
{
    public const uint PrefixInBytes = 4;

    /// <summary>
    /// Read the bstr pointer (points to WCHAR data) and return the target
    /// address of the length prefix.
    /// </summary>
    public static IntPtr GetLengthPrefixAddress(IntPtr bstrPointer) =>
        new(bstrPointer.ToInt64() - PrefixInBytes);

    /// <summary>Number of bytes in the string (before null terminator).</summary>
    public static int GetByteLength(uint prefixValue) => (int)prefixValue;

    public static int GetCharLength(uint prefixValue) => (int)prefixValue / sizeof(char);

    /// <summary>Decode raw BSTR byte payload into a .NET string.</summary>
    public static string Decode(byte[] bytes) =>
        Encoding.Unicode.GetString(bytes);
}
