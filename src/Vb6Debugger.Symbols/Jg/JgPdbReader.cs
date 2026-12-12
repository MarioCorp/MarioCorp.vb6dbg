using System.Buffers.Binary;

namespace Vb6Debugger.Symbols.Jg;

/// <summary>
/// Minimal reader for the legacy MSF 2.00 ("JG") container used by
/// pre-VC6-era PDBs such as the ones emitted by the VB6 linker.
/// Layout constants and stream assembly follow the Wine winedump
/// implementation (tools/winedump/pdb.c, include/wine/mscvpdb.h).
/// </summary>
public sealed class JgPdbReader
{
    public const string PdbMagic = "Microsoft C/C++ program database 2.00";
    private const int HeaderSize = 60;
    private const int TocSizeOffset = 52;

    public int BlockSize { get; }
    public int StreamCount { get; private set; }

    private readonly byte[] _image;
    private readonly long[] _sizes;
    private byte[] _toc;
    private int _tocBlockStart;

    private JgPdbReader(byte[] image)
    {
        _image = image;
        BlockSize = (int)ReadUInt32(image, 44);
        if (BlockSize < 16 || BlockSize > 1 << 20)
            throw new InvalidDataException($"Unsupported MSF2 block size {BlockSize}.");

        int tocSize = checked((int)ReadUInt32(image, TocSizeOffset));
        int nTocBlocks = (tocSize + BlockSize - 1) / BlockSize;
        var tocBlockList = new ushort[nTocBlocks];
        for (int i = 0; i < nTocBlocks; i++)
            tocBlockList[i] = ReadUInt16(image, HeaderSize + 2 * i);

        _toc = Reassemble(tocBlockList, tocSize);

        StreamCount = (int)ReadUInt32(_toc, 0);
        if (StreamCount < 0 || StreamCount > 64 * 1024)
            throw new InvalidDataException($"Implausible stream count {StreamCount}.");

        _sizes = new long[StreamCount];
        for (int i = 0; i < StreamCount; i++)
            _sizes[i] = ReadUInt32(_toc, 4 + i * 8);

        _tocBlockStart = 4 + StreamCount * 8;
    }

    public static bool IsMsf200(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < HeaderSize) return false;
            Span<byte> magic = stackalloc byte[40];
            fs.ReadExactly(magic);
            return System.Text.Encoding.ASCII.GetString(magic).Contains(PdbMagic, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static JgPdbReader? TryOpen(string path)
    {
        if (!IsMsf200(path)) return null;
        try
        {
            return new JgPdbReader(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    public long GetStreamSize(int id) => _sizes[id];

    public byte[] ReadStream(int id)
    {
        if (id < 0 || id >= StreamCount)
            throw new ArgumentOutOfRangeException(nameof(id));

        long size = _sizes[id];
        int nBlocks = size == 0 ? 0 : (int)((size + BlockSize - 1) / BlockSize);
        var blocks = new ushort[nBlocks];

        int cursor = _tocBlockStart;
        for (int i = 0; i < id; i++)
        {
            int prior = _sizes[i] == 0 ? 0 : (int)((_sizes[i] + BlockSize - 1) / BlockSize);
            cursor += prior * 2;
        }

        for (int j = 0; j < nBlocks; j++)
        {
            if (cursor + 2 > _toc.Length)
                throw new InvalidDataException("Stream block list extends past the TOC.");
            blocks[j] = ReadUInt16(_toc, cursor);
            cursor += 2;
        }

        return Reassemble(blocks, (int)size);
    }

    private byte[] Reassemble(ushort[] blocks, int size)
    {
        var stream = new byte[size];
        int pos = 0;
        for (int i = 0; i < blocks.Length && pos < size; i++)
        {
            int copy = Math.Min(BlockSize, size - pos);
            int src = blocks[i] * BlockSize;
            if (src < 0 || src + copy > _image.Length)
                throw new InvalidDataException($"Block {blocks[i]} is outside the file.");
            Array.Copy(_image, src, stream, pos, copy);
            pos += copy;
        }
        return stream;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}