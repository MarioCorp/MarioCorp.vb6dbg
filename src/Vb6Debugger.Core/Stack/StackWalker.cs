using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;

namespace Vb6Debugger.Core.Stack;

public sealed record StackFrameSymbol(
    string FunctionName,
    string SourceFile,
    int SourceLine,
    ulong Rva,
    ulong FunctionStartRva,
    ISymbolProvider? Provider);

public sealed class StackWalker
{
    private const int MaxFrames = 64;
    private const ulong MaxFrameDistance = 16 * 1024 * 1024;

    private readonly ProcessMemoryReader _memory;
    private readonly Func<IntPtr, StackFrameSymbol?> _resolve;

    public StackWalker(ProcessMemoryReader memory, Func<IntPtr, StackFrameSymbol?> resolve)
    {
        _memory = memory;
        _resolve = resolve;
    }

    public IReadOnlyList<StackFrame> Walk(
        IntPtr instructionPointer,
        IntPtr framePointer,
        IntPtr stackPointer,
        int maxFrames = MaxFrames,
        bool topFrameAtEntry = false)
    {
        maxFrames = Math.Clamp(maxFrames, 1, MaxFrames);
        var frames = new List<StackFrame>(maxFrames);
        IntPtr currentPc = instructionPointer;
        IntPtr currentFrame = framePointer;
        IntPtr currentStack = stackPointer;
        IntPtr returnAddress = IntPtr.Zero;

        for (int depth = 0; depth < maxFrames; depth++)
        {
            var symbol = _resolve(currentPc);
            frames.Add(new StackFrame
            {
                ReturnAddress = returnAddress,
                FramePointer = currentFrame,
                StackPointer = currentStack,
                InstructionPointer = currentPc,
                Rva = symbol?.Rva ?? 0,
                FunctionStartRva = symbol?.FunctionStartRva ?? 0,
                FunctionName = symbol?.FunctionName ?? $"0x{currentPc.ToInt64():X}",
                SourceFile = symbol?.SourceFile ?? string.Empty,
                SourceLine = symbol?.SourceLine ?? 0,
                IsEntryBreak = depth == 0 && topFrameAtEntry,
            });

            if (depth == 0 && topFrameAtEntry)
            {
                // Before the prologue EBP is still the caller's frame: the return address is at
                // [ESP], and the caller keeps its own EBP. Reading [EBP]/[EBP+4] here would skip
                // the caller entirely and report the caller's caller as frame 1.
                try
                {
                    uint entryReturn = _memory.ReadUInt32(currentStack);
                    if (entryReturn < 0x10000)
                        break;
                    returnAddress = new IntPtr((long)entryReturn);
                    currentPc = returnAddress;
                    currentStack = IntPtr.Add(currentStack, 4);
                    continue;
                }
                catch (InvalidOperationException)
                {
                    break;
                }
            }

            long frameAddress = currentFrame.ToInt64();
            if (frameAddress < 0x10000 || (frameAddress & 3) != 0)
                break;

            try
            {
                uint savedFrame = _memory.ReadUInt32(currentFrame);
                uint savedReturn = _memory.ReadUInt32(IntPtr.Add(currentFrame, 4));
                if (savedFrame <= (ulong)frameAddress ||
                    savedFrame - (ulong)frameAddress > MaxFrameDistance ||
                    savedReturn < 0x10000)
                    break;

                returnAddress = new IntPtr((long)savedReturn);
                currentFrame = new IntPtr((long)savedFrame);
                currentStack = IntPtr.Add(currentFrame, 8);
                currentPc = returnAddress;
            }
            catch (InvalidOperationException)
            {
                break;
            }
        }

        return frames;
    }
}