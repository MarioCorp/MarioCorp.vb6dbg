using System.Text;

namespace Vb6Debugger.Core.Pefile;

/// <summary>
/// Fail-closed "is this VB6?" gate for a candidate COM in-proc server image.
/// A debuggable component must be a 32-bit x86 PE that imports the VB6 runtime
/// (MSVBVM60.DLL) and exports <c>DllGetClassObject</c>. Any other language
/// (C++ ATL/MFC, VB.NET mixed mode, Delphi, ...) fails at least one check and
/// is rejected with a layered reason so the debugger never patches a
/// non-VB6 surrogate. The checks run against the file on disk, mirroring the
/// existing DLL/PDB CodeView identity path.
/// </summary>
public static class Vb6ModuleVerifier
{
    private const ushort Pe32Magic = 0x010B;
    private const ushort Pe32PlusMagic = 0x020B;
    private const ushort MachineI386 = 0x014C;

    /// <summary>The VB6 runtime DLL name in the import table of every VB6 image.</summary>
    public const string Vb6RuntimeDll = "MSVBVM60.DLL";

    /// <summary>
    /// Verify <paramref name="imagePath"/> is a VB6 32-bit COM component.
    /// On success returns <c>true</c> with a <c>null</c> reason; on failure
    /// returns <c>false</c> and the layer responsible in <paramref name="reason"/>.
    /// Never throws for malformed or missing files — rejection is a first-class
    /// result, consistent with the plan's "report unavailable rather than guess".
    /// </summary>
    public static bool IsVb6Component(string imagePath, out string? reason)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            reason = $"image not found: {imagePath}";
            return false;
        }

        byte[] b;
        try { b = File.ReadAllBytes(imagePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"image unreadable: {ex.Message}";
            return false;
        }

        if (b.Length < 0x40)
        {
            reason = $"not a PE image (too small): {Path.GetFileName(imagePath)}";
            return false;
        }

        uint peOff = BitConverter.ToUInt32(b, 0x3C); // e_lfanew
        if (peOff == 0 || peOff + 24 > b.Length ||
            b[peOff] != (byte)'P' || b[peOff + 1] != (byte)'E' ||
            b[peOff + 2] != 0 || b[peOff + 3] != 0)
        {
            reason = $"not a PE image (bad signature): {Path.GetFileName(imagePath)}";
            return false;
        }

        ushort machine = BitConverter.ToUInt16(b, (int)peOff + 4);
        if (machine != MachineI386)
        {
            reason = $"not a 32-bit x86 image (machine=0x{machine:X4}): {Path.GetFileName(imagePath)}";
            return false;
        }

        ushort numberOfSections = BitConverter.ToUInt16(b, (int)peOff + 6);
        ushort sizeOfOptionalHeader = BitConverter.ToUInt16(b, (int)peOff + 20);
        if (numberOfSections == 0 || sizeOfOptionalHeader == 0)
        {
            reason = $"truncated PE headers: {Path.GetFileName(imagePath)}";
            return false;
        }

        int opt = (int)peOff + 24;
        ushort magic = BitConverter.ToUInt16(b, opt);
        if (magic != Pe32Magic)
        {
            reason = $"not a 32-bit PE (optional-header magic 0x{magic:X4}): {Path.GetFileName(imagePath)}";
            return false;
        }

        int exportDirOff = opt + 96;
        int importDirOff = opt + 104;

        int sectionsStart = opt + sizeOfOptionalHeader;
        int sectionsEnd = sectionsStart + numberOfSections * 40;
        if (sectionsEnd > b.Length)
        {
            reason = $"truncated section table: {Path.GetFileName(imagePath)}";
            return false;
        }

        if (!ImportsVb6Runtime(b, sectionsStart, numberOfSections, importDirOff))
        {
            reason = $"not a VB6 component: imports no {Vb6RuntimeDll} (C++/other-language COM image)";
            return false;
        }

        if (!ExportsDllGetClassObject(b, sectionsStart, numberOfSections, exportDirOff, out string? exportReason))
        {
            reason = exportReason ?? "no DllGetClassObject export (not a COM in-proc server)";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>
    /// The definitive discriminator: a VB6 ActiveX DLL links the VB6 runtime, so
    /// its import table names MSVBVM60.DLL. ATL/MFC, native, and managed COM
    /// images never do.
    /// </summary>
    private static bool ImportsVb6Runtime(byte[] b, int sectionsStart, ushort numberOfSections, int importDirOff)
    {
        if (importDirOff + 8 > b.Length) return false;
        uint importRva = BitConverter.ToUInt32(b, importDirOff);
        if (importRva == 0) return false;

        int d = RvaToOffset(b, sectionsStart, numberOfSections, importRva);
        if (d < 0 || d + 20 > b.Length) return false;

        // Array of IMAGE_IMPORT_DESCRIPTOR (20 bytes), terminated by an all-zero entry.
        for (int i = 0; d + i * 20 + 20 <= b.Length; i++)
        {
            int descriptor = d + i * 20;
            if (AllZero(b, descriptor, 20)) break; // end of import table

            uint nameRva = BitConverter.ToUInt32(b, descriptor + 12);
            int nameOffset = nameRva != 0 ? RvaToOffset(b, sectionsStart, numberOfSections, nameRva) : -1;
            if (nameOffset < 0) continue;

            string dllName = ReadAscii(b, nameOffset).Replace("/", "\\", StringComparison.Ordinal);
            if (string.Equals(dllName, Vb6RuntimeDll, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dllName, Vb6RuntimeDll[..^4], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool ExportsDllGetClassObject(byte[] b, int sectionsStart, ushort numberOfSections,
        int exportDirOff, out string? reason)
    {
        reason = null;
        if (exportDirOff + 8 > b.Length)
        {
            reason = "no export directory (not a COM in-proc server)";
            return false;
        }

        uint exportRva = BitConverter.ToUInt32(b, exportDirOff);
        if (exportRva == 0)
        {
            reason = "no export directory (not a COM in-proc server)";
            return false;
        }

        int raw = RvaToOffset(b, sectionsStart, numberOfSections, exportRva);
        if (raw + 40 > b.Length)
        {
            reason = "export directory out of bounds";
            return false;
        }

        uint numberOfNames = BitConverter.ToUInt32(b, raw + 24);
        uint addressOfNames = BitConverter.ToUInt32(b, raw + 32);

        for (uint i = 0; i < numberOfNames; i++)
        {
            int nameRvaOffset = RvaToOffset(b, sectionsStart, numberOfSections, addressOfNames);
            if (nameRvaOffset < 0 || nameRvaOffset + i * 4 + 4 > b.Length) break;
            uint nameRva = BitConverter.ToUInt32(b, nameRvaOffset + (int)i * 4);
            int nameOffset = RvaToOffset(b, sectionsStart, numberOfSections, nameRva);
            if (nameOffset < 0) continue;

            string name = ReadAscii(b, nameOffset);
            if (string.Equals(name, "DllGetClassObject", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        reason = "no DllGetClassObject export (not a COM in-proc server)";
        return false;
    }

    private static bool AllZero(byte[] b, int offset, int length)
    {
        for (int i = 0; i < length; i++)
            if (b[offset + i] != 0) return false;
        return true;
    }

    private static int RvaToOffset(byte[] b, int sectionsStart, ushort numberOfSections, uint rva)
    {
        for (int i = 0; i < numberOfSections; i++)
        {
            int s = sectionsStart + i * 40;
            if (s + 40 > b.Length) return -1;
            uint va = BitConverter.ToUInt32(b, s + 12);
            uint vsize = BitConverter.ToUInt32(b, s + 8);
            uint rawSize = BitConverter.ToUInt32(b, s + 16);
            uint rawPtr = BitConverter.ToUInt32(b, s + 20);
            uint span = Math.Max(vsize, rawSize);
            if (rva >= va && rva < va + span)
            {
                long offset = (long)rawPtr + (rva - va);
                return offset >= 0 && offset <= int.MaxValue ? (int)offset : -1;
            }
        }
        return -1;
    }

    private static string ReadAscii(byte[] b, int offset)
    {
        if (offset < 0 || offset >= b.Length) return string.Empty;
        int end = offset;
        while (end < b.Length && b[end] != 0)
        {
            end++;
            if (end - offset > 1024) break; // bound hostile names
        }
        return Encoding.ASCII.GetString(b, offset, end - offset);
    }
}