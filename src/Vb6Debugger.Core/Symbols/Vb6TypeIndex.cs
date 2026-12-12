namespace Vb6Debugger.Core.Symbols;

public enum Vb6TypeKind { Unknown, Enum, Udt }

/// <summary>An Enum or a user-defined Type declared in VB6 source.</summary>
public sealed record Vb6TypeInfo(string Name, Vb6TypeKind Kind, IReadOnlyList<DeclaredVariable> Fields);

/// <summary>Resolves a declared type name to an Enum or a user-defined Type (null: a class, a library type or unknown).</summary>
public interface IVb6TypeResolver
{
    Vb6TypeInfo? Resolve(string typeName);

    /// <summary>Numeric <c>Const</c> values declared anywhere in the project (array bounds and fixed string lengths may use them).</summary>
    IReadOnlyDictionary<string, long> Constants => EmptyConstants;

    private static readonly IReadOnlyDictionary<string, long> EmptyConstants = new Dictionary<string, long>();
}

/// <summary>
/// Index of the Enum and Type blocks found in VB6 source texts (class and standard modules of the project).
/// A qualified name (<c>Module.Type</c>) resolves by its last segment.
/// </summary>
public sealed class Vb6SourceTypeIndex : IVb6TypeResolver
{
    private readonly Dictionary<string, Vb6TypeInfo> _types = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _constants = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _types.Count;

    public IReadOnlyDictionary<string, long> Constants => _constants;

    public void Add(string sourceText)
    {
        foreach (var type in Vb6SourceDeclarations.ParseTypeBlocks(sourceText))
            _types.TryAdd(type.Name, type);
        foreach (var (name, value) in Vb6SourceDeclarations.ParseConstants(sourceText))
            _constants.TryAdd(name, value);
    }

    /// <summary>An Enum known only by name (from a referenced type library).</summary>
    public void AddEnumName(string name) => _types.TryAdd(name, new Vb6TypeInfo(name, Vb6TypeKind.Enum, Array.Empty<DeclaredVariable>()));

    public Vb6TypeInfo? Resolve(string typeName)
    {
        int dot = typeName.LastIndexOf('.');
        return _types.TryGetValue(dot >= 0 ? typeName[(dot + 1)..] : typeName, out var info) ? info : null;
    }
}

/// <summary>Resolves against a primary resolver first, then a fallback (the class's own blocks, then the project-wide index).</summary>
public sealed class ChainedTypeResolver : IVb6TypeResolver
{
    private readonly IVb6TypeResolver? _first, _second;
    public ChainedTypeResolver(IVb6TypeResolver? first, IVb6TypeResolver? second) { _first = first; _second = second; }
    public Vb6TypeInfo? Resolve(string typeName) => _first?.Resolve(typeName) ?? _second?.Resolve(typeName);

    /// <summary>The first resolver's constants win (a module's own declaration shadows a project-wide one).</summary>
    public IReadOnlyDictionary<string, long> Constants
    {
        get
        {
            var second = _second?.Constants;
            var first = _first?.Constants;
            if (second == null || second.Count == 0) return first ?? new Dictionary<string, long>();
            if (first == null || first.Count == 0) return second;
            var merged = new Dictionary<string, long>(second, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in first) merged[name] = value;
            return merged;
        }
    }
}

/// <summary>
/// The Enum/Type index of every VB6 source directory learned so far. Directories are added as the debugger meets them (the
/// directory of a frame's source file, of another module's PDB sources); a directory's <c>.cls</c>/<c>.bas</c>/<c>.frm</c>
/// files are read once, on the first lookup after it was added. Thread-safe.
/// </summary>
public sealed class Vb6DirectoryTypeIndex : IVb6TypeResolver
{
    private readonly object _gate = new();
    private readonly Vb6SourceTypeIndex _index = new();
    public IReadOnlyDictionary<string, long> Constants { get { lock (_gate) { IndexPending(); return new Dictionary<string, long>(_index.Constants, StringComparer.OrdinalIgnoreCase); } } }
    private readonly HashSet<string> _indexed = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _pending = new();

    public void AddDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        lock (_gate)
        {
            if (!_indexed.Contains(directory) && !_pending.Contains(directory, StringComparer.OrdinalIgnoreCase)) _pending.Add(directory);
        }
    }

    public Vb6TypeInfo? Resolve(string typeName)
    {
        lock (_gate)
        {
            IndexPending();
            return _index.Resolve(typeName);
        }
    }

    private void IndexPending()
    {
        foreach (string directory in _pending)
        {
            _indexed.Add(directory);
            try
            {
                foreach (string pattern in new[] { "*.cls", "*.bas", "*.frm" })
                    foreach (string file in Directory.EnumerateFiles(directory, pattern))
                    {
                        try { _index.Add(File.ReadAllText(file, System.Text.Encoding.Latin1)); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                // the project file lists the type libraries whose Enums the sources use
                foreach (string vbp in Directory.EnumerateFiles(directory, "*.vbp"))
                {
                    try
                    {
                        foreach (string name in Vb6TypeLibraryEnums.EnumNamesReferencedBy(File.ReadAllText(vbp, System.Text.Encoding.Latin1), directory))
                            _index.AddEnumName(name);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { }
        }
        _pending.Clear();
    }
}
