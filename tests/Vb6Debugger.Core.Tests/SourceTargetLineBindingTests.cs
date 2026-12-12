using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>The preflight must report what a breakpoint will do: bind exactly, snap forward, or stay pending.</summary>
public class SourceTargetLineBindingTests
{
    private sealed class Provider : ISymbolProvider
    {
        private readonly string _file;
        private readonly SourceLineRecord[] _records;
        public Provider(string file, params SourceLineRecord[] records) { _file = file; _records = records; }
        public void Load(string imagePath, string? pdbPath) { }
        public bool IsLoaded => true;
        public FunctionSymbol? FindFunctionByRva(ulong rva) => null;
        public SourceLocation? ResolveLineByRva(ulong rva) => null;
        public FunctionSymbol? FindFunctionByName(string name) => null;
        public IReadOnlyList<FunctionSymbol> EnumerateFunctions(string? prefix = null) => Array.Empty<FunctionSymbol>();
        public IReadOnlyList<ParameterSymbol> FindParametersByRva(ulong rva) => Array.Empty<ParameterSymbol>();
        public IReadOnlyList<LocalSymbol> FindLocalsByRva(ulong rva) => Array.Empty<LocalSymbol>();
        public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName) => Array.Empty<DataMemberSymbol>();
        public string? FindClassOfFunctionByRva(ulong rva) => null;
        public IReadOnlyList<string> EnumerateSourceFiles() => new[] { _file };
        public IReadOnlyList<SourceLineRecord> FindLinesBySourceFile(string sourceFile) => _records;
        public void Dispose() { }
    }

    private static SourceLineRecord L(int line, uint rva, string fn, uint fnRva)
        => new() { SourceFile = "/d/app/p/C.cls", LineNumber = line, Rva = rva, FunctionName = fn, FunctionRva = fnRva };

    private static SourceTargetCandidate Resolve(int line)
    {
        string root = Path.Combine(Path.GetTempPath(), "vb6test_linebinding");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "p.pdb"), new byte[1]);
        File.WriteAllBytes(Path.Combine(root, "p.dll"), new byte[1]);
        var provider = new Provider("/d/app/p/C.cls",
            L(10, 0x1010, "C::A", 0x1000), L(12, 0x1020, "C::A", 0x1000), L(15, 0x1030, "C::A", 0x1000),
            L(25, 0x2010, "C::B", 0x2000), L(30, 0x2020, "C::B", 0x2000));
        var resolver = new Vb6SourceTargetResolver(_ => provider, identityValidator: (_, _) => (true, null));
        var result = resolver.Resolve(@"D:\app\p\C.cls", new[] { root }, null, line);
        Assert.True(result.Resolved, result.Reason);
        return result.Selected!;
    }

    [Fact]
    public void LineWithARecord_IsExact()
    {
        var c = Resolve(12);
        Assert.True(c.HasRequestedLine);
        Assert.True(c.RequestedLineBinds);
        Assert.Null(c.LineBinding);
    }

    [Fact]
    public void LineWithoutARecord_InsideAProcedure_SnapsForward()
    {
        var c = Resolve(11);
        Assert.False(c.HasRequestedLine);
        Assert.True(c.RequestedLineBinds);
        Assert.Contains("snaps forward to line 12", c.LineBinding);
        Assert.Contains("C::A", c.LineBinding);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(99)]
    [InlineData(2)]
    public void LineOutsideAnyProcedure_StaysPendingWithAReason(int line)
    {
        var c = Resolve(line);
        Assert.False(c.RequestedLineBinds);
        Assert.False(string.IsNullOrWhiteSpace(c.LineBinding));
    }
}
