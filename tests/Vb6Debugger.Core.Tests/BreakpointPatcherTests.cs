using Xunit;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Interop;

namespace Vb6Debugger.Core.Tests;

public class BreakpointPatcherTests
{
    [Fact]
    public void InstallsVerifiesReadBackAndRestoresOriginalByte()
    {
        IntPtr hProcess = Kernel32.GetCurrentProcess();
        IntPtr page = Kernel32.VirtualAllocEx(hProcess, IntPtr.Zero, 0x1000,
            Kernel32.MEM_COMMIT | Kernel32.MEM_RESERVE, Kernel32.PAGE_EXECUTE_READWRITE);
        Assert.NotEqual(IntPtr.Zero, page);
        try
        {
            byte[] original = { 0x8B, 0xE5, 0x90, 0x90 };
            WriteAt(hProcess, page, original);

            var patcher = new BreakpointPatcher(hProcess);
            Assert.True(patcher.Install(page));
            Assert.True(patcher.IsPatched(page));
            Assert.True(ReadByte(hProcess, page) == 0xCC, "INT3 must be readable back after install");

            Assert.True(patcher.Remove(page));
            Assert.False(patcher.IsPatched(page));
            Assert.True(ReadByte(hProcess, page) == original[0], "original byte must be restored");
        }
        finally
        {
            Kernel32.VirtualFreeEx(hProcess, page, 0, Kernel32.MEM_RELEASE);
        }
    }

    [Fact]
    public void ConcurrentInstallsOfOneAddress_KeepTheRealOriginalByte()
    {
        IntPtr hProcess = Kernel32.GetCurrentProcess();
        IntPtr page = Kernel32.VirtualAllocEx(hProcess, IntPtr.Zero, 0x1000,
            Kernel32.MEM_COMMIT | Kernel32.MEM_RESERVE, Kernel32.PAGE_EXECUTE_READWRITE);
        Assert.NotEqual(IntPtr.Zero, page);
        try
        {
            for (int round = 0; round < 200; round++)
            {
                WriteAt(hProcess, page, new byte[] { 0xC7, 0x45, 0xFC, 0x24 });
                var patcher = new BreakpointPatcher(hProcess);

                // The adapter thread and the engine thread both install the same breakpoint.
                Parallel.For(0, 8, _ => patcher.Install(page));

                Assert.True(patcher.TryGetOriginalByte(page, out byte saved));
                Assert.Equal(0xC7, saved);
                Assert.True(patcher.Remove(page));
                Assert.Equal(0xC7, ReadByte(hProcess, page));
            }
        }
        finally
        {
            Kernel32.VirtualFreeEx(hProcess, page, 0, Kernel32.MEM_RELEASE);
        }
    }

    [Fact]
    public void UntrackedInt3_IsRefusedNotRecordedAsTheOriginal()
    {
        IntPtr hProcess = Kernel32.GetCurrentProcess();
        IntPtr page = Kernel32.VirtualAllocEx(hProcess, IntPtr.Zero, 0x1000,
            Kernel32.MEM_COMMIT | Kernel32.MEM_RESERVE, Kernel32.PAGE_EXECUTE_READWRITE);
        Assert.NotEqual(IntPtr.Zero, page);
        try
        {
            WriteAt(hProcess, page, new byte[] { 0xCC, 0x90 });

            var patcher = new BreakpointPatcher(hProcess);

            Assert.False(patcher.Install(page));
            Assert.False(patcher.IsPatched(page));
            Assert.NotEqual(0, patcher.LastInstallError);
        }
        finally
        {
            Kernel32.VirtualFreeEx(hProcess, page, 0, Kernel32.MEM_RELEASE);
        }
    }

    [Fact]
    public void InstallReportsFailureOnUnreadableTarget()
    {
        IntPtr hProcess = Kernel32.GetCurrentProcess();

        var patcher = new BreakpointPatcher(hProcess);
        // An invalid (never-committed) address cannot be patched.
        Assert.False(patcher.Install(new IntPtr(0x7FFFFFFFFFFF)));
        Assert.NotEqual(0, patcher.LastInstallError);
    }

    private static byte ReadByte(IntPtr hProcess, IntPtr address)
    {
        var buffer = new byte[1];
        Assert.True(Kernel32.ReadProcessMemory(hProcess, address, buffer, 1, out _));
        return buffer[0];
    }

    private static void WriteAt(IntPtr hProcess, IntPtr address, byte[] data)
    {
        Assert.True(Kernel32.VirtualProtectEx(hProcess, address, (nuint)data.Length, Kernel32.PAGE_EXECUTE_READWRITE, out uint old));
        try
        {
            Assert.True(Kernel32.WriteProcessMemory(hProcess, address, data, (nuint)data.Length, out _));
        }
        finally
        {
            Kernel32.VirtualProtectEx(hProcess, address, (nuint)data.Length, old, out _);
        }
    }
}