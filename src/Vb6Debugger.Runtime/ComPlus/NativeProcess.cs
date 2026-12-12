using System.Runtime.InteropServices;
using System.Text;

namespace Vb6Debugger.Runtime.ComPlus;

/// <summary>
/// Native process metadata helpers: command line (from the PEB) and full module
/// list (including WOW64 modules enumerated from a 64-bit enumerator) for a
/// live process. Fallbacks that use only documented Win32/ntdll APIs so the
/// locator has no dependency on WMI or late-bound COM.
/// </summary>
internal static partial class NativeProcess
{
    public const uint LIST_MODULES_ALL = 0x03;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_VM_READ = 0x0010;

    private const int ProcessCommandLineInformation = 60; // NtQueryInformationProcess info class

    /// <summary>
    /// Command line via NtQueryInformationProcess(ProcessCommandLineInformation).
    /// The kernel handles the WOW64↔caller translation internally, so no PEB
    /// structure guessing is required for 32- or 64-bit targets.
    /// </summary>
    public static string ReadCommandLine(uint pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) return string.Empty;
        try
        {
            int capacity = 512;
            var buffer = new byte[capacity];
            int status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buffer, (uint)capacity, out uint returned);

            if (status == STATUS_BUFFER_OVERFLOW || status == STATUS_BUFFER_TOO_SMALL)
            {
                capacity = (int)Math.Max(returned, capacity * 2);
                var retry = new byte[capacity];
                status = NtQueryInformationProcess(h, ProcessCommandLineInformation, retry, (uint)capacity, out returned);
                buffer = retry;
            }

            if (status != 0x00000000 || returned < 8) return string.Empty;

            // Decode the raw returned region. The first bytes form a UNICODE_STRING header
            // (Length/MaxLength/padding or an embedded pointer), which on some API versions
            // leaks a few garbage characters into the start of the decoded string. Locate the
            // real command line (the image path) instead of trusting fixed offsets.
            string raw = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(returned, (uint)buffer.Length)).TrimEnd('\0');
            int dllhost = raw.IndexOf("dllhost.exe", StringComparison.OrdinalIgnoreCase);
            return dllhost >= 0 ? raw[dllhost..] : raw;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private const int STATUS_BUFFER_TOO_SMALL = unchecked((int)0xC0000023);
    private const int STATUS_BUFFER_OVERFLOW = unchecked((int)0x80000005);

    /// <summary>All loaded modules including WOW64 ones, canonical full paths.</summary>
    public static List<string> EnumerateModulesEx(uint pid)
    {
        var result = new List<string>();
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) return result;

        try
        {
            if (!EnumProcessModulesEx(h, null, 0, out uint needed, LIST_MODULES_ALL)) return result;
            int count = (int)(needed / IntPtr.Size);
            var handles = new IntPtr[count];
            if (!EnumProcessModulesEx(h, handles, needed, out _, LIST_MODULES_ALL)) return result;

            var sb = new StringBuilder(512);
            foreach (var mod in handles)
            {
                sb.Clear();
                if (GetModuleFileNameExW(h, mod, sb, (uint)sb.Capacity) > 0)
                    result.Add(sb.ToString());
            }
        }
        finally
        {
            CloseHandle(h);
        }
        return result;
    }

    public static bool IsWow64(uint pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try { return IsWow64(h); }
        finally { CloseHandle(h); }
    }

    private static bool IsWow64(IntPtr h)
    {
        if (IntPtr.Size == 4) return false; // 32-bit caller debugging 32-bit target
        bool result = false;
        return IsWow64Process(h, out result) && result;
    }

    // ------------------------------------------------------------------ helpers

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr h, out bool wow64);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr h, int informationClass, byte[] info, uint length, out uint returnLength);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModulesEx(IntPtr h, IntPtr[]? lphModule, uint cb, out uint lpcbNeeded, uint dwFilterFlag);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameExW(IntPtr h, IntPtr hModule, StringBuilder lpFilename, uint nSize);
}