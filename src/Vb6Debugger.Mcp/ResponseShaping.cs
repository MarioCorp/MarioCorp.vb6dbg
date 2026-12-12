using System.Text.Json;

namespace Vb6Debugger.Mcp;

/// <summary>
/// Optional filters for tool results. The default is everything: the point of the debugger is that an AI can
/// read the whole session (every breakpoint, every <c>Me</c> member). A caller that wants less asks for it
/// (<c>touchedOnly</c>, <c>meMembers</c>, <c>maxMembers</c>), and the result says what was left out.
/// </summary>
internal static class ResponseShaping
{
    public const int MaxMembersLimit = 5000;

    /// <summary>
    /// Only the breakpoints the call touched, plus a count of the rest. Matching is by source file (canonical,
    /// case-insensitive) and requested line, or by function name.
    /// </summary>
    public static object TouchedBreakpoints(
        JsonElement status, IReadOnlyCollection<string> files, IReadOnlyCollection<int> lines,
        IReadOnlyCollection<string> functionNames, bool all)
    {
        if (all || status.ValueKind != JsonValueKind.Object ||
            !status.TryGetProperty("breakpoints", out var list) || list.ValueKind != JsonValueKind.Array)
            return status.ValueKind == JsonValueKind.Object && status.TryGetProperty("breakpoints", out var whole) ? whole : status;

        var wantedFiles = new HashSet<string>(files.Select(Canonical), StringComparer.OrdinalIgnoreCase);
        var wantedLines = new HashSet<int>(lines);
        var wantedFunctions = new HashSet<string>(functionNames, StringComparer.OrdinalIgnoreCase);

        var touched = new List<JsonElement>();
        int others = 0, othersPending = 0;
        foreach (var bp in list.EnumerateArray())
        {
            if (IsTouched(bp, wantedFiles, wantedLines, wantedFunctions)) touched.Add(bp);
            else
            {
                others++;
                if (!(bp.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True)) othersPending++;
            }
        }

        return new Dictionary<string, object?>
        {
            ["touched"] = touched,
            ["otherBreakpoints"] = new { count = others, pending = othersPending, note = "omit touchedOnly to list every breakpoint" },
        };
    }

    private static bool IsTouched(JsonElement bp, HashSet<string> files, HashSet<int> lines, HashSet<string> functions)
    {
        string? kind = bp.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        if (kind == "Function")
        {
            return bp.TryGetProperty("functionName", out var fn) && fn.ValueKind == JsonValueKind.String &&
                   functions.Contains(fn.GetString() ?? string.Empty);
        }
        if (kind != "Source") return false;
        string? file = bp.TryGetProperty("sourceFile", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        int line = bp.TryGetProperty("requestedLine", out var rl) && rl.TryGetInt32(out int r) ? r
            : bp.TryGetProperty("sourceLine", out var sl) && sl.TryGetInt32(out int s) ? s : 0;
        return file != null && files.Contains(Canonical(file)) && lines.Contains(line);
    }

    private static string Canonical(string path)
    {
        try { return Path.GetFullPath(path.Trim().Replace('/', (char)92)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    /// <summary>
    /// Trims <c>me</c> in a snapshot to <paramref name="maxMembers"/> entries (or the named subset) and says how
    /// many exist. Every other field passes through unchanged; <c>meVariablesReference</c> (from the adapter)
    /// lets the caller read all members with vb6_debug_variables.
    /// </summary>
    public static object ShapeSnapshot(JsonElement snapshot, IReadOnlyCollection<string> names, int? maxMembers)
    {
        if (snapshot.ValueKind != JsonValueKind.Object) return snapshot;
        var result = new Dictionary<string, object?>();
        foreach (var property in snapshot.EnumerateObject())
            result[property.Name] = property.Value;

        if (!snapshot.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.Array)
            return result;

        var all = me.EnumerateArray().ToList();
        List<JsonElement> chosen;
        if (names.Count > 0)
        {
            chosen = all.Where(m => m.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
                                    names.Any(want => Matches(n.GetString() ?? string.Empty, want))).ToList();
        }
        else if (maxMembers is { } requested)
        {
            chosen = all.Take(Math.Clamp(requested, 1, MaxMembersLimit)).ToList();
        }
        else
        {
            return result; // no filter asked: every member, untouched
        }

        result["me"] = chosen;
        result["meMemberCount"] = all.Count;
        if (chosen.Count < all.Count)
        {
            result["meNote"] = names.Count > 0
                ? $"{chosen.Count} of {all.Count} Me members match meMembers"
                : $"showing {chosen.Count} of {all.Count} Me members (maxMembers); leave it out for all";
        }
        return result;
    }

    private static bool Matches(string name, string want)
        => want.EndsWith('*')
            ? name.StartsWith(want[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, want, StringComparison.OrdinalIgnoreCase);
}
