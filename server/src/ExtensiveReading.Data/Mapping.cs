using ExtensiveReading.Core;
using Google.Cloud.Firestore;

namespace ExtensiveReading.Data;

internal static class Mapping
{
    public static Member ToMember(DocumentSnapshot d)
    {
        var name = Text(d, "display_name")?.Trim();
        // created_at is rewritten by the current webhook on every message, so it cannot tell when someone joined.
        return new Member(d.Id, string.IsNullOrEmpty(name) ? $"user_{d.Id}" : name, Time(d, "joined_at"));
    }

    public static MemberAccount ToAccount(DocumentSnapshot user, DocumentSnapshot? profile)
    {
        var known = profile is { Exists: true } ? profile : null;
        return new MemberAccount(ToMember(user), Text(user, "username"), user.TryGetValue<bool>("is_active", out var active) && active,
            known is null ? null : Text(known, "real_name"),
            known is not null && known.TryGetValue<List<string>>("payer_names", out var names) ? names : []);
    }

    /// <summary>Reads the calculation start from the bank state.</summary>
    public static DateOnly? ToStart(DocumentSnapshot d) => Text(d, "start") is { } start ? DateOnly.ParseExact(start, "yyyy-MM-dd") : null;

    public static Dictionary<string, object?> From(LedgerEntry e) => new()
    {
        ["user_id"] = e.UserId, ["kind"] = e.Kind.ToString(), ["amount"] = e.Amount, ["at"] = e.At, ["paid_at"] = e.PaidAt, ["by"] = e.By,
        ["week"] = e.Week?.ToString(), ["charge_id"] = e.ChargeId, ["note"] = e.Note, ["voided_at"] = e.VoidedAt, ["voided_by"] = e.VoidedBy
    };

    public static LedgerEntry ToEntry(DocumentSnapshot d) => new()
    {
        Id = d.Id, UserId = d.GetValue<string>("user_id"), Kind = Enum.Parse<EntryKind>(d.GetValue<string>("kind")),
        Amount = d.GetValue<long>("amount"), At = d.GetValue<DateTimeOffset>("at"), By = d.GetValue<string>("by"),
        Week = Week(d, "week"), ChargeId = Text(d, "charge_id"), Note = Text(d, "note"),
        PaidAt = Time(d, "paid_at"), VoidedAt = Time(d, "voided_at"), VoidedBy = Text(d, "voided_by")
    };

    public static Dictionary<string, object?> From(RestPass p) => new()
    {
        ["user_id"] = p.UserId, ["weeks"] = p.Weeks, ["reason"] = p.Reason, ["granted_by"] = p.GrantedBy, ["granted_at"] = p.GrantedAt,
        ["expires_on"] = p.ExpiresOn?.ToString("yyyy-MM-dd"), ["start_week"] = p.RequestedStart?.ToString(),
        ["ended_early_at"] = p.EndedEarlyAt?.ToString(), ["revoked"] = p.IsRevoked
    };

    public static RestPass ToPass(DocumentSnapshot d) => new()
    {
        Id = d.Id, UserId = d.GetValue<string>("user_id"), Weeks = d.GetValue<int>("weeks"), Reason = d.GetValue<string>("reason"),
        GrantedBy = d.GetValue<string>("granted_by"), GrantedAt = d.GetValue<DateTimeOffset>("granted_at"),
        ExpiresOn = Text(d, "expires_on") is { } s ? DateOnly.ParseExact(s, "yyyy-MM-dd") : null,
        StartWeek = Week(d, "start_week"), EndedEarlyAt = Week(d, "ended_early_at"), IsRevoked = d.GetValue<bool>("revoked")
    };

    public static Dictionary<string, object?> From(Settlement s) => new()
    {
        ["settled_at"] = s.SettledAt, ["fine_steps"] = s.Fines.Steps,
        ["results"] = s.Results.Select(r => new Dictionary<string, object>
        {
            ["user_id"] = r.UserId, ["name"] = r.Name, ["count"] = r.Count, ["outcome"] = r.Outcome.ToString(), ["fine"] = r.Fine
        }).ToList()
    };

    public static Settlement ToSettlement(DocumentSnapshot d) => new(
        CertWeek.Parse(d.Id), d.GetValue<DateTimeOffset>("settled_at"),
        [.. d.GetValue<List<Dictionary<string, object>>>("results").Select(r => new WeekResult(
            (string)r["user_id"], (string)r["name"], Convert.ToInt32(r["count"]), Enum.Parse<WeekOutcome>((string)r["outcome"]), (long)r["fine"]))])
        {
            PostedAt = Time(d, "posted_at"),
            Fines = d.ContainsField("fine_steps") ? ToSchedule(d, "fine_steps") : FineSchedule.Default // Settled before policies existed.
        };

    public static FinePolicy ToPolicy(DocumentSnapshot d) => new(CertWeek.Parse(d.Id), ToSchedule(d, "steps"));

    private static FineSchedule ToSchedule(DocumentSnapshot d, string field) => new([.. d.GetValue<List<long>>(field)]);

    private static string? Text(DocumentSnapshot d, string field) => d.TryGetValue<string?>(field, out var v) ? v : null;

    internal static DateTimeOffset? Time(DocumentSnapshot d, string field) => d.TryGetValue<DateTimeOffset?>(field, out var v) ? v : null;

    private static CertWeek? Week(DocumentSnapshot d, string field) => Text(d, field) is { } v ? CertWeek.Parse(v) : null;
}
