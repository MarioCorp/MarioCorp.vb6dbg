using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Member layout of a VB6 class derived from its source. The rules were measured on a probe component whose every member
/// holds a known value (see tests/probe), not assumed:
/// <list type="bullet">
/// <item>instance data starts at +0x34;</item>
/// <item>Public variables are stored first (in declaration order), then the private ones (in declaration order);</item>
/// <item>a <c>WithEvents</c> variable takes no slot;</item>
/// <item>instance data is packed to 4 bytes: Byte 1, Integer/Boolean 2, Long/Single/String/Object/Enum 4, Double/Currency/Date 8 bytes aligned to 4, Variant 16;</item>
/// <item><c>String * N</c> is stored inline (2N bytes, aligned to 2);</item>
/// <item>a class-level fixed-size array is a 4-byte element VARTYPE plus a SAFEARRAY descriptor (16 + 8 per dimension) whose data pointer leads to the elements; a dynamic array is a pointer;</item>
/// <item>a user-defined Type is stored inline, its members aligned naturally (at most 4), a fixed-size array inside it as raw elements, its size rounded up to its largest alignment.</item>
/// </list>
/// A size that cannot be determined (a constant declared elsewhere) makes the member and every later one unresolved: no value is shown.
/// </summary>
public sealed class Vb6SourceObjectLayoutProvider : IObjectLayoutProvider
{
    public const int InstanceDataOffset = 0x34;
    private const int MaxTypeDepth = 8;

    private readonly Func<string, string?> _sourceTextForClass;
    private readonly IVb6TypeResolver? _types;

    public Vb6SourceObjectLayoutProvider(Func<string, string?> sourceTextForClass, IVb6TypeResolver? types = null)
    {
        _sourceTextForClass = sourceTextForClass;
        _types = types;
    }

    public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName)
    {
        string? text = _sourceTextForClass(typeName);
        if (text == null) return Array.Empty<DataMemberSymbol>();
        return Layout(Vb6SourceDeclarations.ParseModuleFields(text, _types?.Constants), TypesDeclaredIn(text, _types));
    }

    /// <summary>The Enum/Type blocks of this source text first, then the project-wide resolver.</summary>
    public static IVb6TypeResolver TypesDeclaredIn(string sourceText, IVb6TypeResolver? projectTypes)
    {
        var own = new Vb6SourceTypeIndex();
        own.Add(sourceText);
        return new ChainedTypeResolver(own, projectTypes);
    }

    public static IReadOnlyList<DataMemberSymbol> Layout(IReadOnlyList<DeclaredVariable> fields, IVb6TypeResolver? types = null)
    {
        var members = new List<DataMemberSymbol>(fields.Count);
        int offset = InstanceDataOffset;
        string? broken = null;
        // public variables first, then the private ones; each group in declaration order (OrderBy is stable)
        foreach (var field in fields.Where(f => !f.IsWithEvents).OrderBy(f => f.IsPublic ? 0 : 1))
        {
            if (broken != null)
            {
                members.Add(new DataMemberSymbol
                {
                    Name = field.Name, DataType = Vb6DataType.Unknown, TypeName = field.TypeName, Offset = 0,
                    UnresolvedReason = $"offset unknown: {broken}",
                });
                continue;
            }

            var measured = Measure(field, types, inUdt: false, depth: 0);
            if (measured.Unresolved != null)
            {
                broken = measured.Unresolved;
                members.Add(Symbol(field, measured, offset, unresolved: measured.Unresolved));
                continue;
            }
            offset = Align(offset, measured.Alignment);
            members.Add(Symbol(field, measured, offset));
            offset += measured.Size;
        }
        return members;
    }

    /// <summary>
    /// Describes a procedure-level variable that is stored inline in the frame (a fixed-length string, a fixed-size array or a
    /// user-defined Type), with offset 0; null for everything else (scalars, pointers, dynamic arrays, objects).
    /// </summary>
    public static DataMemberSymbol? DescribeInline(DeclaredVariable declared, IVb6TypeResolver? types)
    {
        var measured = Measure(declared, types, inUdt: false, depth: 0);
        if (measured.Unresolved != null) return null;
        bool inline = measured.FixedStringLength > 0 || measured.InlineArrayDimensions > 0 || measured.UdtMembers != null;
        return inline ? Symbol(declared, measured, 0) : null;
    }

    /// <summary>
    /// Describes a standard-module variable whose offset the PDB recorded exactly: the source declaration supplies the type, size and
    /// storage kind. For a fixed-size array the PDB offset is that of the SAFEARRAY descriptor, 4 bytes after the element VARTYPE.
    /// </summary>
    public static DataMemberSymbol? DescribeAt(DeclaredVariable declared, IVb6TypeResolver? types, int pdbOffset)
    {
        var measured = Measure(declared, types, inUdt: false, depth: 0);
        if (measured.Unresolved != null) return null;
        return Symbol(declared, measured, measured.InlineArrayDimensions > 0 ? pdbOffset - 4 : pdbOffset);
    }

    private static int Align(int offset, int alignment) => alignment <= 1 ? offset : (offset + alignment - 1) / alignment * alignment;

    private static DataMemberSymbol Symbol(DeclaredVariable field, Measured m, int offset, string? unresolved = null) => new()
    {
        Name = field.Name,
        DataType = m.DataType,
        TypeName = field.TypeName,
        Offset = offset,
        DerefCount = 0,
        FixedStringLength = m.FixedStringLength,
        InlineArrayDimensions = m.InlineArrayDimensions,
        RawArray = m.RawArray,
        UdtMembers = m.UdtMembers,
        IsEnum = m.IsEnum,
        ElementUdtMembers = m.ElementUdtMembers,
        ElementUdtSize = m.ElementUdtSize,
        Size = m.Size,
        UnresolvedReason = unresolved,
        NotDecodedReason = m.NotDecoded,
    };

    private sealed record Measured(int Size, int Alignment, Vb6DataType DataType)
    {
        public int FixedStringLength { get; init; }
        public int InlineArrayDimensions { get; init; }
        public RawArraySpec? RawArray { get; init; }
        public IReadOnlyList<DataMemberSymbol>? UdtMembers { get; init; }
        public bool IsEnum { get; init; }
        public IReadOnlyList<DataMemberSymbol>? ElementUdtMembers { get; init; }
        public int ElementUdtSize { get; init; }
        public string? Unresolved { get; init; }
        public string? NotDecoded { get; init; }
    }

    private static Measured Unknown(string reason) => new(0, 1, Vb6DataType.Unknown) { Unresolved = reason };

    private static Measured Measure(DeclaredVariable field, IVb6TypeResolver? types, bool inUdt, int depth)
    {
        if (field.UnresolvedReason != null) return Unknown(field.UnresolvedReason);

        if (field.IsArray)
        {
            // an array of user-defined Types: remember the element layout (the elements are read behind the data pointer)
            var (elementMembers, elementSize) = ElementUdt(field, types, depth);

            if (field.FixedBounds == null)
                return new Measured(4, 4, Vb6DataType.Array) { ElementUdtMembers = elementMembers, ElementUdtSize = elementSize };   // dynamic array: a SAFEARRAY pointer

            if (!inUdt)                                                             // class level: VARTYPE + descriptor
                return new Measured(4 + 16 + 8 * field.FixedBounds.Count, 4, Vb6DataType.Array)
                { InlineArrayDimensions = field.FixedBounds.Count, ElementUdtMembers = elementMembers, ElementUdtSize = elementSize };

            // inside a Type: raw elements
            var element = Measure(field with { IsArray = false, FixedBounds = null, DataType = field.ElementDataType }, types, inUdt: true, depth);
            if (element.Unresolved != null) return element;
            long count = 1;
            foreach (var bound in field.FixedBounds) count *= Math.Max(0, bound.Count);
            if (count > 1_000_000 || count * element.Size > int.MaxValue / 2) return Unknown($"array '{field.Name}' is too large");
            int size = (int)(count * element.Size);
            var spec = element.UdtMembers == null && element.InlineArrayDimensions == 0
                ? new RawArraySpec(element.DataType, field.TypeName, element.Size, field.FixedBounds)
                : null;
            return new Measured(size, element.Alignment, Vb6DataType.Array)
            {
                RawArray = spec,
                NotDecoded = spec == null ? "elements of this array are not decoded (array of user-defined Types inside a Type)" : null,
            };
        }

        if (field.FixedStringLength > 0)
            return new Measured(2 * field.FixedStringLength, 2, Vb6DataType.String) { FixedStringLength = field.FixedStringLength };

        switch (field.DataType)
        {
            case Vb6DataType.Byte: return new Measured(1, 1, field.DataType);
            case Vb6DataType.Boolean:
            case Vb6DataType.Integer: return new Measured(2, 2, field.DataType);
            case Vb6DataType.Long:
            case Vb6DataType.Single:
            case Vb6DataType.String:
            case Vb6DataType.Object: return new Measured(4, 4, field.DataType);
            case Vb6DataType.Double:
            case Vb6DataType.Currency:
            case Vb6DataType.Date: return new Measured(8, 4, field.DataType);
            case Vb6DataType.Variant: return new Measured(16, 4, Vb6DataType.Variant);
            case Vb6DataType.Unknown:
            {
                // a declared type name: an Enum (a Long), a user-defined Type (inline) or a class (an object pointer)
                var info = field.TypeName == null ? null : types?.Resolve(field.TypeName);
                if (info?.Kind == Vb6TypeKind.Enum) return new Measured(4, 4, Vb6DataType.Long) { IsEnum = true };
                if (info?.Kind == Vb6TypeKind.Udt)
                {
                    if (depth >= MaxTypeDepth) return Unknown($"type '{info.Name}' is nested too deeply");
                    return MeasureUdt(info, types, depth + 1);
                }
                return new Measured(4, 4, Vb6DataType.Object);
            }
            default:
                return Unknown($"the type of '{field.Name}' has no known size");
        }
    }

    private static (IReadOnlyList<DataMemberSymbol>? Members, int Size) ElementUdt(DeclaredVariable field, IVb6TypeResolver? types, int depth)
    {
        if (field.TypeName == null || depth >= MaxTypeDepth || types?.Resolve(field.TypeName) is not { Kind: Vb6TypeKind.Udt } info) return (null, 0);
        var m = MeasureUdt(info, types, depth + 1);
        return m.Unresolved != null ? (null, 0) : (m.UdtMembers, m.Size);
    }

    /// <summary>The element layout of a procedure-level array of user-defined Types (<c>Dim a() As tPoint</c>), or null.</summary>
    public static (IReadOnlyList<DataMemberSymbol> Members, int Size)? DescribeUdtElement(DeclaredVariable declared, IVb6TypeResolver? types)
    {
        if (!declared.IsArray) return null;
        var (members, size) = ElementUdt(declared, types, 0);
        return members == null ? null : (members, size);
    }

    private static Measured MeasureUdt(Vb6TypeInfo info, IVb6TypeResolver? types, int depth)
    {
        var members = new List<DataMemberSymbol>(info.Fields.Count);
        int offset = 0, maxAlignment = 1;
        foreach (var field in info.Fields)
        {
            var m = Measure(field, types, inUdt: true, depth);
            if (m.Unresolved != null) return Unknown($"in type '{info.Name}': {m.Unresolved}");
            offset = Align(offset, m.Alignment);
            members.Add(Symbol(field, m, offset));
            offset += m.Size;
            maxAlignment = Math.Max(maxAlignment, m.Alignment);
        }
        int size = Align(offset, maxAlignment);
        return new Measured(size, maxAlignment, Vb6DataType.Udt) { UdtMembers = members };
    }
}
