using System.Runtime.InteropServices;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Stack;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Procedure-entry recognition (INT3 stop at start+1, or step stop exactly at start) and the
/// stack walk that follows from it. Stack memory is staged in a pinned buffer of THIS process.
/// </summary>
public sealed class EntryFrameTests
{
    private const ulong FnStart = 0x4000;

    [Theory]
    [InlineData(FnStart + 1, (byte)0xCC, true)]      // breakpoint on the first byte
    [InlineData(FnStart, null, true)]                // Step Into stop: patch restored, EIP rewound
    [InlineData(FnStart, (byte)0x90, true)]
    [InlineData(FnStart + 1, (byte)0x55, false)]     // one byte in, no INT3: prologue already running
    [InlineData(FnStart + 1, null, false)]
    [InlineData(FnStart + 3, (byte)0xCC, false)]     // INT3 inside the body (line breakpoint)
    [InlineData(FnStart + 0x20, (byte)0xCC, false)]
    public void IsAtEntry_ClassifiesStops(ulong rva, byte? previous, bool expected)
    {
        Assert.Equal(expected, EntryFrameDetector.IsAtEntry(rva, FnStart, previous));
    }

    [Fact]
    public void IsAtEntry_UnknownFunction_IsNeverEntry()
    {
        Assert.False(EntryFrameDetector.IsAtEntry(1, 0, 0xCC));
    }

    [Fact]
    public void Walk_AtEntry_ReportsCallerAsNextFrame_UsingReturnAddressAtEsp()
    {
        using var stack = new PinnedStack();
        const uint callerPc = 0x60001234;
        stack.WriteUInt32(0, callerPc); // [ESP] = return address, as left by `call`
        var esp = stack.Address;
        var callerEbp = new IntPtr(0x1000); // below the walker's plausibility floor: ends the walk

        using var reader = stack.NewReader();
        var frames = new StackWalker(reader, Resolve).Walk(
            new IntPtr(0x60000000 + (long)FnStart), callerEbp, esp, maxFrames: 8, topFrameAtEntry: true);

        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].IsEntryBreak);
        Assert.Equal("Callee", frames[0].FunctionName);
        Assert.False(frames[1].IsEntryBreak);
        Assert.Equal("Caller", frames[1].FunctionName);
        Assert.Equal(callerPc, (uint)frames[1].InstructionPointer.ToInt64());
        // The caller's own frame pointer is the EBP the thread still holds, and its stack
        // starts just above the popped return address.
        Assert.Equal(callerEbp, frames[1].FramePointer);
        Assert.Equal(esp + 4, frames[1].StackPointer);
    }

    [Fact]
    public void Walk_NotAtEntry_DoesNotFlagTopFrame()
    {
        using var stack = new PinnedStack();
        using var reader = stack.NewReader();
        var frames = new StackWalker(reader, Resolve).Walk(
            new IntPtr(0x60000000 + (long)FnStart + 0x30), new IntPtr(0x1000), stack.Address, maxFrames: 8);

        Assert.Single(frames);
        Assert.False(frames[0].IsEntryBreak);
    }

    private static StackFrameSymbol? Resolve(IntPtr pc)
    {
        long delta = pc.ToInt64() - 0x60000000;
        if (delta >= (long)FnStart && delta < (long)FnStart + 0x100)
            return new StackFrameSymbol("Callee", "a.cls", 10, (ulong)delta, FnStart, null);
        if (delta == 0x1234)
            return new StackFrameSymbol("Caller", "b.cls", 20, (ulong)delta, 0x1000, null);
        return null;
    }

    private sealed class PinnedStack : IDisposable
    {
        private readonly byte[] _bytes = new byte[64];
        private readonly GCHandle _handle;

        public PinnedStack() => _handle = GCHandle.Alloc(_bytes, GCHandleType.Pinned);

        public IntPtr Address => _handle.AddrOfPinnedObject();

        public void WriteUInt32(int offset, uint value) => BitConverter.GetBytes(value).CopyTo(_bytes, offset);

        public ProcessMemoryReader NewReader()
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var handle = Kernel32Ex.OpenProcess(0x0010, false, (uint)process.Id);
            return new ProcessMemoryReader(handle, ownsHandle: true, targetPointerSize: Marshal.SizeOf<IntPtr>());
        }

        public void Dispose() => _handle.Free();
    }
}
