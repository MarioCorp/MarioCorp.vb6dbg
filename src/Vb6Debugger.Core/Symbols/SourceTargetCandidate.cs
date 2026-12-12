namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// One PDB examined while resolving a local source file to a COM+ component.
/// Carries the evidence used for selection: how the match was made, whether the
/// requested line exists, and, when enabled, the PDB/DLL identity verdict.
/// A candidate is selectable only when <see cref="RejectionReason"/> is null.
/// </summary>
public sealed record SourceTargetCandidate
{
    /// <summary>The symbol search root the PDB was found in.</summary>
    public required string RootDir { get; init; }

    /// <summary>Full path to the candidate PDB.</summary>
    public required string PdbPath { get; init; }

    /// <summary>Name of the component the PDB belongs to (PDB basename + ".dll").</summary>
    public required string ComponentName { get; init; }

    /// <summary>Full path to the component DLL expected beside the PDB (may not exist).</summary>
    public string ComponentDllPath { get; init; } = "";

    /// <summary>The PDB-emitted source file that matched, as stored in the PDB.</summary>
    public required string PdbSourceFile { get; init; }

    /// <summary>How confident the match is. Best within a PDB wins ties.</summary>
    public required SourceMatchTier MatchTier { get; init; }

    /// <summary>True when the match was made on basename alone (weakest form).</summary>
    public required bool IsBasenameOnly { get; init; }

    /// <summary>True when the PDB contains a line record for the requested line.</summary>
    public bool HasRequestedLine { get; init; }

    /// <summary>
    /// How the requested line would bind when it has no line record: the line it snaps forward to, or why it
    /// stays pending. Null when the line has its own record or no line was requested.
    /// </summary>
    public string? LineBinding { get; init; }

    /// <summary>True when the requested line would bind (exact record or snapped forward).</summary>
    public bool RequestedLineBinds { get; init; }

    /// <summary>True when two source files inside this PDB tied at the same tier.</summary>
    public bool InternalAmbiguity { get; init; }

    /// <summary>True when the adjacent DLL's CodeView entry agreed with the PDB.</summary>
    public bool IdentityValidated { get; init; }

    /// <summary>Identity verdict reason; non-null when the pair was rejected as stale.</summary>
    public string? IdentityRejection { get; init; }

    /// <summary>Non-null when the candidate cannot be selected (match or identity failure).</summary>
    public string? RejectionReason { get; init; }

    public bool Selectable => RejectionReason == null;
}