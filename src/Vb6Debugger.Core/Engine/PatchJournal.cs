using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Vb6Debugger.Core.Interop;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// On-disk record of the INT3 patches this debugger process has written into a target. If the adapter dies abruptly (killed, crashed)
/// the patches stay in the target, and the next time such a line runs without a debugger the target raises an unhandled breakpoint
/// exception. The journal lets <see cref="PatchRepair"/> put the original bytes back.
/// Append-only text file, one line per change (cheap even when a step arms hundreds of addresses):
/// <c>H ownerPid ownerStartTicks targetPid targetStartTicks</c>, then <c>I address originalByte</c> / <c>R address</c>.
/// </summary>
public sealed class PatchJournal : IDisposable
{
    /// <summary>Folder of the journals; replaceable for tests.</summary>
    public static string Directory { get; set; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "vb6dbg", "patches");

    private readonly object _gate = new();
    private readonly HashSet<long> _live = new();
    private FileStream? _file;
    private bool _failed;

    public string? Path { get; private set; }

    /// <summary>Opens the journal for a target process; a failure to write is reported once and never stops debugging.</summary>
    public static PatchJournal ForTarget(uint targetPid)
    {
        var journal = new PatchJournal();
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var owner = Process.GetCurrentProcess();
            journal.Path = System.IO.Path.Combine(Directory, $"{targetPid}-{owner.Id}.log");
            journal._file = new FileStream(journal.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.WriteThrough);
            journal.Append($"H {owner.Id} {owner.StartTime.ToUniversalTime().Ticks} {targetPid} {StartTicks(targetPid)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            journal._failed = true;
        }
        return journal;
    }

    /// <summary>Start time (UTC ticks) of a process, 0 when it does not exist: with the pid it identifies a process even if the pid is reused.</summary>
    public static long StartTicks(uint pid)
    {
        try { return Process.GetProcessById((int)pid).StartTime.ToUniversalTime().Ticks; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return 0; }
    }

    public void Installed(IntPtr address, byte original)
    {
        lock (_gate) { _live.Add(address.ToInt64()); Append($"I {address.ToInt64():X} {original:X2}"); }
    }

    public void Removed(IntPtr address)
    {
        lock (_gate)
        {
            _live.Remove(address.ToInt64());
            Append($"R {address.ToInt64():X}");
            if (_live.Count == 0) Discard();
        }
    }

    /// <summary>The patches are all out of the target: the journal has nothing left to repair.</summary>
    public void Complete()
    {
        lock (_gate) { _live.Clear(); Discard(); }
    }

    private void Append(string line)
    {
        if (_file == null || _failed) return;
        try
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(line + "\n");
            _file.Write(bytes, 0, bytes.Length);
            _file.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _failed = true; }
    }

    private void Discard()
    {
        try { _file?.Dispose(); _file = null; if (Path != null) File.Delete(Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_live.Count == 0) Discard();
            else { try { _file?.Dispose(); } catch (IOException) { } _file = null; }     // patches remain: keep the journal for a repair
        }
    }
}

/// <summary>Puts the original bytes back where a dead debugger left INT3 patches (see <see cref="PatchJournal"/>).</summary>
public static class PatchRepair
{
    public sealed record Result(string Journal, uint TargetPid, int Restored, int AlreadyClean, int Skipped, string Message);

    /// <summary>
    /// Repairs every journal whose owning debugger process is gone. Journals of a live owner belong to a running session and are left alone.
    /// <paramref name="onlyTarget"/> limits the repair to one target pid; <paramref name="force"/> also repairs a journal whose owner is alive.
    /// </summary>
    public static IReadOnlyList<Result> Run(uint? onlyTarget = null, bool force = false)
    {
        var results = new List<Result>();
        if (!System.IO.Directory.Exists(PatchJournal.Directory)) return results;
        foreach (string file in System.IO.Directory.EnumerateFiles(PatchJournal.Directory, "*.log"))
        {
            try { results.Add(RepairOne(file, onlyTarget, force)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException)
            {
                results.Add(new Result(file, 0, 0, 0, 0, $"could not be processed: {ex.Message}"));
            }
        }
        return results.Where(r => r.Message.Length > 0).ToList();
    }

    /// <summary>Reads a journal that its owner may still hold open (a forced repair of a live session's file).</summary>
    private static string[] ReadLinesShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static Result RepairOne(string file, uint? onlyTarget, bool force)
    {
        string[] lines = ReadLinesShared(file);
        var header = lines.FirstOrDefault(l => l.StartsWith("H ", StringComparison.Ordinal))?.Split(' ')
                     ?? throw new FormatException("no header line");
        int ownerPid = int.Parse(header[1], CultureInfo.InvariantCulture);
        long ownerStart = long.Parse(header[2], CultureInfo.InvariantCulture);
        uint targetPid = uint.Parse(header[3], CultureInfo.InvariantCulture);
        long targetStart = long.Parse(header[4], CultureInfo.InvariantCulture);
        if (onlyTarget != null && onlyTarget != targetPid) return new Result(file, targetPid, 0, 0, 0, string.Empty);

        bool ownerAlive = PatchJournal.StartTicks((uint)ownerPid) == ownerStart && ownerStart != 0;
        if (ownerAlive && !force) return new Result(file, targetPid, 0, 0, 0, string.Empty);          // a running session owns these patches

        // replay: the patches that were installed and never removed
        var live = new Dictionary<long, byte>();
        foreach (string line in lines)
        {
            var parts = line.Split(' ');
            if (parts[0] == "I" && parts.Length == 3) live[long.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture)] = byte.Parse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            else if (parts[0] == "R" && parts.Length == 2) live.Remove(long.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        if (live.Count == 0) { File.Delete(file); return new Result(file, targetPid, 0, 0, 0, "nothing to repair"); }

        long currentStart = PatchJournal.StartTicks(targetPid);
        if (currentStart == 0 || currentStart != targetStart)
        {
            File.Delete(file);                                                                           // the target is gone (or the pid was reused): nothing to repair
            return new Result(file, targetPid, 0, 0, live.Count, "target process no longer exists; journal discarded");
        }

        IntPtr handle = Kernel32.OpenProcess(Kernel32.PROCESS_ALL_ACCESS, false, targetPid);
        if (handle == IntPtr.Zero)
            return new Result(file, targetPid, 0, 0, live.Count, $"cannot open process {targetPid} (Win32 {Marshal.GetLastWin32Error()}); run elevated");
        int restored = 0, clean = 0, skipped = 0;
        try
        {
            foreach (var (address, original) in live)
            {
                var buffer = new byte[1];
                if (!Kernel32.ReadProcessMemory(handle, new IntPtr(address), buffer, 1, out _)) { skipped++; continue; }
                if (buffer[0] != 0xCC) { clean++; continue; }                                            // not an INT3 any more: leave it alone
                if (!Kernel32.VirtualProtectEx(handle, new IntPtr(address), (nuint)1, Kernel32.PAGE_EXECUTE_READWRITE, out uint old)) { skipped++; continue; }
                bool ok = Kernel32.WriteProcessMemory(handle, new IntPtr(address), new[] { original }, 1, out _);
                Kernel32.VirtualProtectEx(handle, new IntPtr(address), (nuint)1, old, out _);
                if (ok) restored++; else skipped++;
            }
        }
        finally { Kernel32.CloseHandle(handle); }
        if (skipped == 0) File.Delete(file);
        return new Result(file, targetPid, restored, clean, skipped,
            $"{restored} patch(es) restored, {clean} already clean" + (skipped > 0 ? $", {skipped} could not be handled (journal kept)" : string.Empty));
    }
}
