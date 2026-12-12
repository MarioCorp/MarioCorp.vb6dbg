using System.Runtime.InteropServices;
using Vb6Debugger.Core.Interop;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// Installs/removes INT3 (0xCC) patches at breakpoint addresses in the target
/// process, saving the ORIGINAL first byte so execution resumes transparently.
///
/// Classic native-breakpoint dance:
///   install  -> save byte, write 0xCC
///   hit      -> remove patch, back up EIP by 1, single step, re-install patch
///   continue -> resume
/// </summary>
public sealed class BreakpointPatcher
{
    private const byte INT3 = 0xCC;

    private readonly IntPtr _processHandle;
    private readonly Dictionary<IntPtr, byte> _originalBytes = new();

    // Breakpoints are installed from both the adapter thread (set/configurationDone) and the
    // engine thread (module load, re-apply). Without this lock two installs of one address race:
    // the second read sees the first one's 0xCC and records it as the "original" instruction.
    private readonly object _gate = new();

    /// <summary>Last Win32 error from a failed install (or a synthetic code when the write verified but the read-back did not).</summary>
    public int LastInstallError { get; private set; }

    /// <summary>Last Win32 error from a failed read in <see cref="TryReadByte"/>.</summary>
    public int LastReadError { get; private set; }

    private readonly PatchJournal? _journal;

    public BreakpointPatcher(IntPtr processHandle, PatchJournal? journal = null)
    {
        _processHandle = processHandle;
        _journal = journal;
    }

    public bool Install(IntPtr address)
    {
        lock (_gate)
        {
            LastInstallError = 0;
            if (_originalBytes.ContainsKey(address)) return true;

            if (!TryReadByte(address, out byte original))
            {
                LastInstallError = LastReadError != 0 ? LastReadError : unchecked((int)0x80070057);
                return false;
            }

            // An untracked 0xCC is not ours: its real instruction byte is unknown, so recording it
            // would make the breakpoint impossible to restore. Refuse rather than corrupt the target.
            if (original == INT3)
            {
                LastInstallError = unchecked((int)0x80004005);
                return false;
            }

            if (!WriteByte(address, INT3))
            {
                LastInstallError = Marshal.GetLastWin32Error();
                return false;
            }

            // Transactional verification: read the patched byte back; only a confirmed
            // 0xCC counts as installed. A written-but-not-readable page yields a
            // synthetic error instead of silently succeeding.
            if (!TryReadByte(address, out byte verify) || verify != INT3)
            {
                LastInstallError = LastReadError != 0 ? LastReadError : unchecked((int)0xC0000006);
                return false;
            }

            _originalBytes[address] = original;
            _journal?.Installed(address, original);
            return true;
        }
    }

    public bool Remove(IntPtr address)
    {
        lock (_gate)
        {
            if (!_originalBytes.TryGetValue(address, out byte original)) return false;
            bool ok = WriteByte(address, original);
            if (ok) { _originalBytes.Remove(address); _journal?.Removed(address); }
            return ok;
        }
    }

    public bool IsPatched(IntPtr address)
    {
        lock (_gate) return _originalBytes.ContainsKey(address);
    }

    /// <summary>The saved original instruction byte for a patched address.</summary>
    public bool TryGetOriginalByte(IntPtr address, out byte original)
    {
        lock (_gate) return _originalBytes.TryGetValue(address, out original);
    }

    public IReadOnlyCollection<IntPtr> PatchedAddresses
    {
        get { lock (_gate) return _originalBytes.Keys.ToList(); }
    }

    /// <summary>Non-throwing byte read; useful for patch-verification diagnostics.</summary>
    public bool TryReadByte(IntPtr address, out byte value)
    {
        var buffer = new byte[1];
        if (Kernel32.ReadProcessMemory(_processHandle, address, buffer, 1, out _))
        {
            value = buffer[0];
            return true;
        }

        value = 0;
        LastReadError = (int)Kernel32.GetLastError();
        return false;
    }

    public void RemoveAll()
    {
        lock (_gate)
        {
            foreach (var addr in _originalBytes.Keys.ToList()) Remove(addr);
        }
    }

    private byte ReadByte(IntPtr address)
    {
        var buffer = new byte[1];
        if (!Kernel32.ReadProcessMemory(_processHandle, address, buffer, 1, out _))
            throw new InvalidOperationException($"ReadProcessMemory at 0x{address.ToInt64():X} failed (Win32 {Kernel32.GetLastError()}).");
        return buffer[0];
    }

    private bool WriteByte(IntPtr address, byte value)
    {
        if (!Kernel32.VirtualProtectEx(_processHandle, address, (nuint)1, Kernel32.PAGE_EXECUTE_READWRITE, out uint old))
            return false;
        var buffer = new[] { value };
        bool ok = Kernel32.WriteProcessMemory(_processHandle, address, buffer, 1, out _);
        Kernel32.VirtualProtectEx(_processHandle, address, (nuint)1, old, out _);
        return ok;
    }
}