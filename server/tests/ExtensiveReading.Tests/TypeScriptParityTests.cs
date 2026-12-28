using System.Text.Json;
using ExtensiveReading.Core;

namespace ExtensiveReading.Tests;

/// <summary>The fixture was produced by running packages/shared (time.ts, cert-events.ts), so both must agree.</summary>
public class TypeScriptParityTests
{
    private sealed record Moment(DateTimeOffset At, string DayKey, DateTimeOffset CurrentStart, DateTimeOffset CurrentEnd, DateTimeOffset LastStart);
    private sealed record Event(string UserId, DateTimeOffset At);
    private sealed record WeekCounts(DateTimeOffset Start, Dictionary<string, int> Counts);
    private sealed record Fixture(List<Event> Events, List<Moment> Moments, List<WeekCounts> Weeks);

    private static readonly Fixture Data = JsonSerializer.Deserialize<Fixture>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "typescript-parity.json")), JsonSerializerOptions.Web)!;

    [Fact]
    public void Days_and_weeks_match()
    {
        Assert.NotEmpty(Data.Moments);
        Assert.All(Data.Moments, m =>
        {
            var week = CertWeek.At(m.At);
            Assert.Equal(m.DayKey, CertCalendar.DayOf(m.At).ToString("yyyy-MM-dd"));
            Assert.Equal(m.CurrentStart, week.Start);
            Assert.Equal(m.CurrentEnd, week.End);
            Assert.Equal(m.LastStart, week.AddWeeks(-1).Start);
        });
    }

    [Fact]
    public void Weekly_counts_match()
    {
        Assert.NotEmpty(Data.Weeks);
        var events = Data.Events.Select(e => new CertEvent(e.UserId, e.At)).ToList();
        Assert.All(Data.Weeks, w =>
            Assert.Equal(w.Counts.OrderBy(x => x.Key), Certifications.CountByUser(events, CertWeek.At(w.Start)).OrderBy(x => x.Key)));
    }
}
