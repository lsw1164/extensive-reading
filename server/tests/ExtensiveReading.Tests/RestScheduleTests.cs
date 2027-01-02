using ExtensiveReading.Core;
using ExtensiveReading.Web;

namespace ExtensiveReading.Tests;

public class RestScheduleTests
{
    public static readonly IReadOnlySet<CertWeek> None = new HashSet<CertWeek>();
    private static readonly DateTimeOffset Now = Week("2027-01-25").Start;

    private static CertWeek Week(string monday) => CertWeek.Parse(monday);
    private static HashSet<CertWeek> Weeks(params string[] mondays) => [.. mondays.Select(CertWeek.Parse)];

    private static RestPass Rest(string id, string start, int weeks) =>
        RestPass.Grant(id, "1", weeks, "휴가", "op", Now).Use(Week(start), [], None, Now);

    private static string[] Periods(IReadOnlySet<CertWeek> groupRests, params RestPass[] passes) =>
        [.. RestSchedule.Resolve(passes, groupRests).Select(RestText.Period)];

    [Theory]
    [InlineData("2/1 ~ 3/1 새벽 2시")]
    [InlineData("2/1 ~ 3/8 새벽 2시", "2027-02-08")]
    [InlineData("2/1 ~ 3/8 새벽 2시", "2027-02-01")] // The rest's first week.
    [InlineData("2/1 ~ 3/15 새벽 2시", "2027-02-22", "2027-03-01")] // The second one falls in the added week.
    [InlineData("2/1 ~ 3/1 새벽 2시", "2027-01-25", "2027-03-01")] // Just before and just after.
    public void Group_weeks_inside_a_rest_make_it_longer(string period, params string[] groupRests)
    {
        Assert.Equal([period], Periods(Weeks(groupRests), Rest("a", "2027-02-01", 4)));
        // The same when the group week was there before the request.
        Assert.Equal(period, RestText.Period(RestPass.Grant("a", "1", 4, "휴가", "op", Now).Use(Week("2027-02-01"), [], Weeks(groupRests), Now)));
    }

    [Fact]
    public void A_rest_an_operator_ended_early_stays_ended()
    {
        var ended = Rest("a", "2027-02-01", 4).EndEarly(Week("2027-02-08").Start);
        Assert.Equal(["2/1 ~ 2/15 새벽 2시"], Periods(Weeks("2027-02-08"), ended));
    }
}
