using System.Text;
using Vb6Debugger.Core.Interop;

namespace Vb6Debugger.Core.Pefile;

/// <summary>
/// Minimal PE export-table reader for locating a named export (e.g.
/// DllGetClassObject) in a VB6-era 32-bit COM DLL. Works on the file on disk
/// so the CLI can compute target RVAs before a component is even loaded.
/// </summary>
public static class PeExportReader
{
    /// <summary>
    /// Return the image's preferred load address (IMAGE_OPTIONAL_HEADER.ImageBase).
    /// VB6/VC6-era DLLs disable ASLR, so the loader honours this fixed address.
    /// </summary>
    public static ulong FindImageBase(string imagePath)
    {
        byte[] b = File.ReadAllBytes(imagePath);
        if (b.Length < 0x40)
            throw new InvalidDataException($"{imagePath}: too small to be a PE image.");

        uint peOff = BitConverter.ToUInt32(b, 0x3C);
        ushort magic = BitConverter.ToUInt16(b, (int)peOff + 24);
        if (magic == 0x010B)
            return BitConverter.ToUInt32(b, (int)peOff + 24 + 28);
        if (magic == 0x020B)
            return BitConverter.ToUInt64(b, (int)peOff + 24 + 24);
        throw new InvalidDataException($"{imagePath}: unsupported optional-header magic 0x{magic:X4}.");
    }

    /// <summary>
    /// Read the loaded image's SizeOfImage field from a target process.
    /// Returns zero when the target memory does not contain a valid PE header.
    /// </summary>
    public static uint FindImageSize(IntPtr processHandle, IntPtr imageBase)
    {
        var dosHeader = new byte[64];
        if (!Kernel32.ReadProcessMemory(processHandle, imageBase, dosHeader, (nuint)dosHeader.Length, out _)
            || dosHeader[0] != (byte)'M'
            || dosHeader[1] != (byte)'Z')
            return 0;

        uint peOffset = BitConverter.ToUInt32(dosHeader, 0x3C);
        if (peOffset > 0x1000000)
            return 0;

        var ntHeaders = new byte[88];
        nuint ntHeadersRead;
        if (!Kernel32.ReadProcessMemory(
                processHandle,
                IntPtr.Add(imageBase, checked((int)peOffset)),
                ntHeaders,
                (nuint)ntHeaders.Length,
                out ntHeadersRead)
            || ntHeadersRead < 88
            || ntHeaders[0] != (byte)'P'
            || ntHeaders[1] != (byte)'E'
            || ntHeaders[2] != 0
            || ntHeaders[3] != 0)
            return 0;

        ushort magic = BitConverter.ToUInt16(ntHeaders, 24);
        if (magic != 0x010B && magic != 0x020B)
            return 0;

        return BitConverter.ToUInt32(ntHeaders, 24 + 56);
    }

    /// <summary>
    /// Scan <paramref name="imagePath"/> for <paramref name="exportName"/> and
    /// return its image RVA. Throws if the image is not a PE or the export is
    /// missing.
    /// </summary>
    public static uint FindExportRva(string imagePath, string exportName)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(exportName);

        byte[] b = File.ReadAllBytes(imagePath);
        if (b.Length < 0x40)
            throw new InvalidDataException($"{imagePath}: too small to be a PE image.");

        uint peOff = BitConverter.ToUInt32(b, 0x3C); // e_lfanew
        if (peOff == 0 || peOff + 24 > b.Length ||
            b[peOff] != (byte)'P' || b[peOff + 1] != (byte)'E' ||
            b[peOff + 2] != 0 || b[peOff + 3] != 0)
        {
            throw new InvalidDataException($"{imagePath}: not a PE image (bad signature).");
        }

        ushort numberOfSections = BitConverter.ToUInt16(b, (int)peOff + 6);
        ushort sizeOfOptionalHeader = BitConverter.ToUInt16(b, (int)peOff + 20);
        int opt = (int)peOff + 24;
        ushort magic = BitConverter.ToUInt16(b, opt);
        if (magic != 0x010B && magic != 0x020B)
            throw new InvalidDataException($"{imagePath}: unsupported optional-header magic 0x{magic:X4}.");

        // DataDirectory[0] (export table): PE32 -> optional+96, PE32+ -> optional+112.
        int exportDirOff = magic == 0x010B ? opt + 96 : opt + 112;
        uint exportRva = BitConverter.ToUInt32(b, exportDirOff);
        uint exportSize = BitConverter.ToUInt32(b, exportDirOff + 4);
        if (exportRva == 0)
            throw new InvalidDataException($"{imagePath}: no export directory.");

        int sectionsStart = opt + sizeOfOptionalHeader;
        int sectionsEnd = sectionsStart + numberOfSections * 40;
        if (sectionsEnd > b.Length)
            throw new InvalidDataException($"{imagePath}: truncated section table.");

        // IMAGE_EXPORT_DIRECTORY at exportRva.
        int d = RvaToOffset(b, sectionsStart, numberOfSections, exportRva);
        if (d + 40 > b.Length)
            throw new InvalidDataException($"{imagePath}: export directory out of bounds.");

        uint numberOfNames = BitConverter.ToUInt32(b, d + 24);
        uint addressOfFunctions = BitConverter.ToUInt32(b, d + 28);
        uint addressOfNames = BitConverter.ToUInt32(b, d + 32);
        uint addressOfNameOrdinals = BitConverter.ToUInt32(b, d + 36);

        for (uint i = 0; i < numberOfNames; i++)
        {
            uint nameRva = BitConverter.ToUInt32(b, RvaToOffset(b, sectionsStart, numberOfSections, addressOfNames) + (int)i * 4);
            string name = ReadAscii(b, RvaToOffset(b, sectionsStart, numberOfSections, nameRva));
            if (string.Equals(name, exportName, StringComparison.OrdinalIgnoreCase))
            {
                ushort ordinal = BitConverter.ToUInt16(
                    b, RvaToOffset(b, sectionsStart, numberOfSections, addressOfNameOrdinals) + (int)i * 2);
                return BitConverter.ToUInt32(
                    b, RvaToOffset(b, sectionsStart, numberOfSections, addressOfFunctions) + ordinal * 4);
            }
        }

        throw new InvalidDataException($"{imagePath}: export '{exportName}' not found.");
    }

    private static int RvaToOffset(byte[] b, int sectionsStart, ushort numberOfSections, uint rva)
    {
        for (int i = 0; i < numberOfSections; i++)
        {
            int s = sectionsStart + i * 40;
            uint va = BitConverter.ToUInt32(b, s + 12);
            uint vsize = BitConverter.ToUInt32(b, s + 8);
            uint rawSize = BitConverter.ToUInt32(b, s + 16);
            uint rawPtr = BitConverter.ToUInt32(b, s + 20);
            uint span = Math.Max(vsize, rawSize);
            if (rva >= va && rva < va + span)
                return (int)(rawPtr + (rva - va));
        }
        throw new InvalidDataException($"RVA 0x{rva:X} does not map to a section.");
    }

    private static string ReadAscii(byte[] b, int offset)
    {
        if (offset < 0 || offset >= b.Length) return string.Empty;
        int end = offset;
        while (end < b.Length && b[end] != 0) end++;
        return Encoding.ASCII.GetString(b, offset, end - offset);
    }
}