using ExtensiveReading.Core;

namespace ExtensiveReading.Web;

/// <param name="Level">Which certified day of its week this is, counted from Monday: 1, 2, 3 and so on. 0 when not certified.</param>
public sealed record CalendarDay(DateOnly Date, bool InMonth, bool IsToday, int Level);

public sealed record CalendarRow(IReadOnlyList<CalendarDay> Days, string Title, string? Detail, bool Alert);

/// <summary>One month as rows of certification weeks, each with its result.</summary>
public static class MonthCalendar
{
    public static IReadOnlyList<CertWeek> WeeksOf(DateOnly firstOfMonth)
    {
        var weeks = new List<CertWeek>();
        for (var w = CertWeek.Containing(firstOfMonth); w.Monday < firstOfMonth.AddMonths(1); w = w.AddWeeks(1)) weeks.Add(w);
        return weeks;
    }

    /// <param name="target">This week's target.</param>
    /// <param name="ownLedger">Null when looking at someone else; fines are then left out.</param>
    public static IReadOnlyList<CalendarRow> Build(
        DateOnly firstOfMonth, string userId, IEnumerable<CertEvent> events, IReadOnlyList<RestPass> passes, IReadOnlySet<CertWeek> groupRests,
        IReadOnlyDictionary<CertWeek, Settlement> settlements, MemberLedger? ownLedger, int target, DateTimeOffset now)
    {
        var certified = events.Where(e => e.UserId == userId).Select(e => CertCalendar.DayOf(e.At)).ToHashSet();
        var today = CertCalendar.DayOf(now);
        return [.. WeeksOf(firstOfMonth).Select(week =>
        {
            var level = 0;
            var days = Enumerable.Range(0, 7).Select(i => week.Monday.AddDays(i))
                .Select(d => new CalendarDay(d, d.Month == firstOfMonth.Month, d == today, certified.Contains(d) ? ++level : 0)).ToList();
            var (title, detail, alert) = Result(week, level);
            return new CalendarRow(days, title, detail, alert);
        })];

        (string, string?, bool) Result(CertWeek week, int count)
        {
            var current = CertWeek.At(now);
            var settled = settlements.GetValueOrDefault(week)?.Results.FirstOrDefault(r => r.UserId == userId);
            if (settled is null)
            {
                if (groupRests.Contains(week)) return ("전체 휴독", null, false);
                if (passes.Any(p => p.UserId == userId && p.Covers(week))) return (week > current ? "휴독 예정" : "휴독", null, false);
                return week > current ? ("", null, false)
                    : week == current ? ($"{count}/{target}회", "진행 중", false)
                    : ($"{count}회", null, false);
            }

            // Once settled, the saved result is what counts, even if the photos or rules changed later.
            switch (settled.Outcome)
            {
                case WeekOutcome.GroupRest: return ("전체 휴독", null, false);
                case WeekOutcome.Resting: return ("휴독", null, false);
                case WeekOutcome.TargetMet: return ($"{settled.Count}회", "달성", false);
                case WeekOutcome.FirstWeek: return ($"{settled.Count}회", "첫 주", false);
            }

            var charge = ownLedger?.Charges.FirstOrDefault(c => c.Id == LedgerEntry.FineId(week, userId));
            return charge is null
                ? ($"{settled.Count}회", null, false)
                : ($"{settled.Count}회", $"{SettlementMessage.Won(charge.Remaining > 0 ? charge.Remaining : charge.Amount)} {Label(charge.Status)}", charge.Status == ChargeStatus.Unpaid);
        }
    }

    public static string Label(ChargeStatus status) => status switch
    {
        ChargeStatus.Unpaid => "미납",
        ChargeStatus.AwaitingConfirmation => "확인 대기",
        ChargeStatus.Paid => "납부 완료",
        _ => "면책"
    };
}
