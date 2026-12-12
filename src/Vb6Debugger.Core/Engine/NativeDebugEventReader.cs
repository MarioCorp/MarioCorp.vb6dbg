using System.Runtime.InteropServices;
using Vb6Debugger.Core.Interop;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// Wraps WaitForDebugEvent + ContinueDebugEvent, parsing the raw
/// DEBUG_EVENT union buffer into a typed <see cref="DebugEvent"/>.
///
/// The native DEBUG_EVENT layout is:
///   DWORD  dwDebugEventCode;   // 0
///   DWORD  dwProcessId;        // 4
///   DWORD  dwThreadId;         // 8
///   union  u { ... }           // 12  -> varies by event; ~172 bytes
///
/// We only interpret the exception-info portion (common first part of the union).
/// </summary>
public sealed class NativeDebugEventReader
{
    private const int EVENT_HEADER_BYTES = 12;
    private const int EXCEPTION_RECORD_OFFSET = EVENT_HEADER_BYTES;

    private readonly bool _wow64;

    // A 64-bit debugger MUST pass wow64:true when the target is a 32-bit WOW64
    // process. WaitForDebugEvent then returns a WOW64_DEBUG_EVENT whose layout
    // differs from the native x64 DEBUG_EVENT (verified empirically on this box):
    //   LOAD_DLL  lpBaseOfDll      : 4 bytes @ buffer offset 24  (resolves 32-bit DLLs)
    //   EXCEPTION dwFirstChance     : 4 bytes @ buffer offset 12
    //   EXCEPTION ExceptionCode     : 4 bytes @ buffer offset 16
    //   EXCEPTION ExceptionAddress  : 8 bytes @ buffer offset 32 (WOW64 thunk is 64-bit)
    // Native (non-WOW64) targets use the DEBUGGER's own architecture layout.
    public NativeDebugEventReader(bool wow64 = false) => _wow64 = wow64;

    // DEBUG_EVENT is reported using the DEBUGGER's architecture for native
    // targets. On x64 the EXCEPTION_DEBUG_INFO union member is 152 bytes
    // (DWORD Code, DWORD Flags, DWORD64 ExceptionRecord, DWORD64 ExceptionAddress,
    //  DWORD NumberParameters, DWORD _align, DWORD64 ExceptionInformation[15])
    // followed by dwFirstChance. On x86 EXCEPTION_RECORD is 80 bytes and
    // ExceptionAddress is at offset 12 (a 32-bit pointer).
    private int ExceptionAddressOffset => _wow64
        ? EVENT_HEADER_BYTES + 20
        : (IntPtr.Size == 8 ? EXCEPTION_RECORD_OFFSET + 16 : EXCEPTION_RECORD_OFFSET + 12);

    private int FirstChanceOffset => _wow64
        ? EVENT_HEADER_BYTES
        : (IntPtr.Size == 8 ? EXCEPTION_RECORD_OFFSET + 152 : EXCEPTION_RECORD_OFFSET + 80);

    // LOAD_DLL_DEBUG_INFO.lpBaseOfDll: a pointer-sized field. On x64 it is at +8
    // (after hFile); on x86 at +4. For a WOW64 target it is a 4-byte value at
    // buffer offset 24 (verified: resolves the 32-bit component DLL correctly).
    private int ModuleBaseAddressOffset => _wow64
        ? EVENT_HEADER_BYTES + 12
        : EXCEPTION_RECORD_OFFSET + (IntPtr.Size == 8 ? 8 : 4);

    /// <summary>
    /// Reads a pointer-sized value from the event buffer at <paramref name="offset"/>.
    /// For a WOW64 target, lpBaseOfDll is a 4-byte value (32-bit module base).
    /// </summary>
    private long ReadPointer(IntPtr baseAddr, int offset, bool force32)
    {
        if (!force32 && IntPtr.Size == 8)
            return Marshal.ReadInt64(baseAddr, offset);
        return Marshal.ReadInt32(baseAddr, offset);
    }

    /// <summary>
    /// Blocks up to <paramref name="timeoutMs"/> waiting for a debug event in
    /// the process debugged on <paramref name="processId"/>.
    /// </summary>
    public bool Wait(out DebugEvent? dbgEvent, uint timeoutMs = 100, uint processId = 0)
    {
        dbgEvent = null;

        // Use a manually marshaled buffer sized to hold DEBUG_EVENT.
        int size = EVENT_HEADER_BYTES + 200;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            // Native DEBUG_EVENT passed by pointer.
            bool ok = WaitForDebugEvent(buf, timeoutMs);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 0x102 /* WAIT_TIMEOUT */ || err == 121 /* ERROR_SEM_TIMEOUT */)
                    return false;
                throw new InvalidOperationException($"WaitForDebugEvent failed (Win32 {err}).");
            }

            uint eventCode = (uint)Marshal.ReadInt32(buf, 0);
            uint pid = (uint)Marshal.ReadInt32(buf, 4);
            uint tid = (uint)Marshal.ReadInt32(buf, 8);
            IntPtr info = IntPtr.Add(buf, EVENT_HEADER_BYTES);

            var type = (DebugEventType)eventCode;
            uint exCode = 0;
            IntPtr exAddr = IntPtr.Zero;
            IntPtr moduleBase = IntPtr.Zero;
            bool firstChance = false;

            if (type == DebugEventType.EXCEPTION_DEBUG_EVENT)
            {
                // For WOW64, ExceptionCode is at buffer offset 16 (4 bytes); the
                // document says the union's first field differs from native.
                exCode = _wow64
                    ? (uint)Marshal.ReadInt32(buf, EVENT_HEADER_BYTES + 4)
                    : (uint)Marshal.ReadInt32(info, 0);
                exAddr = new IntPtr(ReadPointer(buf, ExceptionAddressOffset, force32: false));
                int fc = Marshal.ReadInt32(buf, FirstChanceOffset);
                firstChance = fc != 0;
            }
            else if (type == DebugEventType.LOAD_DLL_DEBUG_EVENT)
            {
                moduleBase = new IntPtr(ReadPointer(buf, ModuleBaseAddressOffset, force32: _wow64));
            }

            dbgEvent = new DebugEvent
            {
                Type = type,
                ProcessId = pid,
                ThreadId = tid,
                ExceptionCode = exCode,
                ExceptionAddress = exAddr,
                FirstChance = firstChance,
                ModuleBaseAddress = moduleBase
            };
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>Continue the debuggee after processing an event.</summary>
    public void Continue(DebugEvent evt, bool handled)
    {
        uint status = handled ? Kernel32.DBG_CONTINUE : Kernel32.DBG_EXCEPTION_NOT_HANDLED;
        if (!Kernel32.ContinueDebugEvent(evt.ProcessId, evt.ThreadId, status))
        {
            throw new InvalidOperationException(
                $"ContinueDebugEvent failed (Win32 {Marshal.GetLastWin32Error()}).");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WaitForDebugEvent(IntPtr lpDebugEvent, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ContinueDebugEvent(uint processId, uint threadId, uint continueStatus);
}
