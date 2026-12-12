using Xunit;

namespace Vb6Debugger.Symbols.Tests;

/// <summary>
/// The probe component (tests/probe): a generic VB6 DLL + PDB built from the sources in the repository. Build it with
/// tests/probe/Build-Probe.ps1 (default output tests/probe/out) or point VB6DBG_PROBE_DIR at its build folder. Tests that need it are
/// Skipped, with this reason, when it is not built.
/// </summary>
internal static class ProbeFixture
{
    public static (string Dll, string Pdb)? Locate()
    {
        var folders = new List<string>();
        if (Environment.GetEnvironmentVariable("VB6DBG_PROBE_DIR") is { Length: > 0 } fromEnv) folders.Add(fromEnv);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            folders.Add(Path.Combine(dir.FullName, "tests", "probe", "out"));
        foreach (string folder in folders)
        {
            string dll = Path.Combine(folder, "VB6DBGPROBE.dll"), pdb = Path.Combine(folder, "VB6DBGPROBE.pdb");
            if (File.Exists(dll) && File.Exists(pdb)) return (dll, pdb);
        }
        return null;
    }

    public const string SkipReason = "Build the probe (tests/probe/Build-Probe.ps1) or set VB6DBG_PROBE_DIR to its build folder to run this test.";
}

public sealed class ProbeFixtureFactAttribute : FactAttribute
{
    public ProbeFixtureFactAttribute()
    {
        if (ProbeFixture.Locate() == null) Skip = ProbeFixture.SkipReason;
    }
}
