using Vb6Debugger.Core.Symbols;
using Vb6Debugger.Core.Tests;
using Xunit;

namespace Vb6Debugger.Symbols.Tests;

/// <summary>
/// Integration tests for the source-agnostic resolver and the CodeView identity validation,
/// run against whatever VB6 DLL/PDB pair VB6DBG_FIXTURES points at.
/// </summary>
public class SourceTargetResolverRealPdbTests
{
    /// <summary>Resolve with the real DIA provider and the real identity validator.</summary>
    private static SourceTargetResult ResolveReal(string localFile, string searchRoot, int? requestedLine = null)
    {
        var resolver = new Vb6SourceTargetResolver(
            pdbPath =>
            {
                var provider = new Dia.DiaSymbolProvider();
                provider.Load(pdbPath, pdbPath);
                return provider;
            },
            identityValidator: (pdb, dll) => CodeViewIdentity.ValidatePair(pdb, dll));
        return resolver.Resolve(localFile, new[] { searchRoot }, null, requestedLine);
    }

    /// <summary>Copies the fixture pair into an isolated folder so unrelated PDBs cannot interfere.</summary>
    private static string IsolatedCopy(out string dll, out string pdb)
    {
        var (sourceDll, sourcePdb) = Vb6Fixtures.FirstPair!.Value;
        string root = Path.Combine(Path.GetTempPath(), "vb6dbg-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        dll = Path.Combine(root, Path.GetFileName(sourceDll));
        pdb = Path.Combine(root, Path.GetFileName(sourcePdb));
        File.Copy(sourceDll, dll);
        File.Copy(sourcePdb, pdb);
        return root;
    }

    [Vb6FixtureFact]
    public void RealDll_HasCodeViewIdentity_NamedAfterItsPdb()
    {
        var (dll, pdb) = Vb6Fixtures.FirstPair!.Value;

        var identity = PeCodeViewReader.ReadCodeViewIdentity(dll);
        Assert.Equal(PeCodeViewKind.Nb10, identity.Kind);
        Assert.Equal(Path.GetFileName(pdb), Path.GetFileName(identity.PdbName), ignoreCase: true);
        Assert.True(identity.Age > 0);
    }

    [Vb6FixtureFact]
    public void RealMatchingPair_ValidatesCleanly()
    {
        var (dll, pdb) = Vb6Fixtures.FirstPair!.Value;

        var (valid, reason) = CodeViewIdentity.ValidatePair(pdb, dll);
        Assert.True(valid, reason);
    }

    [Vb6FixtureFact]
    public void PdbWithTheWrongName_IsRejectedAsStale()
    {
        string root = IsolatedCopy(out string dll, out string pdb);
        try
        {
            string renamed = Path.Combine(root, "SomethingElse.pdb");
            File.Move(pdb, renamed);

            var (valid, reason) = CodeViewIdentity.ValidatePair(renamed, dll);
            Assert.False(valid);
            Assert.NotNull(reason);
        }
        finally { Directory.Delete(root, true); }
    }

    [Vb6FixtureFact]
    public void Resolver_FindsTheComponent_FromOneOfItsSourceFiles()
    {
        string root = IsolatedCopy(out string dll, out string pdb);
        try
        {
            var index = Jg.JgLineIndex.TryLoad(pdb);
            Assert.NotNull(index);
            string source = index.SourceFiles.First(f => f.EndsWith(".cls", StringComparison.OrdinalIgnoreCase));

            var result = ResolveReal(source, root);
            Assert.True(result.Resolved, result.Reason);
            Assert.Equal(Path.GetFileName(dll), result.Selected!.ComponentName, ignoreCase: true);
            Assert.True(result.Selected.IdentityValidated);
            Assert.NotEqual(SourceMatchTier.None, result.Selected.MatchTier);
        }
        finally { Directory.Delete(root, true); }
    }

    [Vb6FixtureFact]
    public void Resolver_ReportsNoCandidate_ForUnknownSource()
    {
        string root = IsolatedCopy(out _, out _);
        try
        {
            var result = ResolveReal(@"C:\Nonexistent\file.cls", root);
            Assert.False(result.Resolved);
            Assert.Contains("no usable candidate", result.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, true); }
    }
}
