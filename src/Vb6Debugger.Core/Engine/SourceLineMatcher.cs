using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// Deterministic selection of the line record to bind a source breakpoint to.
/// VB6 PDBs can emit several same-line records from different procedures
/// (e.g. line 2090 in both <c>InsertDetails</c> and <c>UpdateDetails</c>), so
/// "first match" is unsafe: prefer a function-context match when one is
/// supplied, otherwise leave the breakpoint pending instead of silently
/// patching the wrong function.
/// </summary>
public static class SourceLineMatcher
{
    public enum Selection
    {
        /// <summary>Exactly one record matches the requested line.</summary>
        Single,

        /// <summary>Several records matched; exactly one also matched the function context.</summary>
        FunctionContext,

        /// <summary>Several records matched and none was disambiguated — caller must keep pending.</summary>
        Ambiguous,

        /// <summary>No record matches the requested line.</summary>
        Missing,
    }

    /// <summary>All candidates whose line number equals <paramref name="requestedLine"/>.</summary>
    public static IReadOnlyList<SourceLineRecord> ExactMatches(
        int requestedLine, IReadOnlyList<SourceLineRecord> candidates)
        => candidates.Where(l => l.LineNumber == requestedLine).ToList();

    /// <summary>
    /// Select the record to bind. Returns null for <see cref="Selection.Ambiguous"/>
    /// and <see cref="Selection.Missing"/> so the caller can keep the breakpoint pending.
    /// </summary>
    public static SourceLineRecord? Select(
        int requestedLine,
        string? functionContext,
        IReadOnlyList<SourceLineRecord> candidates,
        out Selection selection,
        out IReadOnlyList<SourceLineRecord> exactMatches)
    {
        exactMatches = ExactMatches(requestedLine, candidates);
        switch (exactMatches.Count)
        {
            case 1:
                selection = Selection.Single;
                return exactMatches[0];
            case 0:
                selection = Selection.Missing;
                return null;
            default:
                if (!string.IsNullOrWhiteSpace(functionContext))
                {
                    var byFunction = exactMatches
                        .Where(l => FunctionMatches(l.FunctionName, functionContext))
                        .ToList();
                    if (byFunction.Count == 1)
                    {
                        selection = Selection.FunctionContext;
                        return byFunction[0];
                    }
                }

                selection = Selection.Ambiguous;
                return null;
        }
    }

    /// <summary>Outcome of <see cref="SnapForward"/>: a record to bind, or why none is safe.</summary>
    public sealed record SnapResult(SourceLineRecord? Bound, string? Refusal);

    /// <summary>
    /// Binds a requested line that has no line record (blank, comment, Dim, label, signature or the
    /// continuation of a statement split with <c>_</c>) to the NEXT executable line, the way an IDE
    /// moves a breakpoint. The move is only allowed inside one procedure: the closest record above
    /// and the closest record below must belong to the same function (or the caller's function
    /// context must name the function of the record below). Otherwise the line is refused with a
    /// reason, never silently redirected to a procedure entry or to another procedure.
    /// </summary>
    public static SnapResult SnapForward(
        int requestedLine,
        string? functionContext,
        IReadOnlyList<SourceLineRecord> candidates)
    {
        if (candidates.Count == 0)
            return new SnapResult(null, "no line records for this file in the PDB");

        int? previousLine = null;
        int? nextLine = null;
        foreach (var record in candidates)
        {
            if (record.LineNumber < requestedLine && (previousLine == null || record.LineNumber > previousLine))
                previousLine = record.LineNumber;
            else if (record.LineNumber > requestedLine && (nextLine == null || record.LineNumber < nextLine))
                nextLine = record.LineNumber;
        }

        if (nextLine == null)
            return new SnapResult(null,
                $"no executable line at or after {requestedLine} (last executable line is {previousLine})");

        var below = candidates.Where(r => r.LineNumber == nextLine).ToList();
        var above = previousLine is { } p
            ? candidates.Where(r => r.LineNumber == p).ToList()
            : new List<SourceLineRecord>();

        List<SourceLineRecord> sameProcedure;
        if (!string.IsNullOrWhiteSpace(functionContext))
        {
            sameProcedure = below.Where(r => FunctionMatches(r.FunctionName, functionContext)).ToList();
            if (sameProcedure.Count == 0)
                return new SnapResult(null,
                    $"no executable line {requestedLine}; next executable line {nextLine} is not in '{functionContext}'");
        }
        else
        {
            sameProcedure = below
                .Where(b => above.Any(a => SameProcedure(a, b)))
                .ToList();
            if (sameProcedure.Count == 0)
            {
                string aboveName = above.Count > 0 ? above[0].FunctionName : "(file start)";
                return new SnapResult(null,
                    $"no executable line {requestedLine}: it lies between {aboveName} (line {previousLine}) and " +
                    $"{below[0].FunctionName} (line {nextLine}), not inside one procedure; pick an executable line or use a function breakpoint");
            }
        }

        if (sameProcedure.Count > 1)
            return new SnapResult(null,
                $"no executable line {requestedLine}; next executable line {nextLine} has {sameProcedure.Count} records; give a function name");
        return new SnapResult(sameProcedure[0], null);
    }

    private static readonly System.Text.RegularExpressions.Regex BlockKeyword = new(
        @"^\s*(?:Else|ElseIf|Case|Next|Loop|Wend|End\s+(?:If|Select|With))\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// True for a line that only closes or switches a block (Else, Case, Next, Loop, Wend, End If/Select/With).
    /// Such a line has no code of its own, and the next record is a different branch or loop iteration than
    /// the one the user pictured, so it must not be snapped forward silently.
    /// </summary>
    public static bool IsBlockKeywordLine(string? lineText)
        => !string.IsNullOrWhiteSpace(lineText) && BlockKeyword.IsMatch(lineText);

    private static bool SameProcedure(SourceLineRecord a, SourceLineRecord b) =>
        a.FunctionRva != 0 && b.FunctionRva != 0
            ? a.FunctionRva == b.FunctionRva
            : string.Equals(a.FunctionName, b.FunctionName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Matches a record's function name against a requested context, tolerating
    /// the <c>Module::Procedure</c>, <c>Module.Procedure</c>, and <c>Dll!Class.Procedure</c>
    /// decorations VB6 PDBs and callers use.
    /// </summary>
    public static bool FunctionMatches(string functionName, string context)
    {
        if (string.IsNullOrWhiteSpace(functionName) || string.IsNullOrWhiteSpace(context)) return false;

        int bang = context.IndexOf('!');
        if (bang >= 0 && bang + 1 < context.Length)
            context = context[(bang + 1)..];

        string normalizedFn = functionName.Replace("::", ".");
        string normalizedCtx = context.Replace("::", ".");

        return normalizedFn.Equals(normalizedCtx, StringComparison.OrdinalIgnoreCase)
            || normalizedFn.EndsWith("." + normalizedCtx, StringComparison.OrdinalIgnoreCase);
    }
}