using System.Runtime.InteropServices;

namespace Vb6Debugger.Core.Interop;

public enum DebugEventType : uint
{
    EXCEPTION_DEBUG_EVENT = 1,
    CREATE_THREAD_DEBUG_EVENT = 2,
    CREATE_PROCESS_DEBUG_EVENT = 3,
    EXIT_THREAD_DEBUG_EVENT = 4,
    EXIT_PROCESS_DEBUG_EVENT = 5,
    LOAD_DLL_DEBUG_EVENT = 6,
    UNLOAD_DLL_DEBUG_EVENT = 7,
    OUTPUT_DEBUG_STRING_EVENT = 8,
    RIP_EVENT = 9
}

/// <summary>
/// A debuggable, manually-parsed VIEW of a DEBUG_EVENT. To avoid fragile
/// P/Invoke union marshaling (the info field is a C union), the raw event
/// is read as a byte buffer and interpreted per event type by this class.
/// </summary>
public sealed class DebugEvent
{
    public required DebugEventType Type { get; init; }
    public required uint ProcessId { get; init; }
    public required uint ThreadId { get; init; }

    // RAW_INFO layout (fields below are populated from DEBUG_EVENT.info):
    // For exception event, the payload starts with EXCEPTION_RECORD then dwFirstChance.
    public IntPtr ExceptionAddress { get; init; }
    public uint ExceptionCode { get; init; }
    public bool FirstChance { get; init; }

    /// <summary>For LOAD_DLL_DEBUG_EVENT: the base address the DLL was mapped at.</summary>
    public IntPtr ModuleBaseAddress { get; init; }

    /// <summary>True when this event's exception must be considered handled by the debuggee.</summary>
    public bool IsVb6Breakpoint =>
        ExceptionCode == ExceptionCodes.EXCEPTION_BREAKPOINT ||
        ExceptionCode == ExceptionCodes.WX86_BREAKPOINT;

    public bool IsSingleStep =>
        ExceptionCode == ExceptionCodes.EXCEPTION_SINGLE_STEP ||
        ExceptionCode == ExceptionCodes.WX86_SINGLE_STEP;

    public override string ToString() =>
        $"{Type} pid={ProcessId} tid={ThreadId} code=0x{ExceptionCode:X8} addr=0x{ExceptionAddress.ToInt64():X}";
}
