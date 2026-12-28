namespace ExtensiveReading.Core;

public sealed record CertEvent(string UserId, DateTimeOffset At);

public static class Certifications
{
    /// <summary>Certified days per user in the week. Several photos on one day count once.</summary>
    public static IReadOnlyDictionary<string, int> CountByUser(IEnumerable<CertEvent> events, CertWeek week) =>
        events
            .Where(e => e.At >= week.Start && e.At < week.End)
            .GroupBy(e => e.UserId)
            .ToDictionary(g => g.Key, g => g.Select(e => CertCalendar.DayOf(e.At)).Distinct().Count());
}
