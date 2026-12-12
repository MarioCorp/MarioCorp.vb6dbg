namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Supplies component-owned object member layouts when a PDB does not contain
/// member symbols. Implementations must provide validated offsets for the
/// selected component; the debugger never infers or guesses layouts.
/// </summary>
public interface IObjectLayoutProvider
{
    /// <summary>
    /// Returns the validated member layout for <paramref name="typeName"/>, or
    /// an empty collection when this provider does not own that type.
    /// </summary>
    IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName);
}
