namespace ExtensiveReading.Core;

/// <param name="JoinedAt">Null when unknown; the member then gets no first-week exemption.</param>
public sealed record Member(string UserId, string Name, DateTimeOffset? JoinedAt = null);

/// <summary>What operators see about someone. The real name is what the bank shows and must never reach other members.</summary>
/// <param name="PayerNames">Other names their money may come under, such as a family member's.</param>
public sealed record MemberAccount(Member Member, string? Username, bool IsActive, string? RealName, IReadOnlyList<string> PayerNames)
{
    public string Id => Member.UserId;
    public string Name => Member.Name;
}

public enum WeekOutcome { TargetMet, Fined, Resting, GroupRest, FirstWeek }

public sealed record WeekResult(string UserId, string Name, int Count, WeekOutcome Outcome, long Fine);

public sealed record Settlement(CertWeek Week, DateTimeOffset SettledAt, IReadOnlyList<WeekResult> Results)
{
    /// <summary>When the group message went out, or null if it has not.</summary>
    public DateTimeOffset? PostedAt { get; init; }

    /// <summary>The policy this week was settled with.</summary>
    public FineSchedule Fines { get; init; } = FineSchedule.Default;

    public static Settlement Calculate(
        CertWeek week,
        IEnumerable<Member> activeMembers,
        IReadOnlyDictionary<string, int> counts,
        IEnumerable<RestPass> passes,
        IReadOnlySet<CertWeek> groupRestWeeks,
        ClubRules rules,
        FineSchedule fines,
        DateTimeOffset now)
    {
        if (now < week.End)
        {
            throw new RuleViolationException("아직 끝나지 않은 주차는 정산할 수 없습니다.");
        }

        var resting = passes.Where(p => p.Covers(week)).Select(p => p.UserId).ToHashSet();
        var results = activeMembers.Select(m =>
        {
            var count = counts.GetValueOrDefault(m.UserId);
            var outcome =
                groupRestWeeks.Contains(week) ? WeekOutcome.GroupRest
                : resting.Contains(m.UserId) ? WeekOutcome.Resting
                : count >= fines.Target ? WeekOutcome.TargetMet
                : rules.ExemptFirstWeek && m.JoinedAt is { } joined && CertWeek.At(joined) >= week ? WeekOutcome.FirstWeek
                : WeekOutcome.Fined;
            var fine = outcome == WeekOutcome.Fined ? fines.For(count) : 0;
            return new WeekResult(m.UserId, m.Name, count, outcome, fine);
        });

        return new Settlement(week, now,
            [.. results.OrderByDescending(r => r.Count).ThenBy(r => r.Name, StringComparer.Ordinal)]) { Fines = fines };
    }
}
