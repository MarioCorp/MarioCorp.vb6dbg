namespace Vb6Debugger.Core.Symbols;

/// <summary>Resolves object members from PDB symbols, then an explicit provider.</summary>
public static class ObjectLayoutResolver
{
    /// <summary>
    /// Prefers PDB-provided symbols. A component-owned provider is consulted only
    /// when the PDB has no member symbols; without either source the layout is
    /// unavailable rather than guessed.
    /// </summary>
    public static IReadOnlyList<DataMemberSymbol> Resolve(
        string typeName,
        IReadOnlyList<DataMemberSymbol> symbolMembers,
        IObjectLayoutProvider? layoutProvider)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(symbolMembers);

        if (symbolMembers.Count > 0)
            return symbolMembers;

        return layoutProvider?.FindDataMembersByName(typeName) ?? Array.Empty<DataMemberSymbol>();
    }
}
