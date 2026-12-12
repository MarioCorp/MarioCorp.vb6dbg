using System.Text;

namespace Vb6Debugger.Symbols.Jg;

/// <summary>
/// Parses the line tables embedded in the per-module debug streams of an
/// MSF 2.00 PDB. Each VB6 module stream begins with a small header followed
/// by a Pascal-string path to the compiled .OBJ; at its tail it carries the
/// header line table: a Pascal-string source path followed by repeated
/// segments of { u16 segment; u16 nline; u32 offsets[nline]; u16 lines[nline] },
/// where a zero segment word marks alignment padding between segments.
/// </summary>
public sealed class JgLineIndex
{
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cls", ".bas", ".frm", ".ctl", ".dtx", ".vbp", ".log"
    };

    public IReadOnlyList<JgLineInfo> Lines { get; }

    private JgLineIndex(IReadOnlyList<JgLineInfo> lines) => Lines = lines;

    public static JgLineIndex? TryLoad(string pdbPath)
    {
        var reader = JgPdbReader.TryOpen(pdbPath);
        if (reader == null) return null;

        var allLines = new List<JgLineInfo>();
        for (int id = 0; id < reader.StreamCount; id++)
        {
            byte[] stream;
            try { stream = reader.ReadStream(id); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException)
            {
                continue;
            }

            string? objPath = TryGetModuleObjPath(stream);
            if (objPath == null) continue;

            // Each module stream holds its line table once, at the tail. The
            // source path is a Pascal string whose length byte can be at any
            // offset ending in a printable path; a shifted start produces the
            // same or a failing parse. Pick the candidate that consumes the
            // most of the remaining stream.
            JgLineInfo[]? best = null;
            foreach (var filePos in EnumerateSourceFilePascal(stream))
            {
                string file = Encoding.ASCII.GetString(stream, filePos + 1, stream[filePos]);
                var lines = ParseBlocks(stream, filePos + 1 + stream[filePos], file);
                if (lines.Length > 0 && (best == null || lines.Length > best.Length))
                    best = lines;
            }

            if (best != null)
                allLines.AddRange(best);
        }

        if (allLines.Count == 0) return null;
        return new JgLineIndex(allLines);
    }

    /// <summary>
    /// Source files referenced by line records, preserving stream order.
    /// </summary>
    public IReadOnlyList<string> SourceFiles =>
        Lines.Select(l => l.SourceFile).Distinct().ToList();

    private static string? TryGetModuleObjPath(byte[] stream)
    {
        if (stream.Length < 14) return null;
        if (stream[0] != 2 || stream[1] != 0 || stream[2] != 0 || stream[3] != 0) return null;

        string? path = TryReadPascal(stream, 12);
        if (path == null || path.Length < 5) return null;
        return path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".exp", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;
    }

    private static IEnumerable<int> EnumerateSourceFilePascal(byte[] stream)
    {
        for (int i = 0; i < stream.Length - 1; i++)
        {
            int len = stream[i];
            if (len < 8 || len > 260 || i + 1 + len >= stream.Length) continue;

            string? path = TryReadPascal(stream, i);
            if (path == null) continue;

            string ext = Path.GetExtension(path);
            if (!SourceExtensions.Contains(ext)) continue;
            if (path.IndexOfAny(new[] { '\\', '/' }) < 0) continue;

            yield return i;
        }
    }

    private static string? TryReadPascal(byte[] stream, int offset)
    {
        int len = stream[offset];
        if (len <= 0 || offset + 1 + len > stream.Length) return null;

        var sb = new StringBuilder(len);
        for (int k = 0; k < len; k++)
        {
            byte c = stream[offset + 1 + k];
            if (c < 32 || c > 126) return null;
            sb.Append((char)c);
        }
        return sb.ToString();
    }

    private static JgLineInfo[] ParseBlocks(byte[] stream, int pos, string sourceFile)
    {
        var lines = new List<JgLineInfo>();
        int end = stream.Length;
        while (pos + 4 <= end)
        {
            // Blocks are preceded by variable zero padding (0..3 bytes) and
            // separated by alignment pads; consume leading zero bytes.
            while (pos < end && stream[pos] == 0) pos++;
            if (pos + 4 > end) break;

            int segment = ReadUInt16(stream, pos);
            if (segment != 1) break;

            int nline = ReadUInt16(stream, pos + 2);
            if (nline <= 0 || nline > 8192) break;

            long blockLength = 4L + nline * 4L + nline * 2L;
            if (pos + blockLength > end) break;

            for (int k = 0; k < nline; k++)
            {
                uint offset = ReadUInt32(stream, pos + 4 + k * 4);
                int line = ReadUInt16(stream, pos + 4 + nline * 4 + k * 2);
                lines.Add(new JgLineInfo(sourceFile, line, segment, offset));
            }

            pos += (int)blockLength;
        }
        return lines.ToArray();
    }

    private static ushort ReadUInt16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset]
            | (data[offset + 1] << 8)
            | (data[offset + 2] << 16)
            | (data[offset + 3] << 24));
}