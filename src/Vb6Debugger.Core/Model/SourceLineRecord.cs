namespace Vb6Debugger.Core.Model;

/// <summary>
/// A single line record extracted from a PDB, linking a source file and
/// line number to an RVA within the module. Used by the <c>pdb-lines</c>
/// diagnostic command and the breakpoint resolver.
/// </summary>
public sealed class SourceLineRecord
{
    public required string SourceFile { get; init; }
    public required int LineNumber { get; init; }
    public required uint Rva { get; init; }
    public required string FunctionName { get; init; }

    /// <summary>
    /// RVA of the containing procedure; 0 when the provider does not know it. Identifies the
    /// procedure even when two procedures share a name (Property Get / Let / Set).
    /// </summary>
    public uint FunctionRva { get; init; }

    public override string ToString() =>
        $"{SourceFile}:{LineNumber} RVA=0x{Rva:X} in {FunctionName}";
}
