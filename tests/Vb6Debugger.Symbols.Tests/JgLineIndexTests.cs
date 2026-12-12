using Vb6Debugger.Core.Tests;
using Vb6Debugger.Symbols.Dia;
using Vb6Debugger.Symbols.Jg;
using Xunit;

namespace Vb6Debugger.Symbols.Tests;

public class JgLineIndexTests
{
    [Fact]
    public void ParsesBlocksInsideModuleStream()
    {
        string obj = @"C:\Work\Test\src\ModuleA.OBJ";
        string source = @"C:\Work\Test\src\ModuleA.cls";
        byte[] module = Msf2TestBuilder.ModuleStream(
            obj,
            source,
            (1, new[] { (0x100u, 10), (0x200u, 20) }),
            (1, new[] { (0x300u, 30), (0x400u, 40), (0x500u, 50) }));

        byte[] image = Msf2TestBuilder.Build(module);
        string path = Path.Combine(Path.GetTempPath(), $"jg-test-{Guid.NewGuid():N}.pdb");
        try
        {
            File.WriteAllBytes(path, image);
            var index = JgLineIndex.TryLoad(path);
            Assert.NotNull(index);
            Assert.Equal(5, index.Lines.Count);

            var tenth = index.Lines.Single(l => l.LineNumber == 10);
            Assert.Equal(source, tenth.SourceFile);
            Assert.Equal(1, tenth.Segment);
            Assert.Equal(0x100u, tenth.SegmentOffset);

            Assert.Contains(index.Lines, l => l.LineNumber == 50 && l.SegmentOffset == 0x500u);
            Assert.Equal(new[] { source }, index.SourceFiles);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ToleratesZeroPaddingBetweenBlocks()
    {
        string source = @"C:\Work\Test\src\ModuleA.bas";
        byte[] module = Msf2TestBuilder.ModuleStream(
            @"C:\Work\Test\obj\ModuleA.OBJ",
            source,
            (1, new[] { (0x100u, 10) }));
        byte[] padded = Msf2TestBuilder.Build(module);
        string path = Path.Combine(Path.GetTempPath(), $"jg-test-{Guid.NewGuid():N}.pdb");
        try
        {
            File.WriteAllBytes(path, padded);
            var index = JgLineIndex.TryLoad(path);
            Assert.NotNull(index);
            Assert.True(index.Lines.Count >= 1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReturnsNullWhenNoModuleStreams()
    {
        byte[] image = Msf2TestBuilder.Build(new byte[] { 1, 2, 3 }, new byte[] { 4, 5, 6 });
        string path = Path.Combine(Path.GetTempPath(), $"jg-test-{Guid.NewGuid():N}.pdb");
        try
        {
            File.WriteAllBytes(path, image);
            Assert.Null(JgLineIndex.TryLoad(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Vb6FixtureFact]
    public void LoadsLineTableFromRealVb6Pdb()
    {
        var (_, pdb) = Vb6Fixtures.FirstPair!.Value;

        var index = JgLineIndex.TryLoad(pdb);
        Assert.NotNull(index);
        Assert.NotEmpty(index.Lines);
        Assert.NotEmpty(index.SourceFiles);
    }

    /// <summary>
    /// Invariant: a procedure lives in exactly one source file, so every line record of a function comes from one file. Records of
    /// another file's line stream that land in the function's address window (each stream has its own segment base) used to be
    /// mixed in; a line number of another class then became a second candidate for a breakpoint and the breakpoint stayed pending.
    /// </summary>
    [Vb6FixtureFact]
    public void EveryFunction_TakesItsLineRecordsFromOneSourceFile()
    {
        var offenders = new List<string>();
        foreach (var (dll, pdb) in Vb6Fixtures.Pairs)
        {
            using var provider = new DiaSymbolProvider();
            provider.Load(dll, pdb);
            foreach (var function in provider.EnumerateFunctions())
            {
                var files = function.Lines.Select(l => System.IO.Path.GetFileName(l.File)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (files.Count > 1)
                    offenders.Add($"{System.IO.Path.GetFileName(pdb)}: {function.Name} has lines from {string.Join(", ", files)}");
            }
        }
        Assert.True(offenders.Count == 0, $"{offenders.Count} function(s) mix source files, e.g. {string.Join("; ", offenders.Take(3))}");
    }

    private static DiaSymbolProvider LoadFixtureProvider()
    {
        var (dll, pdb) = Vb6Fixtures.FirstPair!.Value;
        var provider = new DiaSymbolProvider();
        provider.Load(dll, pdb);
        return provider;
    }

    /// <summary>
    /// Regression: a line start must resolve to its own line, and an address inside a line must
    /// resolve to the line that contains it, never to a line from another module's stream that
    /// shares the same segment-base arithmetic.
    /// </summary>
    [Vb6FixtureFact]
    public void ResolveLineByRva_ExactAndMidLineAddresses_MapToTheContainingLine()
    {
        using var provider = LoadFixtureProvider();

        int checkedExact = 0, checkedMid = 0;
        foreach (var function in provider.EnumerateFunctions().Where(f => f.Lines.Count > 1).Take(300))
        {
            var records = function.Lines
                .Select(l => (l.File, l.Line, Rva: (ulong)l.Address.ToInt64()))
                .OrderBy(r => r.Rva)
                .ToList();

            for (int i = 0; i < records.Count; i++)
            {
                var record = records[i];
                // Several statements can share one RVA; only assert when the RVA is unambiguous.
                if (records.Count(r => r.Rva == record.Rva) != 1) continue;

                var exact = provider.ResolveLineByRva(record.Rva);
                Assert.NotNull(exact);
                Assert.Equal(record.Line, exact!.Value.Line);
                Assert.Equal(Path.GetFileName(record.File), Path.GetFileName(exact.Value.File), ignoreCase: true);
                checkedExact++;

                ulong next = i + 1 < records.Count ? records[i + 1].Rva : record.Rva + 2;
                if (next > record.Rva + 1)
                {
                    var mid = provider.ResolveLineByRva(record.Rva + 1);
                    Assert.NotNull(mid);
                    Assert.Equal(record.Line, mid!.Value.Line);
                    checkedMid++;
                }
            }
        }

        Assert.True(checkedExact > 0, "fixture produced no unambiguous line records to check");
        Assert.True(checkedMid > 0, "fixture produced no mid-line addresses to check");
    }

    /// <summary>The post-INT3 address (function start + 1) must resolve to the same function.</summary>
    [Vb6FixtureFact]
    public void FindFunctionByRva_AtPostInt3Address_ResolvesContainingFunctionStart()
    {
        using var provider = LoadFixtureProvider();

        var function = provider.EnumerateFunctions().FirstOrDefault(f => f.Size > 2 && f.RelativeVirtualAddress != 0);
        Assert.NotNull(function);

        var atEntryPlusOne = provider.FindFunctionByRva(function!.RelativeVirtualAddress + 1);
        Assert.NotNull(atEntryPlusOne);
        Assert.Equal(function.Name, atEntryPlusOne!.Name);
        Assert.Equal(function.RelativeVirtualAddress, atEntryPlusOne.RelativeVirtualAddress);
    }
}
