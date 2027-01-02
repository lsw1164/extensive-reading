using ExtensiveReading.Core;

namespace ExtensiveReading.Tests;

public class RestPassTests
{
    private static readonly ClubRules Rules = new();
    private static DateTimeOffset Kst(string s) => DateTimeOffset.Parse(s + "+09:00");
    private static CertWeek Week(string s) => CertWeek.Parse(s);
    private static RestPass Pass(string id = "p", int weeks = 4) => RestPass.Grant(id, "u", weeks, "출장", "op", Kst("2027-01-01T12:00"));

    [Fact]
    public void Covers_exactly_its_own_length()
    {
        var pass = Pass().Use(Week("2027-01-04"), [], RestScheduleTests.None, Kst("2027-01-02T12:00"));
        Assert.False(pass.Covers(Week("2026-12-28")));
        Assert.True(pass.Covers(Week("2027-01-04")));
        Assert.True(pass.Covers(Week("2027-01-25")));
        Assert.False(pass.Covers(Week("2027-02-01")));
    }

    [Fact]
    public void Must_be_requested_before_the_week_starts()
    {
        Pass().Use(Week("2027-01-04"), [], RestScheduleTests.None, Kst("2027-01-04T02:00"));
        Assert.Throws<RuleViolationException>(() => Pass().Use(Week("2027-01-04"), [], RestScheduleTests.None, Kst("2027-01-04T02:01")));
    }

    [Fact]
    public void Rests_may_touch_but_not_overlap()
    {
        var now = Kst("2027-01-02T12:00");
        var first = Pass("a").Use(Week("2027-01-11"), [], RestScheduleTests.None, now);
        Pass("b").Use(Week("2027-02-08"), [first], RestScheduleTests.None, now);
        Pass("b", 1).Use(Week("2027-01-04"), [first], RestScheduleTests.None, now);
        Assert.Throws<RuleViolationException>(() => Pass("b").Use(Week("2027-02-01"), [first], RestScheduleTests.None, now));
        Assert.Throws<RuleViolationException>(() => Pass("b", 2).Use(Week("2027-01-04"), [first], RestScheduleTests.None, now));
    }

    [Fact]
    public void Can_be_cancelled_only_before_it_starts()
    {
        var pass = Pass().Use(Week("2027-01-04"), [], RestScheduleTests.None, Kst("2027-01-02T12:00"));
        Assert.Equal(RestPassStatus.Unused, pass.CancelUse(Kst("2027-01-03T12:00")).StatusAt(Kst("2027-01-03T12:00")));
        Assert.Throws<RuleViolationException>(() => pass.CancelUse(Kst("2027-01-04T02:01")));
    }

    [Fact]
    public void Ending_early_keeps_the_current_week()
    {
        var ended = Pass().Use(Week("2027-01-04"), [], RestScheduleTests.None, Kst("2027-01-02T12:00")).EndEarly(Kst("2027-01-13T12:00"));
        Assert.True(ended.Covers(Week("2027-01-11")));
        Assert.False(ended.Covers(Week("2027-01-18")));
    }

    [Fact]
    public void Annual_pass_expires_but_a_rest_may_run_into_next_year()
    {
        var pass = RestPass.Annual("u", 2027, Rules, Kst("2027-01-01T12:00"));
        Assert.Equal(4, pass.Weeks);
        Assert.Equal(RestPassStatus.Expired, pass.StatusAt(Kst("2028-01-01T12:00")));
        Assert.True(pass.Use(Week("2028-01-03"), [], RestScheduleTests.None, Kst("2027-12-31T12:00")).Covers(Week("2028-01-24")));
        Assert.Throws<RuleViolationException>(() => pass.Use(Week("2028-01-10"), [], RestScheduleTests.None, Kst("2028-01-02T12:00")));
    }

    [Fact]
    public void Length_can_change_only_while_unused()
    {
        var now = Kst("2027-01-02T12:00");
        Assert.Equal(8, Pass().ChangeWeeks(8, now).Weeks);
        Assert.Throws<RuleViolationException>(() => Pass().Use(Week("2027-01-04"), [], RestScheduleTests.None, now).ChangeWeeks(8, now));
        Assert.Throws<RuleViolationException>(() => Pass().Revoke(now).Use(Week("2027-01-04"), [], RestScheduleTests.None, now));
    }
}
