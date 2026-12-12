using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Locks the strict "VB6 COM+ only" product boundary at the engine level.
///
/// <see cref="Vb6ModuleVerifier"/> proves a single image is/isn't VB6. These tests
/// prove the engine actually *acts* on that answer: a non-VB6 component is rejected
/// before any INT3 is written, and a rejection is never silently downgraded to a
/// warning. A debugger that is "VB6-only" but still patches a C++ COM+ surrogate is
/// not VB6-only, so the enforcement is asserted separately from the detection.
/// </summary>
public class Vb6OnlyGateEnforcementTests
{
    /// <summary>A guaranteed-present 64-bit native image: rejected for bitness.</summary>
    private static string NonVb6Image =>
        Path.Combine(Environment.SystemDirectory, "kernel32.dll");

    private static string? FirstExisting(params string[] candidates)
    {
        foreach (var path in candidates)
            if (File.Exists(path)) return path;
        return null;
    }

    private static string? DeployedVb6Image() => Vb6Fixtures.FirstPair?.Dll;

    private static string? X86NonVb6Image()
    {
        string sysWow = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        return FirstExisting(Path.Combine(sysWow, "atl.dll"), Path.Combine(sysWow, "mshtml.dll"));
    }

    /// <summary>
    /// SetComponent must fail closed: naming a non-VB6 image records the rejection
    /// immediately, without needing a running process or a module load.
    /// </summary>
    [Fact]
    public void SetComponent_NonVb6Image_RecordsRejection()
    {
        var engine = new Vb6DebugEngine(new NullSink());

        engine.SetComponent("SomeCPlusPlus.dll", NonVb6Image);

        Assert.NotNull(engine.ComponentRejectionReason);
        Assert.Contains("32-bit", engine.ComponentRejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A VB6 component must NOT be rejected — guards against a gate that is
    /// unconditionally fail-closed and would therefore reject everything.
    /// </summary>
    [Vb6FixtureFact]
    public void SetComponent_DeployedVb6Image_IsNotRejected()
    {
        string vb6 = DeployedVb6Image()!;

        var engine = new Vb6DebugEngine(new NullSink());
        engine.SetComponent(Path.GetFileName(vb6), vb6);

        Assert.Null(engine.ComponentRejectionReason);
    }

    /// <summary>
    /// A 32-bit non-VB6 image (ATL/MSHTML) passes the bitness check but must still be
    /// rejected at the VB6 runtime import check. This is the C++ COM+ case.
    /// </summary>
    [Fact]
    public void SetComponent_X86NonVb6Image_IsRejected()
    {
        string? x86 = X86NonVb6Image();
        if (x86 is null) return;

        var engine = new Vb6DebugEngine(new NullSink());
        engine.SetComponent("atl.dll", x86);

        Assert.NotNull(engine.ComponentRejectionReason);
        Assert.Contains("MSVBVM60", engine.ComponentRejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The load-time gate must refuse to resolve/install breakpoints against a
    /// non-VB6 target module. This is the last line of defence: it runs immediately
    /// before any INT3 patch, so nothing is ever written into a foreign image.
    /// </summary>
    [Fact]
    public void ResolveAndInstallBreakpoints_NonVb6Target_InstallsNothingAndRejects()
    {
        string? x86 = X86NonVb6Image();
        if (x86 is null) return;

        var engine = new Vb6DebugEngine(new NullSink());
        engine.SetComponent("atl.dll", x86);

        var providerCalls = 0;
        engine.ResolveAndInstallBreakpoints(
            _ => { providerCalls++; return new NeverLoadedSymbols(); },
            x86,
            new IntPtr(0x10000000));

        // The symbol provider must never even be consulted: rejection happens first.
        Assert.Equal(0, providerCalls);
        Assert.NotNull(engine.ComponentRejectionReason);
    }

    /// <summary>
    /// Regression guard for the "unresolvable path" case. When the configured DLL path
    /// cannot be located, the load-time gate defers (it cannot prove anything from a
    /// missing file) — but it must still reject once the *actually loaded* module path
    /// is presented, which is what happens at real module load.
    /// </summary>
    [Fact]
    public void ResolveAndInstallBreakpoints_MissingConfiguredPath_DefersButStillRejectsLoadedNonVb6Path()
    {
        string? x86 = X86NonVb6Image();
        if (x86 is null) return;

        var engine = new Vb6DebugEngine(new NullSink());
        // Configured path does not exist, so SetComponent cannot judge it.
        engine.SetComponent("atl.dll", Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll"));
        Assert.Null(engine.ComponentRejectionReason);

        // The real loaded module path arrives later and must still be refused.
        engine.ResolveAndInstallBreakpoints(
            _ => new NeverLoadedSymbols(),
            x86,
            new IntPtr(0x10000000));

        Assert.NotNull(engine.ComponentRejectionReason);
    }

    private sealed class NullSink : IDebugEngineSink
    {
        public void OnStopped(StopReason reason, uint threadId, IntPtr instructionPointer) { }
        public void OnModuleLoaded(string modulePath, IntPtr baseAddress, int size) { }
        public void OnProcessExited(int exitCode) { }
        public void OnLog(string category, string message) { }
        public void OnReplayDrained() { }
    }

    /// <summary>A provider that is never loaded; any call to it is a gate-ordering bug.</summary>
    private sealed class NeverLoadedSymbols : ISymbolProvider
    {
        public bool IsLoaded => false;
        public void Load(string imagePath, string? pdbPath) { }
        public void Dispose() { }
        public FunctionSymbol? FindFunctionByRva(ulong rva) => null;
        public SourceLocation? ResolveLineByRva(ulong rva) => null;
        public FunctionSymbol? FindFunctionByName(string name) => null;
        public IReadOnlyList<FunctionSymbol> EnumerateFunctions(string? prefix = null) => Array.Empty<FunctionSymbol>();
        public IReadOnlyList<SourceLineRecord> FindLinesBySourceFile(string sourceFile) => Array.Empty<SourceLineRecord>();
        public IReadOnlyList<ParameterSymbol> FindParametersByRva(ulong rva) => Array.Empty<ParameterSymbol>();
        public IReadOnlyList<LocalSymbol> FindLocalsByRva(ulong rva) => Array.Empty<LocalSymbol>();
        public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName) => Array.Empty<DataMemberSymbol>();
        public string? FindClassOfFunctionByRva(ulong rva) => null;
    }
}
