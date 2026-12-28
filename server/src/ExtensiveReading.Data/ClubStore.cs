using ExtensiveReading.Core;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace ExtensiveReading.Data;

/// <summary>
/// Reads the collections the Telegram webhook fills (users, cert_events) and owns the new ones
/// (settlements, ledger_entries, payment_claims, rest_passes, group_rest_weeks).
/// </summary>
public sealed class ClubStore(FirestoreDb db, string chatId, ClubRules rules)
{
    private CollectionReference Settlements => db.Collection("settlements");
    private CollectionReference Entries => db.Collection("ledger_entries");
    private CollectionReference Claims => db.Collection("payment_claims");
    private CollectionReference Passes => db.Collection("rest_passes");
    private CollectionReference GroupRests => db.Collection("group_rest_weeks");

    // Members and certifications

    public async Task<IReadOnlyList<Member>> ListActiveMembersAsync(CancellationToken ct = default)
    {
        var snap = await db.Collection("users")
            .WhereEqualTo("is_active", true)
            .WhereIn("chat_id", ChatId.Variants(chatId))
            .GetSnapshotAsync(ct);
        return [.. snap.Documents.Select(Mapping.ToMember)];
    }

    public async Task<Member?> FindActiveMemberAsync(string userId, CancellationToken ct = default)
    {
        var doc = await db.Collection("users").Document(userId).GetSnapshotAsync(ct);
        return doc.Exists
            && doc.TryGetValue<bool>("is_active", out var active) && active
            && doc.TryGetValue<string>("chat_id", out var chat) && ChatId.Variants(chatId).Contains(chat)
                ? Mapping.ToMember(doc) : null;
    }

    public async Task<IReadOnlyDictionary<string, int>> CountCertificationsAsync(CertWeek week, CancellationToken ct = default) =>
        Certifications.CountByUser(await ListCertificationsAsync(week, week, ct), week);

    /// <summary>Everyone's certifications, both weeks included. Filtering by user here would need an extra index.</summary>
    public async Task<IReadOnlyList<CertEvent>> ListCertificationsAsync(CertWeek first, CertWeek last, CancellationToken ct = default)
    {
        var snap = await db.Collection("cert_events")
            .WhereGreaterThanOrEqualTo("telegram_date", first.Start)
            .WhereLessThan("telegram_date", last.End)
            .GetSnapshotAsync(ct);
        return [.. snap.Documents.Select(d => new CertEvent(d.GetValue<string>("user_id"), d.GetValue<DateTimeOffset>("telegram_date")))];
    }

    // Settlement

    public async Task<Settlement?> FindSettlementAsync(CertWeek week, CancellationToken ct = default)
    {
        var doc = await Settlements.Document(week.ToString()).GetSnapshotAsync(ct);
        return doc.Exists ? Mapping.ToSettlement(doc) : null;
    }

    public async Task<IReadOnlyDictionary<CertWeek, Settlement>> FindSettlementsAsync(IEnumerable<CertWeek> weeks, CancellationToken ct = default) =>
        (await db.GetAllSnapshotsAsync(weeks.Select(w => Settlements.Document(w.ToString())), ct))
            .Where(d => d.Exists).Select(Mapping.ToSettlement).ToDictionary(s => s.Week);

    /// <summary>Settles a finished week once. Running it again returns the saved result and adds no fines.</summary>
    public async Task<Settlement> SettleAsync(CertWeek week, DateTimeOffset now, CancellationToken ct = default)
    {
        if (await FindSettlementAsync(week, ct) is { } saved) return saved;

        var members = ListActiveMembersAsync(ct);
        var counts = CountCertificationsAsync(week, ct);
        var passes = ListAllPassesAsync(ct);
        var groupRests = ListGroupRestWeeksAsync(ct);
        await Task.WhenAll(members, counts, passes, groupRests);

        var settlement = Settlement.Calculate(
            week, await members, await counts, await passes, await groupRests, rules, now);

        var batch = db.StartBatch();
        batch.Create(Settlements.Document(week.ToString()), Mapping.From(settlement));
        foreach (var r in settlement.Results.Where(r => r.Fine > 0))
        {
            var fine = LedgerEntry.Fine(week, r.UserId, r.Fine, now);
            batch.Create(Entries.Document(fine.Id), Mapping.From(fine));
        }

        try
        {
            await batch.CommitAsync(ct);
            return settlement;
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists)
        {
            // Another run saved this week between the check above and the commit.
            return await FindSettlementAsync(week, ct) ?? throw new InvalidOperationException($"Fines for {week} exist without a settlement.", e);
        }
    }

    public Task MarkSettlementPostedAsync(CertWeek week, DateTimeOffset now, CancellationToken ct = default) =>
        Settlements.Document(week.ToString()).UpdateAsync("posted_at", now, cancellationToken: ct);

    // Ledger

    public async Task<MemberLedger> GetLedgerAsync(string userId, CancellationToken ct = default)
    {
        var entries = EntriesOf(userId).GetSnapshotAsync(ct);
        var claim = Claims.Document(userId).GetSnapshotAsync(ct);
        await Task.WhenAll(entries, claim);
        return BuildLedger(userId, await entries, await claim);
    }

    public Task SetOpeningBalanceAsync(string userId, long amount, string by, DateTimeOffset now, CancellationToken ct = default) =>
        CreateAsync(LedgerEntry.Opening(userId, amount, by, now), "시작 미납액이 이미 등록되어 있습니다.", ct);

    /// <param name="paymentId">A stable id, such as the bank transaction's, so one payment is never recorded twice.</param>
    public Task AddPaymentAsync(string paymentId, string userId, long amount, string by, DateTimeOffset now, string? note = null, CancellationToken ct = default) =>
        CreateAsync(LedgerEntry.Payment(paymentId, userId, amount, by, now, note), "이미 처리한 납부입니다.", ct);

    public Task WaiveAsync(string userId, string chargeId, long amount, string reason, string by, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var ledger = await ReadLedgerAsync(tx, userId);
            var doc = Entries.Document();
            tx.Create(doc, Mapping.From(ledger.Waive(doc.Id, chargeId, amount, reason, by, now)));
        }, cancellationToken: ct);

    /// <summary>Undoes a payment, waiver or opening balance and keeps the record. Fines are waived, not voided.</summary>
    public Task VoidEntryAsync(string entryId, string by, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var doc = await tx.GetSnapshotAsync(Entries.Document(entryId));
            if (!doc.Exists) throw new RuleViolationException("기록을 찾을 수 없습니다.");
            var entry = Mapping.ToEntry(doc);
            if (entry.Kind == EntryKind.Fine) throw new RuleViolationException("벌금은 취소할 수 없습니다. 면책을 사용해 주세요.");
            if (entry.VoidedAt is not null) throw new RuleViolationException("이미 취소한 기록입니다.");
            tx.Set(doc.Reference, Mapping.From(entry with { VoidedAt = now, VoidedBy = by }));
        }, cancellationToken: ct);

    /// <summary>The member says everything owed so far is paid. Returns the amount now awaiting confirmation.</summary>
    public Task<long> ClaimPaidAsync(string userId, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var ledger = await ReadLedgerAsync(tx, userId);
            var newlyClaimed = ledger.Unpaid;
            if (newlyClaimed == 0) return 0;
            var owed = ledger.Charges.Where(c => c.Remaining > 0).ToList();
            tx.Set(Claims.Document(userId), new Dictionary<string, object>
            {
                ["user_id"] = userId, ["charge_ids"] = owed.Select(c => c.Id).ToList(), ["claimed_at"] = now
            });
            return newlyClaimed;
        }, cancellationToken: ct);

    // Rest passes

    public async Task<IReadOnlyList<RestPass>> ListPassesAsync(string userId, CancellationToken ct = default) =>
        [.. (await PassesOf(userId).GetSnapshotAsync(ct)).Documents.Select(Mapping.ToPass)];

    public async Task<IReadOnlyList<RestPass>> ListAllPassesAsync(CancellationToken ct = default) =>
        [.. (await Passes.GetSnapshotAsync(ct)).Documents.Select(Mapping.ToPass)];

    public async Task<RestPass> GrantPassAsync(string userId, int? weeks, string reason, string by, DateTimeOffset now, DateOnly? expiresOn = null, CancellationToken ct = default)
    {
        var doc = Passes.Document();
        var pass = RestPass.Grant(doc.Id, userId, weeks ?? rules.DefaultRestWeeks, reason, by, now, expiresOn);
        await doc.CreateAsync(Mapping.From(pass), ct);
        return pass;
    }

    /// <summary>Gives the yearly pass if the member does not have it. Returns false when they already do.</summary>
    public async Task<bool> GrantAnnualPassAsync(string userId, int year, DateTimeOffset now, CancellationToken ct = default)
    {
        var pass = RestPass.Annual(userId, year, rules, now);
        try
        {
            await Passes.Document(pass.Id).CreateAsync(Mapping.From(pass), ct);
            return true;
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists)
        {
            return false;
        }
    }

    /// <summary>The member's passes, first giving this year's if it is missing. This also covers people who join mid-year.</summary>
    public async Task<IReadOnlyList<RestPass>> ListPassesWithAnnualAsync(string userId, DateTimeOffset now, CancellationToken ct = default)
    {
        var passes = await ListPassesAsync(userId, ct);
        var year = CertCalendar.DayOf(now).Year;
        if (year < rules.FirstAnnualPassYear || passes.Any(p => p.Id == RestPass.Annual(userId, year, rules, now).Id)) return passes;
        await GrantAnnualPassAsync(userId, year, now, ct);
        return await ListPassesAsync(userId, ct);
    }

    /// <summary>Applies one change to a member's pass, seeing all of their passes in the same transaction.</summary>
    public Task<RestPass> ChangePassAsync(string userId, string passId, Func<RestPass, IReadOnlyList<RestPass>, RestPass> change, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var all = (await tx.GetSnapshotAsync(PassesOf(userId))).Documents.Select(Mapping.ToPass).ToList();
            var pass = all.FirstOrDefault(p => p.Id == passId) ?? throw new RuleViolationException("휴독권을 찾을 수 없습니다.");
            var changed = change(pass, all);
            tx.Set(Passes.Document(passId), Mapping.From(changed));
            return changed;
        }, cancellationToken: ct);

    public async Task<IReadOnlySet<CertWeek>> ListGroupRestWeeksAsync(CancellationToken ct = default) =>
        (await GroupRests.GetSnapshotAsync(ct)).Documents.Select(d => CertWeek.Parse(d.Id)).ToHashSet();

    public async Task AddGroupRestWeekAsync(CertWeek week, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        if (await FindSettlementAsync(week, ct) is not null)
        {
            throw new RuleViolationException("이미 정산한 주차는 전체 휴독으로 지정할 수 없습니다.");
        }

        await GroupRests.Document(week.ToString()).SetAsync(new Dictionary<string, object> { ["by"] = by, ["at"] = now }, cancellationToken: ct);
    }

    private Query EntriesOf(string userId) => Entries.WhereEqualTo("user_id", userId);

    private Query PassesOf(string userId) => Passes.WhereEqualTo("user_id", userId);

    private async Task<MemberLedger> ReadLedgerAsync(Transaction tx, string userId) =>
        BuildLedger(userId, await tx.GetSnapshotAsync(EntriesOf(userId)), await tx.GetSnapshotAsync(Claims.Document(userId)));

    private static MemberLedger BuildLedger(string userId, QuerySnapshot entries, DocumentSnapshot claim) =>
        MemberLedger.Build(userId, entries.Documents.Select(Mapping.ToEntry), claim.Exists ? claim.GetValue<List<string>>("charge_ids") : null);

    private async Task CreateAsync(LedgerEntry entry, string duplicateMessage, CancellationToken ct)
    {
        try
        {
            await Entries.Document(entry.Id).CreateAsync(Mapping.From(entry), ct);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists)
        {
            throw new RuleViolationException(duplicateMessage);
        }
    }
}
