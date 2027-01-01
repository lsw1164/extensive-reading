using ExtensiveReading.Core;
using ExtensiveReading.Web;

namespace ExtensiveReading.Tests;

public class MonthCalendarTests
{
    [Fact]
    public void Stamps_count_up_within_a_week_even_across_months()
    {
        string[] days = ["2026-12-29", "2026-12-31", "2026-12-31", "2027-01-02", "2027-01-03", "2027-01-04"];
        var events = days.Select((d, i) => new CertEvent("u", DateTimeOffset.Parse($"{d}T{12 + i}:00+09:00")))
            .Append(new CertEvent("other", DateTimeOffset.Parse("2026-12-28T12:00+09:00")));

        var rows = MonthCalendar.Build(new DateOnly(2027, 1, 1), "u", events, [], new HashSet<CertWeek>(),
            new Dictionary<CertWeek, Settlement>(), null, 3, DateTimeOffset.Parse("2027-01-05T12:00+09:00"));

        Assert.Equal([0, 1, 0, 2, 0, 3, 4], rows[0].Days.Select(d => d.Level));
        Assert.Equal([1, 0, 0, 0, 0, 0, 0], rows[1].Days.Select(d => d.Level));
    }
}
