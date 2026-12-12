namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Outcome of resolving a local source file to a COM+ component. Either exactly
/// one candidate is <see cref="Selected"/>, or the resolution failed with a
/// diagnostic reason. Every examined candidate (including rejected ones) is kept
/// so the UI can surface why a source breakpoint could not be placed.
/// </summary>
public sealed record SourceTargetResult
{
    public SourceTargetCandidate? Selected { get; init; }

    /// <summary>All examined candidates, deterministic order; selected-first.</summary>
    public required IReadOnlyList<SourceTargetCandidate> Candidates { get; init; }

    /// <summary>Human-readable summary of the outcome.</summary>
    public required string Reason { get; init; }

    public bool Resolved => Selected != null;
}