namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Confidence tier describing how strongly a PDB-emitted source path matched the
/// requested local path. Higher values are more specific and therefore preferred.
/// </summary>
public enum SourceMatchTier
{
    /// <summary>No source file in the PDB matched the requested file.</summary>
    None = 0,

    /// <summary>Loose basename-only match, no source file map involved.</summary>
    Basename = 1,

    /// <summary>Match produced through a source-file-map basename fallback.</summary>
    MappedBasename = 2,

    /// <summary>Full-path match produced by applying the source file map.</summary>
    MappedExact = 3,

    /// <summary>Exact full-path match after VB6 path normalization (covers /d/ forms).</summary>
    Exact = 4,
}