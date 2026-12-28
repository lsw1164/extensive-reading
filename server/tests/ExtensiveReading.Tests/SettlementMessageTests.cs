using ExtensiveReading.Core;
using ExtensiveReading.Web;

namespace ExtensiveReading.Tests;

public class SettlementMessageTests
{
    private static readonly CertWeek Week = CertWeek.Parse("2027-01-04");
    private static readonly DateTimeOffset Now = Week.End;
    private static readonly ClubRules Rules = new();

    private static LedgerEntry Fine(string user, string week, long amount) => LedgerEntry.Fine(CertWeek.Parse(week), user, amount, Now);

    [Fact]
    public void Shows_this_week_overdue_and_total()
    {
        var pass = RestPass.Grant("p", "5", 4, "출장", "op", Now.AddDays(-20)).Use(Week, [], Now.AddDays(-20));
        var results = new Settlement(Week, Now,
        [
            new("4", "이OO", 4, WeekOutcome.TargetMet, 0), new("3", "최OO", 3, WeekOutcome.TargetMet, 0),
            new("2", "김OO", 2, WeekOutcome.Fined, 2000), new("1", "박OO", 0, WeekOutcome.Fined, 6000),
            new("5", "정OO", 0, WeekOutcome.Resting, 0)
        ]);
        var ledgers = new[]
        {
            MemberLedger.Build("1", [Fine("1", "2027-01-04", 6000), Fine("1", "2026-12-14", 2000), Fine("1", "2026-12-21", 6000)]),
            MemberLedger.Build("2", [Fine("2", "2027-01-04", 2000)]),
            MemberLedger.Build("3", [Fine("3", "2026-12-21", 4000)], ["fine_2026-12-21_3"]),
            MemberLedger.Build("4", []), MemberLedger.Build("5", [])
        }.ToDictionary(l => l.UserId);

        Assert.Equal("""
            💰 지난주 벌금 정산
            기간: 01-04 02:01 ~ 01-11 02:00
            기준: 주 3회 / 미달 1회당 2,000원

            이OO  인증 4회 ✅

            최OO  인증 3회 ✅

            김OO  인증 2회
              이번 벌금 2,000원
              👉 낼 돈 2,000원

            박OO  인증 0회
              이번 벌금 6,000원 + 밀린 벌금 8,000원 (2주)
              👉 낼 돈 14,000원

            정OO  휴독 중 (~02-01)
            """, Assert.Single(SettlementMessage.Build(results, ledgers, [pass], Rules)));
    }

    [Fact]
    public void Reported_fines_are_not_called_overdue_but_newer_ones_are()
    {
        var ledger = MemberLedger.Build("1",
            [Fine("1", "2026-12-14", 6000), Fine("1", "2026-12-21", 4000), Fine("1", "2027-01-04", 2000)], ["fine_2026-12-14_1"]);
        var text = SettlementMessage.Build(new Settlement(Week, Now, [new("1", "김OO", 2, WeekOutcome.Fined, 2000)]),
            new Dictionary<string, MemberLedger> { ["1"] = ledger }, [], Rules)[0];
        Assert.EndsWith("김OO  인증 2회\n  이번 벌금 2,000원 + 밀린 벌금 4,000원 (1주)\n  👉 낼 돈 6,000원", text);
    }

    [Fact]
    public void Credit_pays_the_new_fine()
    {
        var ledger = MemberLedger.Build("1", [Fine("1", "2027-01-04", 2000), LedgerEntry.Payment("x", "1", 3000, "op", Now)]);
        var text = SettlementMessage.Build(new Settlement(Week, Now, [new("1", "김OO", 2, WeekOutcome.Fined, 2000)]),
            new Dictionary<string, MemberLedger> { ["1"] = ledger }, [], Rules)[0];
        Assert.EndsWith("김OO  인증 2회\n  이번 벌금 2,000원 (납부 완료)", text);
    }

    [Fact]
    public void Large_group_is_split_within_the_telegram_limit()
    {
        var results = Enumerable.Range(0, 200).Select(i => new WeekResult($"{i}", $"멤버{i}", 0, WeekOutcome.Fined, 6000)).ToList();
        var messages = SettlementMessage.Build(new Settlement(Week, Now, results),
            results.ToDictionary(r => r.UserId, r => MemberLedger.Build(r.UserId, [Fine(r.UserId, "2027-01-04", 6000)])), [], Rules);
        Assert.True(messages.Count > 1);
        Assert.All(messages, m => Assert.True(m.Length <= 4096));
        Assert.All(results, r => Assert.Single(messages, m => m.Contains(r.Name + "  ")));
    }
}
