using Vb6Debugger.Symbols.Dia;

namespace Vb6Debugger.Symbols;

/// <summary>
/// Shared PDB↔DLL identity validation used by the source-agnostic resolver and
/// available to the DAP layer. Combines the PE CodeView read (name agreement)
/// with DIA's loadAndValidateDataFromPdb (signature/age agreement).
/// </summary>
public static class CodeViewIdentity
{
    public static (bool Valid, string? Reason) ValidatePair(string pdbPath, string dllPath)
    {
        if (string.IsNullOrEmpty(pdbPath) || !File.Exists(pdbPath))
            return (false, $"PDB not found: {pdbPath}");
        if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
            return (false, $"component DLL not found: {dllPath}");

        var identity = PeCodeViewReader.ReadCodeViewIdentity(dllPath);
        if (identity.Kind == PeCodeViewKind.None)
            return (false, $"no CodeView debug directory in '{Path.GetFileName(dllPath)}'");

        string candidate = Path.GetFileName(pdbPath);
        if (!string.IsNullOrWhiteSpace(identity.PdbName) &&
            !string.Equals(Path.GetFileName(identity.PdbName), candidate, StringComparison.OrdinalIgnoreCase))
            return (false, $"'{Path.GetFileName(dllPath)}' debugs '{identity.PdbName}' but candidate is '{candidate}'");

        // Deep check: msdia's signature/age comparison against the PE identity.
        using var provider = new DiaSymbolProvider();
        string? reason = provider.LoadValidated(dllPath, pdbPath, identity, candidate);
        return reason == null ? (true, null) : (false, reason);
    }
}