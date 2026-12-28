using System.Globalization;
using ExtensiveReading.Core;

namespace ExtensiveReading.Web;

public static class SettlementMessage
{
    /// <summary>Telegram refuses longer messages.</summary>
    private const int MaxLength = 4096;

    /// <summary>Usually one message; a very large group gets several, split between members.</summary>
    public static IReadOnlyList<string> Build(
        Settlement settlement, IReadOnlyDictionary<string, MemberLedger> ledgers, IReadOnlyList<RestPass> passes, ClubRules rules,
        DateTimeOffset? bankThrough = null)
    {
        var week = settlement.Week;
        var header = $"""
            💰 지난주 벌금 정산
            기간: {week.Monday:MM-dd} 02:01 ~ {week.AddWeeks(1).Monday:MM-dd} 02:00
            기준: 주 {rules.WeeklyTarget}회 / {FineRule(rules.Fines)}
            """;
        if (bankThrough is { } through) header += $"\n통장 반영: {CertCalendar.ToKst(through):MM-dd HH:mm}까지";
        if (settlement.Results.Count == 0) return [$"{header}\n\n정산할 멤버가 없어요."];

        var messages = new List<string>();
        var current = header;
        foreach (var result in settlement.Results)
        {
            var block = Block(result, ledgers[result.UserId], passes, week);
            if (current.Length + 2 + block.Length > MaxLength)
            {
                messages.Add(current);
                current = block;
            }
            else
            {
                current += "\n\n" + block;
            }
        }

        messages.Add(current);
        return messages;
    }

    private static string FineRule(FineSchedule fines) => fines.IsFlat
        ? $"미달 1회당 {Won(fines.Steps[0])}"
        : "벌금 " + string.Join(", ", Enumerable.Range(0, fines.Target).Select(count => $"{count}회 {Won(fines.For(count))}"));

    public static string Won(long amount) => amount.ToString("N0", CultureInfo.InvariantCulture) + "원";

    private static string Block(WeekResult r, MemberLedger ledger, IReadOnlyList<RestPass> passes, CertWeek week)
    {
        var fineId = LedgerEntry.FineId(week, r.UserId);
        var fine = ledger.Charges.FirstOrDefault(c => c.Id == fineId);
        // Fines the member says they paid are left out, so nobody is reminded while waiting for the bank check.
        var older = ledger.Charges.Where(c => c.Id != fineId && c.Status == ChargeStatus.Unpaid).ToList();

        var lines = new List<string>
        {
            r.Outcome switch
            {
                WeekOutcome.TargetMet => $"{r.Name}  인증 {r.Count}회 ✅",
                WeekOutcome.GroupRest => $"{r.Name}  전체 휴독",
                WeekOutcome.Resting => $"{r.Name}  휴독 중{RestEnd(r.UserId, passes, week)}",
                WeekOutcome.FirstWeek => $"{r.Name}  인증 {r.Count}회 (첫 주 벌금 없음)",
                _ => $"{r.Name}  인증 {r.Count}회"
            }
        };

        var parts = new List<string>();
        if (fine is not null)
        {
            parts.Add($"이번 벌금 {Won(fine.Amount)}" + fine.Status switch
            {
                ChargeStatus.Paid => " (납부 완료)",
                ChargeStatus.Waived => " (면책)",
                ChargeStatus.AwaitingConfirmation => " (확인 대기)",
                _ when fine.Remaining < fine.Amount => $" (남은 금액 {Won(fine.Remaining)})",
                _ => ""
            });
        }

        if (older.Count > 0)
        {
            var weeks = older.Count(c => c.Week is not null);
            parts.Add($"밀린 벌금 {Won(older.Sum(c => c.Remaining))}" + (weeks > 0 ? $" ({weeks}주)" : ""));
        }

        if (parts.Count > 0) lines.Add("  " + string.Join(" + ", parts));
        if (ledger.Unpaid > 0) lines.Add($"  👉 낼 돈 {Won(ledger.Unpaid)}");
        return string.Join("\n", lines);
    }

    private static string RestEnd(string userId, IReadOnlyList<RestPass> passes, CertWeek week) =>
        passes.FirstOrDefault(p => p.UserId == userId && p.Covers(week))?.EndWeek is { } end ? $" (~{end.Monday:MM-dd})" : "";
}
