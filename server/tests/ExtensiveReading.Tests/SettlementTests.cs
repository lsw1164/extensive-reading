using ExtensiveReading.Core;

namespace ExtensiveReading.Tests;

public class SettlementTests
{
    private static readonly CertWeek Week = CertWeek.Parse("2027-01-11");
    private static DateTimeOffset Kst(string s) => DateTimeOffset.Parse(s + "+09:00");

    private static WeekResult Settle(int count, Member? member = null, RestPass[]? passes = null, CertWeek[]? groupRest = null) =>
        Assert.Single(Settlement.Calculate(Week, [member ?? new Member("u", "이름")], new Dictionary<string, int> { ["u"] = count, ["gone"] = 1 },
            passes ?? [], (groupRest ?? []).ToHashSet(), new ClubRules(), Week.End).Results);

    [Theory]
    [InlineData(0, 6000)]
    [InlineData(2, 2000)]
    [InlineData(3, 0)]
    [InlineData(5, 0)]
    public void Fines_each_missed_day(int count, long fine) => Assert.Equal(fine, Settle(count).Fine);

    [Fact]
    public void Resting_members_are_not_fined()
    {
        var pass = RestPass.Grant("p", "u", 1, "휴가", "op", Kst("2027-01-05T12:00")).Use(Week, [], Kst("2027-01-05T12:00"));
        Assert.Equal((WeekOutcome.Resting, 0L), (Settle(0, passes: [pass]).Outcome, Settle(0, passes: [pass]).Fine));
        Assert.Equal((WeekOutcome.GroupRest, 0L), (Settle(0, groupRest: [Week]).Outcome, Settle(0, groupRest: [Week]).Fine));
    }

    [Fact]
    public void First_week_is_free_and_the_next_is_not()
    {
        Assert.Equal(WeekOutcome.FirstWeek, Settle(0, new Member("u", "n", Kst("2027-01-14T12:00"))).Outcome);
        Assert.Equal(WeekOutcome.Fined, Settle(0, new Member("u", "n", Kst("2027-01-11T02:00"))).Outcome);
    }

    [Fact]
    public void Unfinished_week_is_refused() =>
        Assert.Throws<RuleViolationException>(() => Settlement.Calculate(Week, [], new Dictionary<string, int>(), [],
            new HashSet<CertWeek>(), new ClubRules(), Week.End.AddSeconds(-1)));
}
