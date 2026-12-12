namespace Vb6Debugger.Core.Memory;

/// <summary>
/// OLE Automation VARTYPE constants as used by VB6 Variants.
/// </summary>
public enum VariantType : short
{
    VT_EMPTY = 0,
    VT_NULL = 1,
    VT_I2 = 2,          // 2-byte signed int (Integer)
    VT_I4 = 3,          // 4-byte signed int (Long)
    VT_R4 = 4,          // 4-byte float (Single)
    VT_R8 = 5,          // 8-byte float (Double)
    VT_CY = 6,          // Currency (8-byte scaled int, /10000)
    VT_DATE = 7,        // Date (8-byte OLE date)
    VT_BSTR = 8,        // BSTR string
    VT_DISPATCH = 9,    // IDispatch pointer (Object)
    VT_ERROR = 10,      // SCODE
    VT_BOOL = 11,       // Boolean (-1 True, 0 False)
    VT_VARIANT = 12,    // Nested Variant
    VT_UNKNOWN = 13,    // IUnknown pointer (Object)
    VT_DECIMAL = 14,    // Decimal
    VT_I1 = 16,         // signed 1-byte
    VT_UI1 = 17,        // unsigned 1-byte (Byte)
    VT_UI2 = 18,
    VT_UI4 = 19,
    VT_INT = 22,
    VT_UINT = 23,
    VT_ARRAY = 0x2000,  // SAFEARRAY
    VT_BYREF = 0x4000,  // ByRef
    VT_RESERVED = unchecked((short)0x8000)
}
