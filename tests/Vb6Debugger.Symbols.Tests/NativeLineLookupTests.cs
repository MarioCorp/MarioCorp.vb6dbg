using Vb6Debugger.Symbols.Dia;
using Xunit;

namespace Vb6Debugger.Symbols.Tests;

/// <summary>
/// The native DIA call <c>findLinesByRVA</c> faults inside msdia100.dll for a VB6 procedure whose body is empty (9 bytes of code):
/// an AccessViolation that no managed code can catch, which ends the whole process. The probe has such procedures on purpose.
/// Line records of a legacy VB6 PDB are therefore read by the built-in reader, never through that call.
/// </summary>
public sealed class NativeLineLookupTests
{
    /// <remarks>
    /// IF THE TEST HOST CRASHES HERE ("Test host process crashed", AccessViolationException in InvokeLinesByRva) the native call became
    /// reachable again for a legacy PDB: look at DiaSymbolProvider.UseBuiltInLineReaderOnly. Do not "fix" it by skipping this test.
    /// </remarks>
    [ProbeFixtureFact]
    public void EmptyProcedures_AreReadWithoutTheNativeLineCall()
    {
        var (dll, pdb) = ProbeFixture.Locate()!.Value;
        using var provider = new DiaSymbolProvider();
        provider.Load(dll, pdb);
        var functions = provider.EnumerateFunctions().ToDictionary(f => f.Name, f => f);

        Assert.True(functions.TryGetValue("ProbeTypes::EmptyStub", out var stub), "the probe changed: ProbeTypes::EmptyStub is gone");
        Assert.Equal(9, stub!.Size);                                    // the shape that faults in DIA
        Assert.Equal(2, stub.Lines.Count);                              // the Sub line and the End Sub line
        Assert.Equal(2, functions["ProbeTypes::EmptyPublicStub"].Lines.Count);
    }
}
