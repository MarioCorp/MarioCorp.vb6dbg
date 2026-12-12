namespace Vb6Debugger.Mcp;

internal sealed record SourceBreakpointSpec(int Line, string? Condition, string? HitCondition, string? LogMessage);

internal sealed record FunctionBreakpointSpec(string Name, string? Condition, string? HitCondition, string? LogMessage);

/// <summary>
/// Holds the breakpoints the agent has asked for, independent of any session. In VS Code the
/// editor owns this state; here the MCP server does. It is what lets breakpoints be set before a
/// session exists, replayed into every new session, and sent to a live adapter as the full
/// replacement per source file that DAP requires.
///
/// One breakpoint per source line: setting a line again replaces the earlier entry.
/// </summary>
internal sealed class BreakpointRegistry
{
    private static readonly string[] Vb6Extensions = { ".bas", ".cls", ".frm", ".ctl" };

    private readonly object _gate = new();
    private readonly Dictionary<string, List<SourceBreakpointSpec>> _byFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FunctionBreakpointSpec> _functions = new();

    public void AddSource(string file, IEnumerable<int> lines, string? condition, string? hitCondition, string? logMessage)
    {
        lock (_gate)
        {
            string key = Normalize(file);
            if (!_byFile.TryGetValue(key, out var list))
                _byFile[key] = list = new List<SourceBreakpointSpec>();
            foreach (int line in lines)
            {
                int oneBased = Math.Max(line, 1);
                list.RemoveAll(b => b.Line == oneBased);
                list.Add(new SourceBreakpointSpec(oneBased, condition, hitCondition, logMessage));
            }
            list.Sort((a, b) => a.Line.CompareTo(b.Line));
        }
    }

    public void AddFunctions(IEnumerable<string> names, string? condition, string? hitCondition, string? logMessage)
    {
        lock (_gate)
        {
            foreach (string name in names)
            {
                _functions.RemoveAll(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                _functions.Add(new FunctionBreakpointSpec(name, condition, hitCondition, logMessage));
            }
        }
    }

    /// <summary>
    /// Removes source breakpoints for one file, or, with no file, every VB6 source file's
    /// breakpoints plus all function breakpoints. Returns the removed files and counts.
    /// </summary>
    public (int Removed, IReadOnlyList<string> Files, bool FunctionsCleared) Clear(string? file)
    {
        lock (_gate)
        {
            int removed = 0;
            var files = new List<string>();
            bool functionsCleared = false;

            if (!string.IsNullOrWhiteSpace(file))
            {
                string key = Normalize(file);
                if (_byFile.Remove(key, out var list))
                {
                    removed += list.Count;
                    files.Add(key);
                }
            }
            else
            {
                foreach (var key in _byFile.Keys.Where(IsVb6Source).ToList())
                {
                    removed += _byFile[key].Count;
                    files.Add(key);
                    _byFile.Remove(key);
                }
                removed += _functions.Count;
                functionsCleared = _functions.Count > 0;
                _functions.Clear();
            }
            return (removed, files, functionsCleared);
        }
    }

    public IReadOnlyList<string> Files()
    {
        lock (_gate) return _byFile.Keys.ToList();
    }

    public IReadOnlyList<SourceBreakpointSpec> ForFile(string file)
    {
        lock (_gate)
            return _byFile.TryGetValue(Normalize(file), out var list) ? list.ToList() : new List<SourceBreakpointSpec>();
    }

    public IReadOnlyList<FunctionBreakpointSpec> Functions()
    {
        lock (_gate) return _functions.ToList();
    }

    public static object SourceArguments(string file, IEnumerable<SourceBreakpointSpec> specs)
        => new
        {
            source = new { path = file },
            breakpoints = specs.Select(s =>
            {
                var bp = new Dictionary<string, object> { ["line"] = s.Line };
                if (s.Condition != null) bp["condition"] = s.Condition;
                if (s.HitCondition != null) bp["hitCondition"] = s.HitCondition;
                if (s.LogMessage != null) bp["logMessage"] = s.LogMessage;
                return bp;
            }).ToList(),
        };

    public static object FunctionArguments(IEnumerable<FunctionBreakpointSpec> specs)
        => new
        {
            breakpoints = specs.Select(s =>
            {
                var bp = new Dictionary<string, object> { ["name"] = s.Name };
                if (s.Condition != null) bp["condition"] = s.Condition;
                if (s.HitCondition != null) bp["hitCondition"] = s.HitCondition;
                if (s.LogMessage != null) bp["logMessage"] = s.LogMessage;
                return bp;
            }).ToList(),
        };

    /// <summary>
    /// The registry key: the canonical absolute spelling, so 'C:/src/A.cls' and 'C:\src\A.cls' are one file
    /// for set, trace, clear and replay. Callers validate with <see cref="TryCanonicalize"/> first; this
    /// falls back to the trimmed, backslashed text so a registry call can never throw.
    /// </summary>
    private static string Normalize(string path)
        => TryCanonicalize(path, out string canonical, out _) ? canonical : path.Trim().Replace('/', '\\');

    public static bool TryCanonicalize(string? path, out string canonical, out string error)
        => Vb6Debugger.Core.Symbols.Vb6PathNormalizer.TryCanonicalizeLocalSourcePath(path, out canonical, out error);

    private static bool IsVb6Source(string path)
        => Vb6Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
}
