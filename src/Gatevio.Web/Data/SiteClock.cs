namespace Gatevio.Web.Data;

/// <summary>
/// All demo sites sit in one timezone (US Pacific). Measurements are stored in
/// UTC; traffic patterns are driven by local wall-clock time, so every chart
/// and report converts through here rather than using the server's timezone.
/// </summary>
public static class SiteClock
{
    public const int UtcOffsetHours = -8;

    public static DateTime ToLocal(DateTime utc) => utc.AddHours(UtcOffsetHours);
    public static DateTime ToUtc(DateTime local) => local.AddHours(-UtcOffsetHours);
    public static DateTime NowLocal => ToLocal(DateTime.UtcNow);
    public static DateTime TodayLocal => NowLocal.Date;

    public static DateTime FloorToQuarter(DateTime t) =>
        new(t.Year, t.Month, t.Day, t.Hour, t.Minute / 15 * 15, 0, t.Kind);
}
