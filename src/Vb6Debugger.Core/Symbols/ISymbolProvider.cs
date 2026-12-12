using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Symbols;

/// <summary>A mapped source location.</summary>
public readonly record struct SourceLocation(string File, int Line, IntPtr Address);

/// <summary>A function/procedure symbol within a module.</summary>
public sealed class FunctionSymbol
{
    public required string Name { get; init; }
    public required ulong RelativeVirtualAddress { get; init; }
    public required int Size { get; init; }
    public IReadOnlyList<SourceLocation> Lines { get; init; } = Array.Empty<SourceLocation>();
    public IReadOnlyList<ParameterSymbol> Parameters { get; init; } = Array.Empty<ParameterSymbol>();
    public IReadOnlyList<LocalSymbol> Locals { get; init; } = Array.Empty<LocalSymbol>();
}

public sealed class ParameterSymbol
{
    public required string Name { get; init; }
    public required Vb6DataType DataType { get; init; }

    /// <summary>Class/UDT name when the type resolved through a class; otherwise null.</summary>
    public string? TypeName { get; init; }
    public int Offset { get; init; }
    /// <summary>If true, the value lives in a register (see RegisterId); otherwise it is stack-based at Offset.</summary>
    public bool IsInRegister { get; init; }
    public uint RegisterId { get; init; }

    /// <summary>Number of pointer hops before the value cell (1 = ByRef scalar/Object/String, 0 = ByVal).</summary>
    public int DerefCount { get; init; }
    public bool IsByRef => DerefCount > 0;
}

public sealed class LocalSymbol
{
    public required string Name { get; init; }
    public required Vb6DataType DataType { get; init; }

    /// <summary>Class/UDT name when the type resolved through a class; otherwise null.</summary>
    public string? TypeName { get; init; }
    public int Offset { get; init; }
    public bool IsInRegister { get; init; }
    public uint RegisterId { get; init; }

    /// <summary>Number of pointer hops before the value cell (1 = ByRef scalar/Object/String, 0 = ByVal).</summary>
    public int DerefCount { get; init; }
    public bool IsByRef => DerefCount > 0;
}

public sealed class DataMemberSymbol
{
    public required string Name { get; init; }
    public required Vb6DataType DataType { get; init; }

    /// <summary>Class/UDT name of a nested object member; otherwise null.</summary>
    public string? TypeName { get; init; }
    public int Offset { get; init; }

    /// <summary>Number of pointer hops before the value cell (members are usually 0 = ByVal).</summary>
    public int DerefCount { get; init; }
    public bool IsByRef => DerefCount > 0;

    /// <summary><c>String * N</c>: the N characters are stored inline (2N bytes); 0 for an ordinary String.</summary>
    public int FixedStringLength { get; init; }

    /// <summary>
    /// Greater than 0 for a class-level fixed-size array: the member is stored inline as a 4-byte element VARTYPE followed
    /// by a SAFEARRAY descriptor (its data pointer leads to the elements); this is the number of dimensions.
    /// </summary>
    public int InlineArrayDimensions { get; init; }

    /// <summary>A fixed-size array inside a user-defined Type: the raw elements are stored inline.</summary>
    public RawArraySpec? RawArray { get; init; }

    /// <summary>An inline user-defined Type: its members with offsets relative to the start of the member.</summary>
    public IReadOnlyList<DataMemberSymbol>? UdtMembers { get; init; }

    /// <summary>An Enum: stored as a Long.</summary>
    public bool IsEnum { get; init; }

    /// <summary>An array whose elements are user-defined Types: their field layout and size (the elements live behind the array's data pointer).</summary>
    public IReadOnlyList<DataMemberSymbol>? ElementUdtMembers { get; init; }
    public int ElementUdtSize { get; init; }

    /// <summary>Size in bytes of the member in the instance (0 when unknown).</summary>
    public int Size { get; init; }

    /// <summary>The offset of this member is unknown (an earlier member's size could not be determined): no value is shown.</summary>
    public string? UnresolvedReason { get; init; }

    /// <summary>The member's place is known but its value is not decoded (for example an array of user-defined Types inside a Type).</summary>
    public string? NotDecodedReason { get; init; }
}

/// <summary>A variable of a standard module as the PDB records it: its address is <c>image base + RelativeVirtualAddress</c>.</summary>
public sealed class GlobalDataSymbol
{
    public required string Name { get; init; }
    public required uint RelativeVirtualAddress { get; init; }
    public required Vb6DataType DataType { get; init; }
    public string? TypeName { get; init; }
    public int DerefCount { get; init; }
    /// <summary>DIA DataKind (5 = file static, 6 = global).</summary>
    public uint DataKind { get; init; }
    public ulong Size { get; init; }
}

/// <summary>A fixed-size array stored inline in a user-defined Type.</summary>
public sealed record RawArraySpec(Vb6DataType ElementType, string? ElementTypeName, int ElementSize, IReadOnlyList<ArrayBound> Bounds);

/// <summary>
/// Abstraction over a symbol source (PDB) for a single module.
/// Implemented by the DIA-backed provider.
/// </summary>
public interface ISymbolProvider : IDisposable
{
    /// <summary>Load the provider for the given image and PDB.</summary>
    void Load(string imagePath, string? pdbPath);

    bool IsLoaded { get; }

    /// <summary>Find the function symbol that contains the given RVA.</summary>
    FunctionSymbol? FindFunctionByRva(ulong rva);

    /// <summary>Resolve an RVA to a source line, if available.</summary>
    SourceLocation? ResolveLineByRva(ulong rva);

    /// <summary>Find a function by (mangled/lookup) name.</summary>
    FunctionSymbol? FindFunctionByName(string name);

    /// <summary>All public/global function symbols exposed by the module.</summary>
    IReadOnlyList<FunctionSymbol> EnumerateFunctions(string? prefix = null);

/// <summary>
/// All line records for a given source file. Returns an empty list when the
/// PDB has no usable line data for that source file — an explicit reason the
/// caller must surface instead of treating the breakpoint as successfully
/// bound.
/// </summary>
IReadOnlyList<SourceLineRecord> FindLinesBySourceFile(string sourceFile);

/// <summary>Find parameter symbols for the function at the given RVA.</summary>
IReadOnlyList<ParameterSymbol> FindParametersByRva(ulong rva);

/// <summary>Find local variable symbols for the function at the given RVA.</summary>
IReadOnlyList<LocalSymbol> FindLocalsByRva(ulong rva);

/// <summary>Find data-member symbols for a class/UDT type symbol (Me members).</summary>
IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName);

    /// <summary>
    /// Resolve the class name of the function at the given RVA (its DIA class parent),
    /// or null when the function is not a class method or the PDB has no parent info.
    /// </summary>
    string? FindClassOfFunctionByRva(ulong rva);

    /// <summary>
    /// Source file paths recorded in the PDB. Providers without a fast
    /// enumeration (fallbacks) return an empty list; the resolver then treats
    /// the PDB as unmatchable.
    /// </summary>
    IReadOnlyList<string> EnumerateSourceFiles() => Array.Empty<string>();

    /// <summary>Module-level (standard module) variables recorded in the PDB, with the RVA of their storage in the image.</summary>
    IReadOnlyList<GlobalDataSymbol> EnumerateGlobalData() => Array.Empty<GlobalDataSymbol>();

    /// <summary>PDB signature GUID exposed by the loaded image; null when not loaded or unavailable.</summary>
    Guid? PdbGuid => null;

    /// <summary>PDB age exposed by the loaded image; null when not loaded or unavailable.</summary>
    uint? PdbAge => null;
}
