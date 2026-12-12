using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Vb6Debugger.Symbols;

public enum PeCodeViewKind
{
    None,
    Rsds,
    Nb10,
}

/// <summary>
/// Identity carried by a PE file's CodeView debug directory entry. RSDS is the
/// modern form (GUID + age); NB10 is the pre-VC7 form used by VB6/VC6 linker
/// output (32-bit signature + age, no GUID). Both encode the PDB file name the
/// image was linked against, which is the primary "stale pair" detector.
/// </summary>
public readonly record struct PeCodeViewIdentity(
    PeCodeViewKind Kind,
    Guid Guid,
    uint Signature,
    uint Age,
    string PdbName)
{
    public static readonly PeCodeViewIdentity None = new(PeCodeViewKind.None, Guid.Empty, 0u, 0u, "");
}

/// <summary>
/// Reads the CodeView (RSDS/NB10) debug directory entry from a PE image using
/// the framework-provided System.Reflection.Metadata PE reader. Zero native
/// dependencies; used to validate that a candidate PDB belongs to a component
/// DLL (PDB-name agreement plus signature/age comparison).
/// </summary>
public static class PeCodeViewReader
{
    /// <summary>
    /// Read the CodeView identity from the image, or <see cref="PeCodeViewIdentity.None"/>
    /// when the image has no usable CodeView entry.
    /// </summary>
    public static PeCodeViewIdentity ReadCodeViewIdentity(string imagePath)
    {
        if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
            return PeCodeViewIdentity.None;

        using var stream = File.OpenRead(imagePath);
        using var reader = new PEReader(stream);
        try
        {
            foreach (var entry in reader.ReadDebugDirectory())
            {
                if (entry.Type != DebugDirectoryEntryType.CodeView || entry.DataSize < 24)
                    continue;
                byte[]? blob = ReadRawCodeView(stream, entry);
                if (blob == null) continue;

                if (blob[0] == 'R' && blob[1] == 'S' && blob[2] == 'D' && blob[3] == 'S')
                {
                    Guid guid = new(blob.AsSpan(4, 16));
                    uint age = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(20));
                    return new PeCodeViewIdentity(PeCodeViewKind.Rsds, guid, 0u, age, ReadCString(blob, 24));
                }

                if (blob.Length >= 16 &&
                    blob[0] == 'N' && blob[1] == 'B' && blob[2] == '1' && blob[3] == '0')
                {
                    uint sig = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(8));
                    uint age = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(12));
                    return new PeCodeViewIdentity(PeCodeViewKind.Nb10, Guid.Empty, sig, age, ReadCString(blob, 16));
                }
            }
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidDataException)
        {
            return PeCodeViewIdentity.None;
        }
        return PeCodeViewIdentity.None;
    }

    private static byte[]? ReadRawCodeView(FileStream stream, DebugDirectoryEntry entry)
    {
        // For file-backed PE images DataPointer is a file offset (PointerToRawData
        // form). Bounds-check against the file so a corrupt pointer cannot throw.
        if (entry.DataPointer <= 0 || entry.DataSize <= 0) return null;
        long offset = entry.DataPointer;
        if (offset < 0 || offset + entry.DataSize > stream.Length) return null;

        var blob = new byte[entry.DataSize];
        stream.Position = offset;
        int read = 0;
        while (read < blob.Length)
        {
            int n = stream.Read(blob, read, blob.Length - read);
            if (n <= 0) return null;
            read += n;
        }
        return blob;
    }

    private static string ReadCString(byte[] bytes, int start)
    {
        if (start >= bytes.Length) return "";
        int end = start;
        while (end < bytes.Length && bytes[end] != 0) end++;
        return System.Text.Encoding.UTF8.GetString(bytes, start, end - start);
    }
}