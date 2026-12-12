using Xunit;
using Vb6Debugger.Symbols.Jg;

namespace Vb6Debugger.Symbols.Tests;

public class JgPdbReaderTests
{
    [Fact]
    public void RoundTripsMultipleStreamsWithSingleAndMultiBlockSizes()
    {
        byte[] first = Msf2TestBuilder.Build(
            new byte[] { 1, 2, 3, 4 },
            Enumerable.Range(0, 700).Select(i => (byte)i).ToArray(),
            new byte[] { 9 });

        string path = Path.Combine(Path.GetTempPath(), $"jg-test-{Guid.NewGuid():N}.pdb");
        try
        {
            File.WriteAllBytes(path, first);
            var reader = JgPdbReader.TryOpen(path);
            Assert.NotNull(reader);
            Assert.Equal(512, reader.BlockSize);
            Assert.Equal(3, reader.StreamCount);

            Assert.Equal(4, reader.GetStreamSize(0));
            Assert.Equal(700, reader.GetStreamSize(1));
            Assert.Equal(1, reader.GetStreamSize(2));

            Assert.Equal(new byte[] { 1, 2, 3, 4 }, reader.ReadStream(0));
            Assert.Equal(Enumerable.Range(0, 700).Select(i => (byte)i).ToArray(), reader.ReadStream(1));
            Assert.Equal(new byte[] { 9 }, reader.ReadStream(2));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ZeroLengthStreamsAreHandled()
    {
        byte[] image = Msf2TestBuilder.Build(Array.Empty<byte>(), new byte[] { 1, 2 });
        string path = Path.Combine(Path.GetTempPath(), $"jg-test-{Guid.NewGuid():N}.pdb");
        try
        {
            File.WriteAllBytes(path, image);
            var reader = JgPdbReader.TryOpen(path);
            Assert.NotNull(reader);
            Assert.Equal(0, reader.GetStreamSize(0));
            Assert.Empty(reader.ReadStream(0));
            Assert.Equal(2, reader.GetStreamSize(1));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RejectsNonMsf2Files()
    {
        string path = Path.Combine(Path.GetTempPath(), $"jg-test-{Guid.NewGuid():N}.pdb");
        try
        {
            File.WriteAllBytes(path, new byte[256]);
            Assert.Null(JgPdbReader.TryOpen(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}