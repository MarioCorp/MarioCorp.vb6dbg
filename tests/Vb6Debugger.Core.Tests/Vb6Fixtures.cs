using Vb6Debugger.Core.Pefile;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Locates real VB6 build output for integration tests. Point the VB6DBG_FIXTURES
/// environment variable at a folder (searched recursively) that holds at least one native VB6
/// component DLL built with symbolic debug info, next to its matching PDB.
/// Tests that need it are reported as Skipped, with this reason, when it is not set.
/// </summary>
internal static class Vb6Fixtures
{
    public const string EnvVar = "VB6DBG_FIXTURES";
    public const string SkipReason =
        "Set VB6DBG_FIXTURES to a folder containing a VB6 component DLL and its matching PDB to run this test.";

    private static readonly Lazy<IReadOnlyList<(string Dll, string Pdb)>> PairCache = new(Discover);

    /// <summary>Every VB6 DLL with a sibling PDB of the same name found under the fixtures folder.</summary>
    public static IReadOnlyList<(string Dll, string Pdb)> Pairs => PairCache.Value;

    public static (string Dll, string Pdb)? FirstPair => Pairs.Count > 0 ? Pairs[0] : null;

    private static IReadOnlyList<(string Dll, string Pdb)> Discover()
    {
        string? root = Environment.GetEnvironmentVariable(EnvVar);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return Array.Empty<(string, string)>();

        var pairs = new List<(string, string)>();
        foreach (string dll in Directory.EnumerateFiles(root, "*.dll", SearchOption.AllDirectories))
        {
            string pdb = Path.ChangeExtension(dll, ".pdb");
            if (File.Exists(pdb) && Vb6ModuleVerifier.IsVb6Component(dll, out _))
                pairs.Add((dll, pdb));
        }
        return pairs;
    }
}

/// <summary>[Fact] that is Skipped (visibly) unless a VB6 DLL/PDB fixture pair is available.</summary>
public sealed class Vb6FixtureFactAttribute : FactAttribute
{
    public Vb6FixtureFactAttribute()
    {
        if (Vb6Fixtures.FirstPair == null) Skip = Vb6Fixtures.SkipReason;
    }
}
