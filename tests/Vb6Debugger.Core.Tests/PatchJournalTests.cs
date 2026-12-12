using System.Diagnostics;
using System.Runtime.InteropServices;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Interop;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// A debugger that is killed leaves its INT3 patches in the target. The journal records them; the repair puts the original bytes back,
/// but only for a journal whose debugger is gone (a live session's patches are not touched). The "target" here is this test process.
/// </summary>
[Collection("PatchJournal")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class PatchJournalTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vb6dbg-journal-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _previousFolder = PatchJournal.Directory;
    private readonly IntPtr _memory = Marshal.AllocHGlobal(64);
    private readonly uint _self = (uint)Environment.ProcessId;

    public PatchJournalTests()
    {
        Directory.CreateDirectory(_folder);
        PatchJournal.Directory = _folder;
        for (int i = 0; i < 64; i++) Marshal.WriteByte(_memory, i, 0x90);
    }

    public void Dispose()
    {
        PatchJournal.Directory = _previousFolder;
        Marshal.FreeHGlobal(_memory);
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private string WriteJournal(long ownerStartTicks, long targetStartTicks, int ownerPid, params string[] lines)
    {
        string path = Path.Combine(_folder, $"{_self}-{ownerPid}.log");
        File.WriteAllLines(path, new[] { $"H {ownerPid} {ownerStartTicks} {_self} {targetStartTicks}" }.Concat(lines));
        return path;
    }

    private static string ReadWhileOpen(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private long SelfStart => PatchJournal.StartTicks(_self);

    [Fact]
    public void DeadOwner_PatchesAreRestored_AndTheJournalIsRemoved()
    {
        Marshal.WriteByte(_memory, 5, 0xCC);                          // an INT3 the dead debugger left; the real instruction byte was 0x8B
        string journal = WriteJournal(ownerStartTicks: 1, SelfStart, ownerPid: 999_999, $"I {_memory.ToInt64() + 5:X} 8B");

        var results = PatchRepair.Run();

        Assert.Equal(0x8B, Marshal.ReadByte(_memory, 5));
        Assert.Equal(1, Assert.Single(results).Restored);
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public void RemovedPatches_AreNotRestored()
    {
        Marshal.WriteByte(_memory, 8, 0x90);                          // installed, then removed: the byte is the original again
        WriteJournal(1, SelfStart, 999_999, $"I {_memory.ToInt64() + 8:X} 90", $"R {_memory.ToInt64() + 8:X}");
        var results = PatchRepair.Run();
        Assert.Equal(0x90, Marshal.ReadByte(_memory, 8));
        Assert.Empty(Directory.GetFiles(_folder));                    // nothing left to repair: the journal is gone
        Assert.All(results, r => Assert.Equal(0, r.Restored));
    }

    [Fact]
    public void ALiveOwner_IsLeftAlone_UnlessForced()
    {
        Marshal.WriteByte(_memory, 10, 0xCC);
        long ownerStart = PatchJournal.StartTicks(_self);              // this very process is the "owner": a running session
        string journal = WriteJournal(ownerStart, SelfStart, (int)_self, $"I {_memory.ToInt64() + 10:X} 55");

        PatchRepair.Run();
        Assert.Equal(0xCC, Marshal.ReadByte(_memory, 10));            // untouched
        Assert.True(File.Exists(journal));

        var forced = PatchRepair.Run(force: true);
        Assert.Equal(0x55, Marshal.ReadByte(_memory, 10));
        Assert.Equal(1, Assert.Single(forced).Restored);
    }

    [Fact]
    public void ByteThatIsNoLongerAnInt3_IsNotOverwritten()
    {
        Marshal.WriteByte(_memory, 12, 0x41);                          // the code at that address changed since: do not write the old byte over it
        WriteJournal(1, SelfStart, 999_999, $"I {_memory.ToInt64() + 12:X} 8B");
        var results = PatchRepair.Run();
        Assert.Equal(0x41, Marshal.ReadByte(_memory, 12));
        Assert.Equal(1, Assert.Single(results).AlreadyClean);
    }

    [Fact]
    public void ATargetThatIsNotTheSameProcess_IsNeverTouched()
    {
        Marshal.WriteByte(_memory, 14, 0xCC);
        string journal = WriteJournal(1, targetStartTicks: SelfStart + 12345, 999_999, $"I {_memory.ToInt64() + 14:X} 8B");   // a pid that was reused by another process
        var results = PatchRepair.Run();
        Assert.Equal(0xCC, Marshal.ReadByte(_memory, 14));
        Assert.Contains("no longer exists", Assert.Single(results).Message);
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public void ThePatcher_JournalsEveryInstall_AndDropsTheJournalWhenTheLastPatchIsRemoved()
    {
        using var process = Process.GetCurrentProcess();
        IntPtr handle = Kernel32.OpenProcess(Kernel32.PROCESS_ALL_ACCESS, false, _self);
        try
        {
            var journal = PatchJournal.ForTarget(_self);
            var patcher = new BreakpointPatcher(handle, journal);
            IntPtr a = IntPtr.Add(_memory, 20), b = IntPtr.Add(_memory, 21);

            Assert.True(patcher.Install(a));
            Assert.True(patcher.Install(b));
            string text = ReadWhileOpen(journal.Path!);
            Assert.Contains($"I {a.ToInt64():X} 90", text);
            Assert.Contains($"I {b.ToInt64():X} 90", text);

            Assert.True(patcher.Remove(a));
            Assert.True(File.Exists(journal.Path));                   // b is still patched
            Assert.True(patcher.Remove(b));
            Assert.False(File.Exists(journal.Path));                  // nothing left: no journal
        }
        finally { Kernel32.CloseHandle(handle); }
    }

    [Fact]
    public void AnAdapterThatDiesWithPatchesInstalled_LeavesAJournalTheRepairCanUse()
    {
        IntPtr handle = Kernel32.OpenProcess(Kernel32.PROCESS_ALL_ACCESS, false, _self);
        try
        {
            var journal = PatchJournal.ForTarget(_self);
            var patcher = new BreakpointPatcher(handle, journal);
            IntPtr a = IntPtr.Add(_memory, 30);
            Assert.True(patcher.Install(a));
            Assert.Equal(0xCC, Marshal.ReadByte(a));
            journal.Dispose();                                         // the adapter is gone; the patch is still in the target

            // the owner (this process) is alive, so a normal run leaves it; a repair of that target with force restores it
            PatchRepair.Run(onlyTarget: _self, force: true);
            Assert.Equal(0x90, Marshal.ReadByte(a));
        }
        finally { Kernel32.CloseHandle(handle); }
    }
}
