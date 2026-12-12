using System.Text.RegularExpressions;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Symbols;

/// <summary>A variable or parameter declared in VB6 source for one procedure.</summary>
public sealed record DeclaredVariable(
    string Name,
    Vb6DataType DataType,
    string? TypeName,
    bool IsParameter,
    bool ByVal,
    bool IsArray)
{
    /// <summary>Declared <c>Public</c> at module level: VB6 stores public variables of a class before the private ones.</summary>
    public bool IsPublic { get; init; }

    /// <summary>Declared with <c>Static</c>: the PDB does not record where such a variable is stored.</summary>
    public bool IsStatic { get; init; }

    /// <summary>The declared element type of an array (<see cref="DataType"/> is <c>Array</c> for arrays).</summary>
    public Vb6DataType ElementDataType { get; init; }

    /// <summary><c>WithEvents</c>: the field takes no slot in the instance data.</summary>
    public bool IsWithEvents { get; init; }

    /// <summary><c>String * N</c>: N characters stored inline (2N bytes); 0 for an ordinary String.</summary>
    public int FixedStringLength { get; init; }

    /// <summary>Bounds of a fixed-size array (<c>a(1 To 5)</c>, <c>a(3)</c>); null for a dynamic array or a non-array.</summary>
    public IReadOnlyList<ArrayBound>? FixedBounds { get; init; }

    /// <summary>Why the size of this declaration is unknown (a bound or length written as a constant that is not declared in this module).</summary>
    public string? UnresolvedReason { get; init; }
}

/// <summary>One dimension of a fixed-size array declaration.</summary>
public readonly record struct ArrayBound(long Lower, long Upper)
{
    public long Count => Upper - Lower + 1;
}

/// <summary>
/// VB6 linker PDBs name locals but leave their types unresolved, so the declared types
/// are recovered from the source text of the procedure the stopped frame is in.
/// </summary>
public static class Vb6SourceDeclarations
{
    private static readonly Regex ProcedureHeader = new(
        @"^\s*(?:(?:Public|Private|Friend|Static)\s+)*(?<kind>Function|Sub|Property\s+(?:Get|Let|Set))\s+(?<name>\w+)\s*(?:\((?<params>.*)\))?\s*(?:As\s+(?<ret>[\w.]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProcedureEnd = new(
        @"^\s*End\s+(?:Function|Sub|Property)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DimLine = new(
        @"^\s*(?<keyword>Dim|Static)\s+(?<rest>.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Declarator = new(
        @"^\s*(?<events>WithEvents\s+)?(?<name>\w+)\s*(?<array>\([^)]*\))?\s*(?:As\s+(?:New\s+)?(?<type>[\w.]+)(?:\s*\*\s*(?<flen>\w+))?)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConstLine = new(
        @"^\s*(?:(?:Public|Private|Global)\s+)?Const\s+(?<name>\w+)\s*(?:As\s+\w+)?\s*=\s*(?<value>-?\d+|&H[0-9A-Fa-f]+&?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Parameter = new(
        @"^\s*(?:Optional\s+)?(?:(?<mode>ByVal|ByRef)\s+)?(?:ParamArray\s+)?(?<name>\w+)\s*(?<array>\(\s*\))?\s*(?:As\s+(?<type>[\w.]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Declared variables of the procedure named like the PDB function
    /// (<c>Class::Method</c>; property accessors are <c>Name__Let/__Get/__Set</c>).
    /// Returns null when the procedure is not found.
    /// </summary>
    public static IReadOnlyDictionary<string, DeclaredVariable>? Parse(string sourceText, string pdbFunctionName, IReadOnlyDictionary<string, long>? projectConstants = null)
    {
        string target = pdbFunctionName;
        int separator = target.LastIndexOf("::", StringComparison.Ordinal);
        if (separator >= 0) target = target[(separator + 2)..];

        var lines = JoinContinuations(sourceText);
        for (int i = 0; i < lines.Count; i++)
        {
            var header = ProcedureHeader.Match(lines[i]);
            if (!header.Success || !PdbName(header).Equals(target, StringComparison.OrdinalIgnoreCase))
                continue;

            var result = new Dictionary<string, DeclaredVariable>(StringComparer.OrdinalIgnoreCase);
            var constants = MergeConstants(ParseConstants(sourceText), projectConstants);
            foreach (var parameter in SplitTopLevel(header.Groups["params"].Value))
                AddParameter(result, parameter);

            if (header.Groups["kind"].Value.StartsWith("Function", StringComparison.OrdinalIgnoreCase))
            {
                string name = header.Groups["name"].Value;
                var (type, typeName) = MapType(header.Groups["ret"].Success ? header.Groups["ret"].Value : null);
                result[name] = new DeclaredVariable(name, type, typeName, false, false, false);
            }

            for (int j = i + 1; j < lines.Count && !ProcedureEnd.IsMatch(lines[j]); j++)
            {
                var dim = DimLine.Match(StripComment(lines[j]));
                if (!dim.Success) continue;
                bool isStatic = dim.Groups["keyword"].Value.Equals("Static", StringComparison.OrdinalIgnoreCase);
                foreach (var declarator in SplitTopLevel(dim.Groups["rest"].Value))
                    AddLocal(result, declarator, constants, isStatic);
            }
            return result;
        }
        return null;
    }

    private static readonly Regex FieldLine = new(
        @"^\s*(?<scope>Private|Public|Dim|Friend)\s+(?!Const\b|Declare\b|Event\b|Enum\b|Type\b|Function\b|Sub\b|Property\b|Static\b)(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BlockStart = new(
        @"^\s*(?:(?:Public|Private)\s+)?(?:Type|Enum)\s+\w+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BlockEnd = new(
        @"^\s*End\s+(?:Type|Enum)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Module-level fields of a class, in declaration order, up to the first procedure.
    /// Constants, Enum/Type blocks, events and declares are excluded. Each field carries what decides its place in the
    /// instance: scope, WithEvents, fixed-length string size and fixed array bounds.
    /// </summary>
    public static IReadOnlyList<DeclaredVariable> ParseModuleFields(string sourceText, IReadOnlyDictionary<string, long>? projectConstants = null)
    {
        var fields = new List<DeclaredVariable>();
        var constants = MergeConstants(ParseConstants(sourceText), projectConstants);
        bool inBlock = false;
        foreach (string line in JoinContinuations(sourceText))
        {
            if (inBlock) { inBlock = !BlockEnd.IsMatch(line); continue; }
            if (BlockStart.IsMatch(line)) { inBlock = true; continue; }
            if (ProcedureHeader.IsMatch(line)) break;

            var match = FieldLine.Match(StripComment(line));
            if (!match.Success) continue;
            bool isPublic = match.Groups["scope"].Value.Equals("Public", StringComparison.OrdinalIgnoreCase);
            foreach (string declarator in SplitTopLevel(match.Groups["rest"].Value))
            {
                var parsed = Declarator.Match(declarator);
                if (parsed.Success) fields.Add(BuildDeclared(parsed, constants, isPublic));
            }
        }
        return fields;
    }

    /// <summary>The module's own constants shadow project-wide ones of the same name.</summary>
    private static IReadOnlyDictionary<string, long> MergeConstants(IReadOnlyDictionary<string, long> own, IReadOnlyDictionary<string, long>? project)
    {
        if (project == null || project.Count == 0) return own;
        var merged = new Dictionary<string, long>(project, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in own) merged[name] = value;
        return merged;
    }

    /// <summary>Numeric <c>Const</c> values declared in this source text (used to resolve array bounds and fixed string lengths).</summary>
    public static IReadOnlyDictionary<string, long> ParseConstants(string sourceText)
    {
        var constants = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in JoinContinuations(sourceText))
        {
            var match = ConstLine.Match(StripComment(line));
            if (!match.Success) continue;
            if (TryParseNumber(match.Groups["value"].Value, out long value)) constants[match.Groups["name"].Value] = value;
        }
        return constants;
    }

    private static bool TryParseNumber(string text, out long value)
    {
        text = text.Trim().TrimEnd('&');
        if (text.StartsWith("&H", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out value);
        return long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static DeclaredVariable BuildDeclared(Match declarator, IReadOnlyDictionary<string, long>? constants, bool isPublic)
    {
        var (type, typeName) = MapType(declarator.Groups["type"].Success ? declarator.Groups["type"].Value : null);
        bool isArray = declarator.Groups["array"].Success;
        string name = declarator.Groups["name"].Value;
        string? unresolved = null;

        IReadOnlyList<ArrayBound>? bounds = null;
        if (isArray)
        {
            string inner = declarator.Groups["array"].Value.Trim('(', ')', ' ');
            if (inner.Length > 0)
            {
                var list = new List<ArrayBound>();
                foreach (string dimension in SplitTopLevel(inner))
                {
                    string[] parts = Regex.Split(dimension.Trim(), @"\s+To\s+", RegexOptions.IgnoreCase);
                    if (TryBound(parts[^1], constants, out long upper) && (parts.Length == 1 || TryBound(parts[0], constants, out _)))
                    {
                        long lower = 0;
                        if (parts.Length > 1) TryBound(parts[0], constants, out lower);
                        list.Add(new ArrayBound(lower, upper));
                    }
                    else
                    {
                        unresolved = $"the bounds of '{name}' use a constant that is not declared in this module ('{dimension.Trim()}')";
                        list = null!;
                        break;
                    }
                }
                bounds = list;
            }
        }

        int fixedLength = 0;
        if (declarator.Groups["flen"].Success)
        {
            if (TryBound(declarator.Groups["flen"].Value, constants, out long length) && length > 0 && length <= 65526) fixedLength = (int)length;
            else unresolved = $"the length of fixed string '{name}' uses a constant that is not declared in this module ('{declarator.Groups["flen"].Value}')";
        }

        return new DeclaredVariable(name, isArray ? Vb6DataType.Array : type, typeName, false, false, isArray)
        {
            IsPublic = isPublic,
            ElementDataType = type,
            IsWithEvents = declarator.Groups["events"].Success,
            FixedStringLength = fixedLength,
            FixedBounds = bounds,
            UnresolvedReason = unresolved,
        };
    }

    private static bool TryBound(string token, IReadOnlyDictionary<string, long>? constants, out long value)
    {
        token = token.Trim();
        if (TryParseNumber(token, out value)) return true;
        if (constants != null && constants.TryGetValue(token, out value)) return true;
        value = 0;
        return false;
    }

    /// <summary>The Enum and Type blocks of a source text (for resolving a declared type name to an Enum or a user-defined Type).</summary>
    public static IReadOnlyList<Vb6TypeInfo> ParseTypeBlocks(string sourceText, IReadOnlyDictionary<string, long>? projectConstants = null)
    {
        var result = new List<Vb6TypeInfo>();
        var constants = MergeConstants(ParseConstants(sourceText), projectConstants);
        Vb6TypeKind kind = Vb6TypeKind.Unknown; string? name = null; var fields = new List<DeclaredVariable>();
        foreach (string raw in JoinContinuations(sourceText))
        {
            string line = StripComment(raw);
            if (kind == Vb6TypeKind.Unknown)
            {
                var m = Regex.Match(line, @"^\s*(?:Public\s+|Private\s+)?(?<kind>Type|Enum)\s+(?<name>\w+)\s*$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                kind = m.Groups["kind"].Value.Equals("Enum", StringComparison.OrdinalIgnoreCase) ? Vb6TypeKind.Enum : Vb6TypeKind.Udt;
                name = m.Groups["name"].Value; fields = new List<DeclaredVariable>();
                continue;
            }
            if (BlockEnd.IsMatch(line)) { result.Add(new Vb6TypeInfo(name!, kind, fields)); kind = Vb6TypeKind.Unknown; continue; }
            if (kind == Vb6TypeKind.Udt)
            {
                var parsed = Declarator.Match(line.Trim());
                if (parsed.Success && line.Trim().Length > 0) fields.Add(BuildDeclared(parsed, constants, true));
            }
        }
        return result;
    }

    private static string PdbName(Match header)
    {
        string name = header.Groups["name"].Value;
        string kind = header.Groups["kind"].Value;
        if (kind.StartsWith("Property", StringComparison.OrdinalIgnoreCase))
            return $"{name}__{kind.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]}";
        return name;
    }

    private static void AddParameter(Dictionary<string, DeclaredVariable> result, string text)
    {
        var match = Parameter.Match(text);
        if (!match.Success) return;
        var (type, typeName) = MapType(match.Groups["type"].Success ? match.Groups["type"].Value : null);
        bool isArray = match.Groups["array"].Success;
        bool byVal = match.Groups["mode"].Success &&
                     match.Groups["mode"].Value.Equals("ByVal", StringComparison.OrdinalIgnoreCase);
        result[match.Groups["name"].Value] = new DeclaredVariable(
            match.Groups["name"].Value, isArray ? Vb6DataType.Array : type, typeName, true, byVal, isArray);
    }

    private static void AddLocal(Dictionary<string, DeclaredVariable> result, string text, IReadOnlyDictionary<string, long>? constants, bool isStatic)
    {
        var match = Declarator.Match(text);
        if (!match.Success) return;
        var declared = BuildDeclared(match, constants, false) with { IsStatic = isStatic };
        result[declared.Name] = declared;
    }

    /// <summary>A name that is not a VB6 intrinsic is a class, Enum or Type: reported as Unknown with its name.</summary>
    private static (Vb6DataType Type, string? TypeName) MapType(string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared)) return (Vb6DataType.Variant, null);
        return declared.ToLowerInvariant() switch
        {
            "string" => (Vb6DataType.String, null),
            "long" => (Vb6DataType.Long, null),
            "integer" => (Vb6DataType.Integer, null),
            "boolean" => (Vb6DataType.Boolean, null),
            "byte" => (Vb6DataType.Byte, null),
            "single" => (Vb6DataType.Single, null),
            "double" => (Vb6DataType.Double, null),
            "currency" => (Vb6DataType.Currency, null),
            "date" => (Vb6DataType.Date, null),
            "variant" => (Vb6DataType.Variant, null),
            "object" => (Vb6DataType.Object, "Object"),
            _ => (Vb6DataType.Unknown, declared),
        };
    }

    private static List<string> JoinContinuations(string sourceText)
    {
        var joined = new List<string>();
        var pending = new System.Text.StringBuilder();
        foreach (string raw in sourceText.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.EndsWith(" _", StringComparison.Ordinal))
            {
                pending.Append(line, 0, line.Length - 1);
                continue;
            }
            pending.Append(line);
            joined.Add(pending.ToString());
            pending.Clear();
        }
        if (pending.Length > 0) joined.Add(pending.ToString());
        return joined;
    }

    private static string StripComment(string line)
    {
        bool inString = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inString = !inString;
            else if (line[i] == '\'' && !inString) return line[..i];
        }
        return line;
    }

    private static IEnumerable<string> SplitTopLevel(string text)
    {
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')') depth--;
            else if (text[i] == ',' && depth == 0)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
        if (start < text.Length) yield return text[start..];
    }
}
