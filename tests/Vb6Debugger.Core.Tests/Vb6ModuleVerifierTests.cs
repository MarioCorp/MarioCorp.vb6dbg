using Vb6Debugger.Core.Pefile;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Fail-closed VB6-only gate tests. The positive case uses a real VB6 build from the folder named
/// by VB6DBG_FIXTURES (Skipped when unset); negative cases use guaranteed-present non-VB6 images
/// so the gate is proven to reject C++/other-language COM DLLs deterministically.
/// </summary>
public class Vb6ModuleVerifierTests
{
    [Vb6FixtureFact]
    public void DeployedVb6Fixture_IsVb6Component()
    {
        foreach (var (dll, _) in Vb6Fixtures.Pairs)
        {
            Assert.True(Vb6ModuleVerifier.IsVb6Component(dll, out string? reason), $"expected VB6: {dll} ({reason})");
            Assert.Null(reason);
        }
    }

    [Fact]
    public void NativeSystem64Dll_IsRejected_AsNotX86()
    {
        Assert.False(Vb6ModuleVerifier.IsVb6Component(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), out string? reason));
        Assert.Contains("32-bit", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("machine", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void X86NonVb6Dll_IsRejected_AtImportCheck()
    {
        // A 32-bit native (non-VB6) image in SysWOW64 passes the x86/machine gate
        // but must be rejected for importing no MSVBVM60.DLL.
        string sysWOW = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string? x86Dll = FirstExisting(Path.Combine(sysWOW, "atl.dll"), Path.Combine(sysWOW, "mshtml.dll"));
        if (x86Dll == null) return;

        Assert.False(Vb6ModuleVerifier.IsVb6Component(x86Dll, out string? reason), $"expected rejection of {x86Dll}");
        Assert.Contains("MSVBVM60", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NonPeFile_IsRejected()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"vb6gate-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(temp, "not a PE");
            Assert.False(Vb6ModuleVerifier.IsVb6Component(temp, out string? reason));
            Assert.NotNull(reason);
        }
        finally { File.Delete(temp); }
    }

    [Fact]
    public void MissingFile_IsRejected()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"vb6gate-{Guid.NewGuid():N}.dll");
        Assert.False(Vb6ModuleVerifier.IsVb6Component(missing, out string? reason));
        Assert.Contains("not found", reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(Vb6ModuleVerifier.IsVb6Component("", out string? _));
    }

    private static string? FirstExisting(params string[] candidates)
    {
        foreach (var path in candidates)
            if (File.Exists(path)) return path;
        return null;
    }
}