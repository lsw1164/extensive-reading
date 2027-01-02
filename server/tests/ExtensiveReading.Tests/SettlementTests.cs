using ExtensiveReading.Core;

namespace ExtensiveReading.Tests;

public class SettlementTests
{
    private static readonly CertWeek Week = CertWeek.Parse("2027-01-11");
    private static DateTimeOffset Kst(string s) => DateTimeOffset.Parse(s + "+09:00");

    private static WeekResult Settle(int count, Member? member = null, RestPass[]? passes = null, CertWeek[]? groupRest = null) =>
        Assert.Single(Settlement.Calculate(Week, [member ?? new Member("u", "이름")], new Dictionary<string, int> { ["u"] = count, ["gone"] = 1 },
            passes ?? [], (groupRest ?? []).ToHashSet(), new ClubRules(), FineSchedule.Default, Week.End).Results);

    [Theory]
    [InlineData(0, 6000)]
    [InlineData(2, 2000)]
    [InlineData(3, 0)]
    [InlineData(5, 0)]
    public void Fines_each_missed_day(int count, long fine) => Assert.Equal(fine, Settle(count).Fine);

    [Fact]
    public void Resting_members_are_not_fined()
    {
        var pass = RestPass.Grant("p", "u", 1, "휴가", "op", Kst("2027-01-05T12:00")).Use(Week, [], RestScheduleTests.None, Kst("2027-01-05T12:00"));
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
            new HashSet<CertWeek>(), new ClubRules(), FineSchedule.Default, Week.End.AddSeconds(-1)));

    [Fact]
    public void Fine_follows_the_schedule()
    {
        Assert.Equal([6000, 4000, 2000, 0, 0], Enumerable.Range(0, 5).Select(FineSchedule.Default.For));
        Assert.Equal([6000, 3000, 1000, 0, 0], Enumerable.Range(0, 5).Select(new FineSchedule(3000, 2000, 1000).For));

        var settlement = Settlement.Calculate(Week, [new Member("u", "n")], new Dictionary<string, int> { ["u"] = 1 }, [], new HashSet<CertWeek>(), new ClubRules(), new FineSchedule(3000, 2000, 1000), Week.End);
        Assert.Equal(3000, Assert.Single(settlement.Results).Fine);
        Assert.Contains("기준: 주 3회 / 인증 0회면 벌금 6,000원, 1회면 3,000원, 2회면 1,000원",
            ExtensiveReading.Web.SettlementMessage.Build(settlement, new Dictionary<string, MemberLedger> { ["u"] = MemberLedger.Build("u", []) }, [])[0]);
    }

    [Fact]
    public void Each_week_uses_the_latest_policy_that_has_begun()
    {
        var now = Week.Start.AddDays(1);
        var policies = new FinePolicies([FinePolicy.Plan(Week.AddWeeks(3), [1000, 1000], now), FinePolicy.Plan(Week.AddWeeks(1), [3000, 2000, 1000], now)]);
        Assert.Equal([4000, 3000, 3000, 1000, 1000], Enumerable.Range(0, 5).Select(i => policies.For(Week.AddWeeks(i)).For(1)));
        Assert.Throws<RuleViolationException>(() => FinePolicy.Plan(Week, [1000], now)); // Already running.
        Assert.Throws<RuleViolationException>(() => FinePolicy.Plan(Week.AddWeeks(1), [], now));
        Assert.Throws<RuleViolationException>(() => FinePolicy.Plan(Week.AddWeeks(1), [-1], now));
    }
}
