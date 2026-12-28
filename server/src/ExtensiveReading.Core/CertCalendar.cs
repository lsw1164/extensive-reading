namespace ExtensiveReading.Core;

/// <summary>
/// A certification day runs from 02:01 KST to 02:01 KST the next day, and a week starts on Monday.
/// Korea has no daylight saving time, so a fixed offset is exact.
/// </summary>
public static class CertCalendar
{
    private static readonly TimeSpan Kst = TimeSpan.FromHours(9);
    private static readonly TimeSpan DayStart = new(2, 1, 0);

    /// <summary>Korean wall-clock time, for display.</summary>
    public static DateTime ToKst(DateTimeOffset at) => at.UtcDateTime + Kst;

    public static DateOnly DayOf(DateTimeOffset at) =>
        DateOnly.FromDateTime((at.UtcDateTime + Kst - DayStart));

    public static DateTimeOffset StartOf(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue) + DayStart, Kst).ToUniversalTime();
}

/// <summary>A certification week, identified by its Monday.</summary>
public readonly record struct CertWeek : IComparable<CertWeek>
{
    public DateOnly Monday { get; }

    public CertWeek(DateOnly monday)
    {
        if (monday.DayOfWeek != DayOfWeek.Monday)
        {
            throw new ArgumentException($"{monday:yyyy-MM-dd} is not a Monday.", nameof(monday));
        }

        Monday = monday;
    }

    public static CertWeek Containing(DateOnly day) => new(day.AddDays(-(((int)day.DayOfWeek + 6) % 7)));

    public static CertWeek At(DateTimeOffset at) => Containing(CertCalendar.DayOf(at));

    public static CertWeek Parse(string key) => new(DateOnly.ParseExact(key, "yyyy-MM-dd"));

    public DateTimeOffset Start => CertCalendar.StartOf(Monday);

    /// <summary>Exclusive.</summary>
    public DateTimeOffset End => AddWeeks(1).Start;

    public CertWeek AddWeeks(int weeks) => new(Monday.AddDays(7 * weeks));

    public int CompareTo(CertWeek other) => Monday.CompareTo(other.Monday);

    public static bool operator <(CertWeek a, CertWeek b) => a.CompareTo(b) < 0;
    public static bool operator >(CertWeek a, CertWeek b) => a.CompareTo(b) > 0;
    public static bool operator <=(CertWeek a, CertWeek b) => a.CompareTo(b) <= 0;
    public static bool operator >=(CertWeek a, CertWeek b) => a.CompareTo(b) >= 0;

    public override string ToString() => Monday.ToString("yyyy-MM-dd");
}
