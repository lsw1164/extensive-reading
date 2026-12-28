namespace ExtensiveReading.Core;

public enum EntryKind { OpeningBalance, Fine, Waiver, Payment }

/// <summary>
/// One line of a member's ledger. Entries are never edited or deleted; a mistake is voided, which keeps the record.
/// </summary>
public sealed record LedgerEntry
{
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required EntryKind Kind { get; init; }

    /// <summary>Won, always positive.</summary>
    public required long Amount { get; init; }
    public required DateTimeOffset At { get; init; }

    /// <summary>For a payment found in the bank statement, when the money arrived. <see cref="At"/> is when it was recorded.</summary>
    public DateTimeOffset? PaidAt { get; init; }
    public required string By { get; init; }
    public CertWeek? Week { get; init; }

    /// <summary>For a waiver, the id of the fine or opening balance it reduces.</summary>
    public string? ChargeId { get; init; }
    public string? Note { get; init; }
    public DateTimeOffset? VoidedAt { get; init; }
    public string? VoidedBy { get; init; }

    public bool IsCharge => Kind is EntryKind.Fine or EntryKind.OpeningBalance;

    /// <summary>Whether this belongs to the calculation that starts on this day. An opening balance is what was owed at the start, so it always does.</summary>
    public bool CountsFrom(DateOnly start) => Kind switch
    {
        EntryKind.OpeningBalance => true,
        EntryKind.Payment => DateOnly.FromDateTime(CertCalendar.ToKst(PaidAt ?? At)) >= start,
        _ => Week is not { } week || week.Monday >= start
    };

    public static string FineId(CertWeek week, string userId) => $"fine_{week}_{userId}";

    public static string OpeningId(string userId) => $"opening_{userId}";

    public static LedgerEntry Fine(CertWeek week, string userId, long amount, DateTimeOffset now) => new()
    {
        Id = FineId(week, userId), UserId = userId, Kind = EntryKind.Fine, Amount = Positive(amount), Week = week, At = now, By = "system"
    };

    public static LedgerEntry Opening(string userId, long amount, string by, DateTimeOffset now) => new()
    {
        Id = OpeningId(userId), UserId = userId, Kind = EntryKind.OpeningBalance, Amount = Positive(amount), At = now, By = by
    };

    public static LedgerEntry Payment(string id, string userId, long amount, string by, DateTimeOffset now, string? note = null, DateTimeOffset? paidAt = null) => new()
    {
        Id = id, UserId = userId, Kind = EntryKind.Payment, Amount = Positive(amount), At = now, By = by, Note = note, PaidAt = paidAt
    };

    private static long Positive(long amount) =>
        amount > 0 ? amount : throw new RuleViolationException("금액은 0원보다 커야 합니다.");
}

public enum ChargeStatus { Unpaid, AwaitingConfirmation, Paid, Waived }

public sealed record Charge(string Id, CertWeek? Week, long Amount, long Waived, long Paid, ChargeStatus Status)
{
    public long Remaining => Amount - Waived - Paid;

    /// <summary>Money already counted against this charge does not stop a waiver: it moves on to the next charge.</summary>
    public long Waivable => Amount - Waived;
}

/// <summary>A member's fines with waivers and payments applied. Payments cover the oldest charge first.</summary>
public sealed record MemberLedger(string UserId, IReadOnlyList<Charge> Charges, long Credit)
{
    /// <summary>All fines ever charged, the opening balance included.</summary>
    public long Charged => Charges.Sum(c => c.Amount);
    public long Waived => Charges.Sum(c => c.Waived);

    /// <summary>All confirmed money, the part paid in advance included.</summary>
    public long Received => Charges.Sum(c => c.Paid) + Credit;
    public long Outstanding => Charges.Sum(c => c.Remaining);
    public long AwaitingConfirmation => Charges.Where(c => c.Status == ChargeStatus.AwaitingConfirmation).Sum(c => c.Remaining);
    public long Unpaid => Outstanding - AwaitingConfirmation;

    /// <param name="claimedChargeIds">Charges the member says they have paid.</param>
    /// <param name="start">Fines, waivers and payments from before this day are left out. Null counts everything.</param>
    public static MemberLedger Build(string userId, IEnumerable<LedgerEntry> entries, IEnumerable<string>? claimedChargeIds = null, DateOnly? start = null)
    {
        var live = entries.Where(e => e.UserId == userId && e.VoidedAt is null && (start is null || e.CountsFrom(start.Value))).ToList();
        var claimed = claimedChargeIds?.ToHashSet() ?? [];
        var waivers = live.Where(e => e.Kind == EntryKind.Waiver).GroupBy(e => e.ChargeId!).ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
        var credit = live.Where(e => e.Kind == EntryKind.Payment).Sum(e => e.Amount);

        var charges = new List<Charge>();
        foreach (var e in live.Where(e => e.IsCharge).OrderBy(e => e.Week?.Monday ?? DateOnly.MinValue))
        {
            var waived = Math.Min(waivers.GetValueOrDefault(e.Id), e.Amount);
            var paid = Math.Min(credit, e.Amount - waived);
            credit -= paid;
            var status =
                waived == e.Amount ? ChargeStatus.Waived
                : waived + paid == e.Amount ? ChargeStatus.Paid
                : claimed.Contains(e.Id) ? ChargeStatus.AwaitingConfirmation
                : ChargeStatus.Unpaid;
            charges.Add(new Charge(e.Id, e.Week, e.Amount, waived, paid, status));
        }

        return new MemberLedger(userId, charges, credit);
    }

    /// <summary>Creates a waiver for all or part of one charge, paid or not.</summary>
    public LedgerEntry Waive(string id, string chargeId, long amount, string reason, string by, DateTimeOffset now)
    {
        var charge = Charges.FirstOrDefault(c => c.Id == chargeId) ?? throw new RuleViolationException("벌금을 찾을 수 없습니다.");
        if (string.IsNullOrWhiteSpace(reason)) throw new RuleViolationException("사유를 적어 주세요.");
        if (amount <= 0 || amount > charge.Waivable) throw new RuleViolationException("면책 금액은 그 주의 벌금 이하여야 합니다.");
        return new LedgerEntry
        {
            Id = id, UserId = UserId, Kind = EntryKind.Waiver, Amount = amount, ChargeId = chargeId, Week = charge.Week,
            Note = reason.Trim(), By = by, At = now
        };
    }
}
