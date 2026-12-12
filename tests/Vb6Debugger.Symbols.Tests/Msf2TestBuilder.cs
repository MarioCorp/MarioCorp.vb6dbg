using System.Text;

namespace Vb6Debugger.Symbols.Tests;

internal static class Msf2TestBuilder
{
    public const string MagicText = "Microsoft C/C++ program database 2.00";

    public static byte[] Build(params byte[][] streams)
    {
        const int blockSize = 512;
        int nStreams = streams.Length;

        var blockCounts = new int[nStreams];
        int blockListWords = 0;
        for (int i = 0; i < nStreams; i++)
        {
            blockCounts[i] = (streams[i].Length + blockSize - 1) / blockSize;
            blockListWords += blockCounts[i];
        }

        int tocSize = 4 + nStreams * 8 + blockListWords * 2;
        int nTocBlocks = (tocSize + blockSize - 1) / blockSize;

        // Block layout: 0 = header, 1..nTocBlocks = TOC, then stream blocks.
        int nextBlock = 1 + nTocBlocks;
        var streamBlocks = new int[nStreams][];
        for (int i = 0; i < nStreams; i++)
        {
            var list = new int[blockCounts[i]];
            for (int j = 0; j < list.Length; j++) list[j] = nextBlock++;
            streamBlocks[i] = list;
        }

        int totalBlocks = nextBlock;
        byte[] image = new byte[totalBlocks * blockSize];

        WriteHeader(image, blockSize, nStreams, tocSize, nTocBlocks, totalBlocks);

        // TOC block list order follows the stream order.
        byte[] toc = BuildToc(streams, blockSize, streamBlocks, nTocBlocks);
        for (int i = 0; i < nTocBlocks; i++)
            Array.Copy(toc, i * blockSize, image, (1 + i) * blockSize, blockSize);

        for (int i = 0; i < nStreams; i++)
        {
            for (int j = 0; j < blockCounts[i]; j++)
            {
                int offset = j * blockSize;
                int count = Math.Min(blockSize, streams[i].Length - offset);
                Array.Copy(streams[i], offset, image, streamBlocks[i][j] * blockSize, count);
            }
        }

        return image;
    }

    private static void WriteHeader(byte[] image, int blockSize, int nStreams, int tocSize, int nTocBlocks, int totalBlocks)
    {
        byte[] prefix = Encoding.ASCII.GetBytes(MagicText + "\r\n\x1a"); // 40 bytes
        Array.Copy(prefix, 0, image, 0, prefix.Length);
        image[40] = (byte)'J';
        image[41] = (byte)'G';
        WriteU32(image, 44, (uint)blockSize);
        WriteU16(image, 48, 0);
        WriteU16(image, 50, (ushort)totalBlocks);
        WriteU32(image, 52, (uint)tocSize);

        // TOC block list at offset 60.
        for (int i = 0; i < nTocBlocks; i++)
            WriteU16(image, 60 + i * 2, (ushort)(1 + i));
    }

    private static byte[] BuildToc(byte[][] streams, int blockSize, int[][] streamBlocks, int nTocBlocks)
    {
        int tocSize = 4 + streams.Length * 8 + streamBlocks.Sum(b => b.Length) * 2;
        byte[] toc = new byte[(long)nTocBlocks * blockSize];

        WriteU32(toc, 0, (uint)streams.Length);
        for (int i = 0; i < streams.Length; i++)
            WriteU32(toc, 4 + i * 8, (uint)streams[i].Length);

        int cursor = 4 + streams.Length * 8;
        foreach (var list in streamBlocks)
        {
            foreach (int block in list)
            {
                WriteU16(toc, cursor, (ushort)block);
                cursor += 2;
            }
        }
        return toc;
    }

    public static byte[] ModuleStream(string objPath, string sourceFile, params (int Segment, (uint Offset, int Line)[] Records)[] blocks)
    {
        var mem = new MemoryStream();
        using var w = new BinaryWriter(mem, Encoding.ASCII, leaveOpen: true);
        w.Write((byte)2); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
        w.Write((ushort)0); w.Write((ushort)1); w.Write(0u);
        WritePascal(w, objPath);
        WritePascal(w, System.IO.Path.GetFileNameWithoutExtension(objPath) + "::Foo");
        w.Write((ushort)4);
        w.Write(0x1000u); w.Write(0x2000u); w.Write(0x3000u);
        WritePascal(w, sourceFile);
        foreach (var block in blocks)
        {
            w.Write((ushort)block.Segment);
            w.Write((ushort)block.Records.Length);
            foreach (var (offset, _) in block.Records) w.Write(offset);
            foreach (var (_, line) in block.Records) w.Write((ushort)line);
        }
        return mem.ToArray();
    }

    private static void WritePascal(BinaryWriter w, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        w.Write((byte)bytes.Length);
        w.Write(bytes);
    }

    private static void WriteU16(byte[] target, int offset, ushort value)
    {
        target[offset] = (byte)(value & 0xFF);
        target[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteU32(byte[] target, int offset, uint value)
    {
        target[offset] = (byte)(value & 0xFF);
        target[offset + 1] = (byte)((value >> 8) & 0xFF);
        target[offset + 2] = (byte)((value >> 16) & 0xFF);
        target[offset + 3] = (byte)((value >> 24) & 0xFF);
    }
}