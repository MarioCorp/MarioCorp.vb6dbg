namespace Vb6Debugger.Core.Memory;

/// <summary>
/// Minimal OLE automation date helper (converts an OLE DATE double to DateTime).
/// </summary>
public static class OleDate
{
    private static readonly DateTime OaEpoch = new(1899, 12, 30, 0, 0, 0, DateTimeKind.Unspecified);

    public static DateTime FromOADate(double oa)
    {
        if (double.IsNaN(oa) || double.IsInfinity(oa)) return OaEpoch;
        // Handle 1899-12-30 vs 1900-01-00 quirk minimally.
        const double ticksPerDay = TimeSpan.TicksPerDay;
        long ticks = (long)(oa * ticksPerDay);
        return OaEpoch.AddTicks(ticks);
    }

    public static double ToOADate(DateTime dt)
    {
        if (dt.Year < 1900) return 0;
        return (dt - OaEpoch).TotalDays;
    }
}
