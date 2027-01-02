namespace ExtensiveReading.Core;

public enum RestPassStatus { Unused, Scheduled, InUse, Used, Expired, Revoked }

/// <summary>A pass that lets one member rest for a set number of weeks.</summary>
public sealed record RestPass
{
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required int Weeks { get; init; }
    public required string Reason { get; init; }
    public required string GrantedBy { get; init; }
    public required DateTimeOffset GrantedAt { get; init; }

    /// <summary>Last certification day on which the pass can be requested. The rest itself may run past it.</summary>
    public DateOnly? ExpiresOn { get; init; }
    public CertWeek? StartWeek { get; init; }

    /// <summary>Weeks an earlier, longer rest pushed this one back. Worked out by <see cref="RestSchedule"/>, not saved.</summary>
    public int DelayWeeks { get; init; }

    /// <summary>The start the member asked for. This is what is saved.</summary>
    public CertWeek? RequestedStart => StartWeek?.AddWeeks(-DelayWeeks);

    /// <summary>Weeks the whole club rested during this rest. They do not use up the pass, so the rest runs that much longer. Worked out by <see cref="RestSchedule"/>, not saved.</summary>
    public int GroupRestWeeks { get; init; }

    /// <summary>Exclusive. Set only when an operator ends a rest early.</summary>
    public CertWeek? EndedEarlyAt { get; init; }
    public bool IsRevoked { get; init; }

    /// <summary>Exclusive.</summary>
    public CertWeek? EndWeek => EndedEarlyAt ?? StartWeek?.AddWeeks(Weeks + GroupRestWeeks);

    public bool Covers(CertWeek week) => !IsRevoked && StartWeek is { } start && week >= start && week < EndWeek!.Value;

    public RestPassStatus StatusAt(DateTimeOffset now)
    {
        if (IsRevoked) return RestPassStatus.Revoked;
        var week = CertWeek.At(now);
        if (StartWeek is { } start)
        {
            return week < start ? RestPassStatus.Scheduled
                : week < EndWeek!.Value ? RestPassStatus.InUse
                : RestPassStatus.Used;
        }

        return ExpiresOn is { } last && CertCalendar.DayOf(now) > last ? RestPassStatus.Expired : RestPassStatus.Unused;
    }

    public static RestPass Grant(string id, string userId, int weeks, string reason, string by, DateTimeOffset now, DateOnly? expiresOn = null)
    {
        RequireWeeks(weeks);
        RequireReason(reason);
        return new RestPass
        {
            Id = id, UserId = userId, Weeks = weeks, Reason = reason.Trim(), GrantedBy = by, GrantedAt = now, ExpiresOn = expiresOn
        };
    }

    /// <summary>The yearly pass. Its fixed id means a member can never get two for one year.</summary>
    public static RestPass Annual(string userId, int year, ClubRules rules, DateTimeOffset now) =>
        Grant($"annual_{year}_{userId}", userId, rules.DefaultRestWeeks, $"{year}년 기본 지급", "system", now,
            rules.AnnualPassExpiresAtYearEnd ? new DateOnly(year, 12, 31) : null);

    /// <param name="allPasses">Every pass of the same member, used to refuse overlapping rests.</param>
    /// <param name="groupRests">Weeks the whole club rests, which make the rest longer.</param>
    public RestPass Use(CertWeek start, IEnumerable<RestPass> allPasses, IReadOnlySet<CertWeek> groupRests, DateTimeOffset now)
    {
        RequireUnused(now);
        if (start <= CertWeek.At(now))
        {
            throw new RuleViolationException("휴독은 시작하기 전에 신청해야 해요. 다음 주부터 골라 주세요.");
        }

        var used = RestSchedule.Extend(this with { StartWeek = start }, groupRests);
        var end = used.EndWeek!.Value;
        if (allPasses.Any(p => p.Id != Id && !p.IsRevoked && p.StartWeek is { } s && s < p.EndWeek!.Value && start < p.EndWeek!.Value && end > s))
        {
            throw new RuleViolationException("다른 휴독 기간과 겹쳐요.");
        }

        return used;
    }

    /// <summary>Takes back a request before the rest starts.</summary>
    public RestPass CancelUse(DateTimeOffset now) =>
        StatusAt(now) == RestPassStatus.Scheduled
            ? this with { StartWeek = null, DelayWeeks = 0, GroupRestWeeks = 0 }
            : throw new RuleViolationException("아직 시작하지 않은 휴독만 취소할 수 있어요.");

    /// <summary>Operator only. The current week stays a rest week, and the next one counts again.</summary>
    public RestPass EndEarly(DateTimeOffset now) =>
        StatusAt(now) == RestPassStatus.InUse
            ? this with { EndedEarlyAt = CertWeek.At(now).AddWeeks(1) }
            : throw new RuleViolationException("사용 중인 휴독만 끝낼 수 있어요.");

    public RestPass ChangeWeeks(int weeks, DateTimeOffset now)
    {
        RequireUnused(now);
        RequireWeeks(weeks);
        return this with { Weeks = weeks };
    }

    public RestPass Revoke(DateTimeOffset now)
    {
        RequireUnused(now);
        return this with { IsRevoked = true };
    }

    private void RequireUnused(DateTimeOffset now)
    {
        if (StatusAt(now) != RestPassStatus.Unused)
        {
            throw new RuleViolationException("이미 사용했거나 쓸 수 없는 휴독권이에요.");
        }
    }

    private static void RequireWeeks(int weeks)
    {
        if (weeks is < 1 or > 52) throw new RuleViolationException("휴독 기간은 1주에서 52주 사이여야 해요.");
    }

    private static void RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new RuleViolationException("사유를 적어 주세요.");
    }
}
