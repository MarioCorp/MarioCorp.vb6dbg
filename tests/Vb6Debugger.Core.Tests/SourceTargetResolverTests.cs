using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public class SourceTargetResolverTests
{
    /// <summary>Deterministic fake provider whose source files are given up front.</summary>
    private sealed class StubProvider : ISymbolProvider
    {
        private readonly string[] _sourceFiles;
        private readonly int? _requestedLine;

        public StubProvider(string[] sourceFiles, int? requestedLine)
        {
            _sourceFiles = sourceFiles;
            _requestedLine = requestedLine;
        }

        public void Load(string imagePath, string? pdbPath) { }
        public bool IsLoaded => true;
        public FunctionSymbol? FindFunctionByRva(ulong rva) => null;
        public SourceLocation? ResolveLineByRva(ulong rva) => null;
        public FunctionSymbol? FindFunctionByName(string name) => null;
        public IReadOnlyList<FunctionSymbol> EnumerateFunctions(string? prefix = null) =>
            Array.Empty<FunctionSymbol>();
        public IReadOnlyList<ParameterSymbol> FindParametersByRva(ulong rva) =>
            Array.Empty<ParameterSymbol>();
        public IReadOnlyList<LocalSymbol> FindLocalsByRva(ulong rva) =>
            Array.Empty<LocalSymbol>();
        public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName) =>
            Array.Empty<DataMemberSymbol>();
        public string? FindClassOfFunctionByRva(ulong rva) => null;
        public IReadOnlyList<string> EnumerateSourceFiles() => _sourceFiles;
        public void Dispose() { }

        public IReadOnlyList<SourceLineRecord> FindLinesBySourceFile(string sourceFile)
        {
            if (_requestedLine is null) return Array.Empty<SourceLineRecord>();
            if (!_sourceFiles.Any(f => string.Equals(f, sourceFile, StringComparison.OrdinalIgnoreCase)))
                return Array.Empty<SourceLineRecord>();
            return new[]
            {
                new SourceLineRecord
                {
                    SourceFile = sourceFile,
                    LineNumber = _requestedLine.Value,
                    Rva = 0x1000,
                    FunctionName = "TestFunc",
                },
            };
        }
    }

    /// <summary>Resolves source → candidates with a stub provider per PDB that yields the
    /// given source file list for that PDB.</summary>
    private static SourceTargetResult Run(
        string pdbRoot,
        IReadOnlyDictionary<string, string[]> pdbSourceFiles,
        string localFile,
        IReadOnlyDictionary<string, string>? sourceFileMap = null,
        int? requestedLine = null)
    {
        Directory.CreateDirectory(pdbRoot);

        // Create dummy PDB + DLL files so the resolver's candidate gates are exercised.
        foreach (string pdb in pdbSourceFiles.Keys)
        {
            File.WriteAllBytes(Path.Combine(pdbRoot, pdb), new byte[1]);
            File.WriteAllBytes(
                Path.Combine(pdbRoot, Path.ChangeExtension(pdb, ".dll")), new byte[1]);
        }

        var resolver = new Vb6SourceTargetResolver(
            pdbPath =>
            {
                string pdb = Path.GetFileName(pdbPath);
                return new StubProvider(
                    pdbSourceFiles.TryGetValue(pdb, out var files) ? files : Array.Empty<string>(),
                    requestedLine);
            },
            identityValidator: (_, _) => (true, null));
        return resolver.Resolve(localFile, new[] { pdbRoot }, sourceFileMap, requestedLine);
    }

    private static string PdbRoot(int id = 1) => Path.Combine(Path.GetTempPath(), $"vb6test_resolve_{id}");

    [Fact]
    public void NoSearchPaths_ReturnsFailure()
    {
        var resolver = new Vb6SourceTargetResolver(_ => throw new NotImplementedException());
        var result = resolver.Resolve("C:\\a\\b.cls", Array.Empty<string>());
        Assert.False(result.Resolved);
        Assert.Contains("no symbol search paths", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoPdbs_FindsNoRoots()
    {
        string root = PdbRoot(100);
        try
        {
            Directory.CreateDirectory(root);
            var resolver = new Vb6SourceTargetResolver(_ => throw new NotImplementedException());
            var result = resolver.Resolve("C:\\a\\b.cls", new[] { root });
            Assert.False(result.Resolved);
            Assert.Contains("no PDB found", result.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void ExactNormalizedMatch_SinglePdb()
    {
        string root = PdbRoot(2);
        string local = @"C:\src\App\Customer.cls";
        try
        {
            var result = Run(root, new Dictionary<string, string[]>
            {
                ["MyProject.pdb"] = new[] { local },
            }, local);
            Assert.True(result.Resolved);
            Assert.Equal(SourceMatchTier.Exact, result.Selected!.MatchTier);
            Assert.Equal("MyProject.dll", result.Selected.ComponentName);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void SlashDrivePath_MatchesExact()
    {
        string root = PdbRoot(3);
        string local = @"D:\App\MyProject\Customer.cls";
        try
        {
            // PDB source path as emitted by VB6: /d/app/myproject/Customer.cls
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Combine(root, "myproject.pdb"), new byte[1]);
            File.WriteAllBytes(Path.Combine(root, "myproject.dll"), new byte[1]);
            var resolver = new Vb6SourceTargetResolver(
                _ => new StubProvider(new[] { "/d/app/myproject/Customer.cls" }, null),
                identityValidator: (_, _) => (true, null));
            var result = resolver.Resolve(local, new[] { root });
            Assert.True(result.Resolved);
            Assert.Equal(SourceMatchTier.Exact, result.Selected!.MatchTier);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void MappedExactMatch_WinsOverBasename()
    {
        string root = PdbRoot(4);
        string local = @"C:\src\App\mod.cls";
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["d:/app"] = @"C:\src\App",
        };
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Combine(root, "mod.pdb"), new byte[1]);
            File.WriteAllBytes(Path.Combine(root, "mod.dll"), new byte[1]);
            var resolver = new Vb6SourceTargetResolver(
                _ => new StubProvider(new[] { "/d/app/mod.cls" }, null),
                identityValidator: (_, _) => (true, null));
            var result = resolver.Resolve(local, new[] { root }, map);
            Assert.True(result.Resolved);
            Assert.Equal(SourceMatchTier.MappedExact, result.Selected!.MatchTier);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void NoDll_RejectsCandidate()
    {
        string root = PdbRoot(5);
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Combine(root, "MyProject.pdb"), new byte[1]);
            var resolver = new Vb6SourceTargetResolver(
                _ => new StubProvider(new[] { "/d/app/util.bas" }, null));
            var result = resolver.Resolve("C:\\util.bas", new[] { root });
            Assert.False(result.Resolved);
            Assert.Contains("no component DLL", result.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void AmbiguousAcrossPdbs_IsReported()
    {
        string root = PdbRoot(7);
        string local = @"C:\util.bas";
        try
        {
            var result = Run(root, new Dictionary<string, string[]>
            {
                ["A.pdb"] = new[] { "D:\\app\\a\\util.bas" },
                ["B.pdb"] = new[] { "D:\\app\\b\\util.bas" },
            }, local);
            Assert.False(result.Resolved);
            Assert.Contains("ambiguous", result.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void IdentityRejection_DropsCandidate()
    {
        string root = PdbRoot(6);
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Combine(root, "MyProject.pdb"), new byte[1]);
            File.WriteAllBytes(Path.Combine(root, "MyProject.dll"), new byte[1]);
            var resolver = new Vb6SourceTargetResolver(
                _ => new StubProvider(new[] { "/d/app/util.bas" }, null),
                identityValidator: (_, _) => (false, "stale pair"));
            var result = resolver.Resolve("C:\\util.bas", new[] { root });
            Assert.False(result.Resolved);
            Assert.Contains("identity rejected", result.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stale pair", result.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { TryDelete(root); }
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}