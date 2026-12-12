namespace Vb6Debugger.Core.Model;

/// <summary>
/// A single stack frame living in the target process.
/// </summary>
public sealed class StackFrame
{
    public required IntPtr ReturnAddress { get; init; }
    public required IntPtr FramePointer { get; init; }
    public required IntPtr StackPointer { get; init; }

    /// <summary>Instruction pointer of this frame (exception address is NOT used here for the top frame; the post-INT3 EIP is).</summary>
    public IntPtr InstructionPointer { get; init; }

    /// <summary>RVA of the current instruction within the frame's module (used for source-line lookup).</summary>
    public ulong Rva { get; init; }

    /// <summary>
    /// RVA of the containing function's START (used for parameter/local/class-parent
    /// lookups; must NOT be inferred from the stop address because the one-byte
    /// post-INT3 EIP differs from the exception address).
    /// </summary>
    public ulong FunctionStartRva { get; init; }

    /// <summary>
    /// True when the top frame stopped at the procedure entry, before the prologue ran: an INT3
    /// stop at start+1, or a step stop exactly at the start. EBP is then the caller's frame.
    /// </summary>
    public bool IsEntryBreak { get; set; }

    /// <summary>Reason the frame has no decodable values (no-symbol / context-unavailable / class-unresolved), when applicable.</summary>
    public string? UnavailableReason { get; set; }

    /// <summary>VB6 procedure name, e.g. "Customer.RemoteService".</summary>
    public required string FunctionName { get; init; }

    public string SourceFile { get; init; } = string.Empty;
    public int SourceLine { get; init; }

    public IReadOnlyList<ParameterInfo> Parameters { get; set; } = Array.Empty<ParameterInfo>();
    public IReadOnlyList<LocalInfo> Locals { get; set; } = Array.Empty<LocalInfo>();

    /// <summary>Variables of the project's standard modules (<c>Module.variable</c>), read from the PDB's offsets; set on the top frame.</summary>
    public IReadOnlyList<LocalInfo> ModuleVariables { get; set; } = Array.Empty<LocalInfo>();

    /// <summary>Resolved <c>this</c>/<c>Me</c> object for the top frame (null when not decodable).</summary>
    public Vb6ObjectRef? MeObject { get; set; }
}

/// <summary>A resolved <c>Me</c> object: an interface/class pointer plus its decoded fields.</summary>
public sealed class Vb6ObjectRef
{
    public required IntPtr Address { get; init; }
    public required string TypeName { get; init; }
    public IReadOnlyList<LocalInfo> Members { get; init; } = Array.Empty<LocalInfo>();

    /// <summary>Set when a source-derived layout failed a plausibility check: from which member on the values are not shown, and why.</summary>
    public string? LayoutWarning { get; init; }
}

public sealed class ParameterInfo
{
    public required string Name { get; init; }
    public required Vb6DataType DataType { get; init; }

    /// <summary>Class/UDT name when the value is an object reference; otherwise null.</summary>
    public string? TypeName { get; init; }
    public Vb6Value? Value { get; init; }

    /// <summary>Effective address (or register name when <see cref="Register"/> is set) of the slot that was decoded.</summary>
    public IntPtr Address { get; init; }
    public string? Register { get; init; }
    public bool IsByRef { get; init; }

    /// <summary>Human-readable explanation when <see cref="Value"/> is unavailable.</summary>
    public string? Note { get; init; }

    /// <summary>Decoded child members when this parameter is a component object reference.</summary>
    public Vb6ObjectRef? ObjectMembers { get; init; }
}

public sealed class LocalInfo
{
    public required string Name { get; init; }
    public required Vb6DataType DataType { get; init; }

    /// <summary>Class/UDT name when the value is an object reference; otherwise null.</summary>
    public string? TypeName { get; init; }
    public Vb6Value? Value { get; init; }

    public IntPtr Address { get; init; }
    public bool IsByRef { get; init; }

    /// <summary>Human-readable explanation when <see cref="Value"/> is unavailable.</summary>
    public string? Note { get; init; }

    /// <summary>Decoded child members when this local/member is a component object reference.</summary>
    public Vb6ObjectRef? ObjectMembers { get; init; }

    /// <summary>False for members stored inline (fixed-length string, user-defined Type, fixed-size array): the slot is not a pointer, so the pointer plausibility checks do not apply.</summary>
    public bool CheckLayout { get; init; } = true;

    /// <summary>The member's offset is unknown because an earlier member's size could not be determined; <see cref="Note"/> says why.</summary>
    public bool LayoutUnresolved { get; init; }
}
