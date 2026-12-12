namespace Vb6Debugger.Core.Interop;

public static class ExceptionCodes
{
    public const uint EXCEPTION_BREAKPOINT = 0x80000003;
    public const uint WX86_BREAKPOINT = 0x4000001F;
    public const uint WX86_SINGLE_STEP = 0x4000001E;
    public const uint EXCEPTION_SINGLE_STEP = 0x80000004;
    public const uint EXCEPTION_ACCESS_VIOLATION = 0xC0000005;
    public const uint EXCEPTION_INT_DIVIDE_BY_ZERO = 0xC0000094;
    public const uint EXCEPTION_INT_OVERFLOW = 0xC0000095;
    public const uint EXCEPTION_ILLEGAL_INSTRUCTION = 0xC000001D;
    public const uint EXCEPTION_DATATYPE_MISALIGNMENT = 0x80000002;
    public const uint EXCEPTION_STACK_OVERFLOW = 0xC00000FD;
    public const uint EXCEPTION_ARRAY_BOUNDS_EXCEEDED = 0xC000008C;
    public const uint EXCEPTION_FLT_DIVIDE_BY_ZERO = 0xC000008E;
    public const uint EXCEPTION_PRIV_INSTRUCTION = 0xC0000096;
    public const uint EXCEPTION_GUARD_PAGE = 0x80000001;
    public const uint EXCEPTION_NONCONTINUABLE_EXCEPTION = 0xC0000025;

    /// <summary>VB6 raises these as catchable runtime errors (Err objects).</summary>
    public static bool IsVb6RuntimeError(uint code) => code switch
    {
        EXCEPTION_INT_DIVIDE_BY_ZERO or EXCEPTION_INT_OVERFLOW or
        EXCEPTION_ARRAY_BOUNDS_EXCEEDED or EXCEPTION_ACCESS_VIOLATION or
        EXCEPTION_STACK_OVERFLOW or EXCEPTION_ILLEGAL_INSTRUCTION => true,
        _ => false
    };
}
