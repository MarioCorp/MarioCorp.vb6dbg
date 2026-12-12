namespace Vb6Debugger.Core.Stack;

/// <summary>
/// Decides whether a stopped thread sits at a procedure ENTRY, i.e. before the prologue
/// (<c>push ebp; mov ebp, esp</c>) has run. At that point EBP still belongs to the CALLER,
/// the return address is at [ESP] and stack arguments start at [ESP+4].
///
/// Two stop mechanisms put a thread there:
/// - an INT3 breakpoint installed on the first byte of the procedure: EIP is one byte past it
///   (<c>functionStart + 1</c>) and the patched byte still reads 0xCC;
/// - a source step (Step Into) whose temporary patch was at the procedure's first line record,
///   which equals the procedure start: the engine restores the byte and rewinds EIP, so EIP is
///   exactly <c>functionStart</c> and no 0xCC remains.
/// </summary>
public static class EntryFrameDetector
{
    public const byte Int3 = 0xCC;

    /// <param name="rva">RVA of the stop instruction pointer.</param>
    /// <param name="functionStartRva">RVA of the first byte of the containing procedure (0 = unknown).</param>
    /// <param name="byteBeforePc">The byte at EIP-1 in the target, or null when it could not be read.</param>
    public static bool IsAtEntry(ulong rva, ulong functionStartRva, byte? byteBeforePc)
    {
        if (functionStartRva == 0)
            return false;
        if (rva == functionStartRva)
            return true;
        return rva == functionStartRva + 1 && byteBeforePc == Int3;
    }
}
