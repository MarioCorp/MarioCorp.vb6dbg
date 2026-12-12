using System.Text;
using System.Text.RegularExpressions;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// DAP hit-condition and logpoint semantics, kept independent of the native engine
/// so they can be unit tested.
/// </summary>
public static class BreakpointHitPolicy
{
    private static readonly Regex HitConditionPattern = new(
        @"^\s*(?<op>==|>=|<=|>|<|=|%)?\s*(?<n>\d+)\s*$", RegexOptions.Compiled);

    private static readonly Regex LogPlaceholder = new(@"\{(?<expr>[^{}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// True when a breakpoint whose condition already passed should stop at the given
    /// 1-based hit number. An empty condition always stops; an unparseable condition
    /// fails open so a typo never silently suppresses the breakpoint.
    /// </summary>
    public static bool ShouldStop(string? hitCondition, int hitCount)
    {
        if (string.IsNullOrWhiteSpace(hitCondition)) return true;
        var match = HitConditionPattern.Match(hitCondition);
        if (!match.Success || !int.TryParse(match.Groups["n"].Value, out int n)) return true;

        return match.Groups["op"].Value switch
        {
            "" or "=" or "==" => hitCount == n,
            ">=" => hitCount >= n,
            ">" => hitCount > n,
            "<=" => hitCount <= n,
            "<" => hitCount < n,
            "%" => n > 0 && hitCount % n == 0,
            _ => true,
        };
    }

    /// <summary>The outcome of one INT3 hit across every breakpoint that owns the address.</summary>
    /// <param name="Stop">Some owner wants the target stopped.</param>
    /// <param name="StopBreakpointId">The first owner (claim order) that stops it.</param>
    /// <param name="Logs">Logpoint messages to deliver, one per logpoint owner whose hit condition was met.</param>
    /// <param name="Condition">Condition of the stopping owner when it could not be evaluated.</param>
    /// <param name="ConditionError">Why that condition could not be evaluated (the stop is fail-open).</param>
    public sealed record HitDecision(
        bool Stop,
        string? StopBreakpointId,
        IReadOnlyList<(string BreakpointId, string Message)> Logs,
        string? Condition,
        string? ConditionError);

    /// <summary>
    /// Applies condition, hit count, logpoint and hit condition to EVERY owner of the address, with no
    /// short-circuit: an owner that already decided to stop must not freeze its neighbours' counters or skip
    /// their logpoints. An owner whose condition is false is skipped without counting the hit.
    /// </summary>
    public static HitDecision Decide(
        IEnumerable<Breakpoint> owners,
        Func<Breakpoint, (bool Passes, string? Error)> evaluateCondition,
        Func<Breakpoint, string, string> evaluateLogExpression)
    {
        bool stop = false;
        string? stopId = null, stopCondition = null, stopError = null;
        var logs = new List<(string, string)>();

        foreach (var owner in owners)
        {
            string? error = null;
            if (!string.IsNullOrWhiteSpace(owner.Condition))
            {
                var (passes, conditionError) = evaluateCondition(owner);
                error = conditionError;
                if (!passes) continue;
            }

            int hit = ++owner.HitCount;
            bool met = ShouldStop(owner.HitCondition, hit);
            if (!string.IsNullOrWhiteSpace(owner.LogMessage))
            {
                if (met)
                    logs.Add((owner.Id, FormatLogMessage(owner.LogMessage, expr => evaluateLogExpression(owner, expr))));
                continue; // a logpoint never stops the target
            }

            if (met && !stop)
            {
                stop = true;
                stopId = owner.Id;
                stopCondition = error == null ? null : owner.Condition;
                stopError = error;
            }
        }

        return new HitDecision(stop, stopId, logs, stopCondition, stopError);
    }

    /// <summary>Replaces every <c>{expression}</c> in a logpoint message with <paramref name="evaluate"/>.</summary>
    public static string FormatLogMessage(string message, Func<string, string> evaluate)
    {
        var builder = new StringBuilder();
        int last = 0;
        foreach (Match m in LogPlaceholder.Matches(message))
        {
            builder.Append(message, last, m.Index - last);
            string text;
            try { text = evaluate(m.Groups["expr"].Value.Trim()); }
            catch (Exception ex) { text = $"<error: {ex.Message}>"; }
            builder.Append(text);
            last = m.Index + m.Length;
        }
        builder.Append(message, last, message.Length - last);
        return builder.ToString();
    }
}
