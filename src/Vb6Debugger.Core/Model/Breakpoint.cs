namespace Vb6Debugger.Core.Model;

public enum BreakpointKind
{
    Source,      // by source file + line
    Function,    // by function name
    Data,        // on memory access (read/write)
    Exception
}

public enum BreakpointState
{
    Enabled,
    Disabled,
    Pending      // set but module/offset not yet resolved
}

public sealed class Breakpoint
{
    public required string Id { get; init; }
    public required BreakpointKind Kind { get; init; }
    public required BreakpointState State { get; set; }

    // Source breakpoint
    public string? SourceFile { get; init; }
    public int SourceLine { get; init; }

    // Function breakpoint
    public string? FunctionName { get; init; }

    // Conditional/logpoint
    public string? Condition { get; init; }
    public string? HitCondition { get; init; }
    public string? LogMessage { get; init; }

    // Resolved target addresses (may be >1 if inlined / multi-hits)
    public IReadOnlyList<TargetAddress> Addresses { get; set; } = Array.Empty<TargetAddress>();

    /// <summary>
    /// The source line the INT3 actually sits on once bound. Equals <see cref="SourceLine"/> for an
    /// exact PDB record, and the next executable line of the same procedure when the requested
    /// line (a blank, comment, Dim, label or continuation line) has no line record. Null while pending.
    /// </summary>
    public int? BoundLine { get; set; }

    /// <summary>"exact" or "snapped" once bound; null while pending.</summary>
    public string? BindKind { get; set; }

    /// <summary>When pending, the human-readable reason binding was not completed.</summary>
    public string? PendingReason { get; set; }

    public int HitCount { get; set; }

    /// <summary>
    /// An engine-owned hook (loader return, activation arrest, DllGetClassObject). It is never part of
    /// a client's breakpoint set: a client replacing its function breakpoints must not remove it, and
    /// it is hidden from status, events and the pending/enabled aggregation.
    /// </summary>
    public bool Internal { get; init; }
}
