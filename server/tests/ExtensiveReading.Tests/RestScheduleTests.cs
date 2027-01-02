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

    [Fact]
    public void Back_to_back_rests_are_pushed_in_turn_and_come_back()
    {
        RestPass[] rests = [Rest("c", "2027-03-15", 1), Rest("a", "2027-02-01", 4), Rest("b", "2027-03-01", 2)];
        var longer = RestSchedule.Resolve(rests, Weeks("2027-02-08"));
        Assert.Equal(["3/22 ~ 3/29 새벽 2시", "2/1 ~ 3/8 새벽 2시", "3/8 ~ 3/22 새벽 2시"], longer.Select(RestText.Period));
        Assert.Equal(["3/15 ~ 3/22 새벽 2시", "2/1 ~ 3/1 새벽 2시", "3/1 ~ 3/15 새벽 2시"], Periods(None, [.. longer]));
    }

    [Fact]
    public void Free_weeks_between_rests_absorb_the_push() =>
        Assert.Equal(["2/1 ~ 3/15 새벽 2시", "3/15 ~ 3/22 새벽 2시"],
            Periods(Weeks("2027-02-08", "2027-02-15"), Rest("a", "2027-02-01", 4), Rest("b", "2027-03-08", 1)));

    [Fact]
    public void Another_members_rest_is_not_pushed() =>
        Assert.Equal(["2/1 ~ 3/8 새벽 2시", "3/1 ~ 3/8 새벽 2시"],
            Periods(Weeks("2027-02-08"), Rest("a", "2027-02-01", 4), Rest("b", "2027-03-01", 1) with { UserId = "2" }));

    [Fact]
    public void A_new_request_is_checked_against_the_pushed_periods()
    {
        var group = Weeks("2027-02-08");
        var rests = RestSchedule.Resolve([Rest("a", "2027-02-01", 4), Rest("b", "2027-03-01", 2)], group);
        var pass = RestPass.Grant("c", "1", 1, "휴가", "op", Now);
        Assert.Throws<RuleViolationException>(() => pass.Use(Week("2027-03-15"), rests, group, Now));
        Assert.Equal(Week("2027-03-29"), pass.Use(Week("2027-03-22"), rests, group, Now).EndWeek);
    }
}
