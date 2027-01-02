using ExtensiveReading.Core;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace ExtensiveReading.Data;

/// <summary>
/// Reads the collections the Telegram webhook fills (users, cert_events) and owns the new ones
/// (settlements, fine_policies, ledger_entries, payment_claims, rest_passes, rest_pass_events, group_rest_weeks, member_profiles, operators).
/// </summary>
public sealed class ClubStore(FirestoreDb db, string chatId, ClubRules rules)
{
    private CollectionReference Settlements => db.Collection(DbPaths.Settlements);
    private CollectionReference Policies => db.Collection(DbPaths.FinePolicies);
    private CollectionReference Entries => db.Collection(DbPaths.LedgerEntries);
    private CollectionReference Claims => db.Collection(DbPaths.PaymentClaims);
    private CollectionReference Passes => db.Collection(DbPaths.RestPasses);
    private CollectionReference PassEvents => db.Collection(DbPaths.RestPassEvents);
    private CollectionReference Profiles => db.Collection(DbPaths.MemberProfiles);
    private CollectionReference Operators => db.Collection(DbPaths.Operators);
    private DocumentReference BankState => db.Document(DbPaths.BankState);
    private CollectionReference GroupRests => db.Collection(DbPaths.GroupRestWeeks);

    // Members and certifications

    public async Task<IReadOnlyList<Member>> ListActiveMembersAsync(CancellationToken ct = default)
    {
        var snap = await db.Collection(DbPaths.Users)
            .WhereEqualTo("is_active", true)
            .WhereIn("chat_id", ChatId.Variants(chatId))
            .GetSnapshotAsync(ct);
        return [.. snap.Documents.Select(Mapping.ToMember)];
    }

    public async Task<Member?> FindActiveMemberAsync(string userId, CancellationToken ct = default)
    {
        var doc = await db.Collection(DbPaths.Users).Document(userId).GetSnapshotAsync(ct);
        return doc.Exists
            && doc.TryGetValue<bool>("is_active", out var active) && active
            && doc.TryGetValue<string>("chat_id", out var chat) && ChatId.Variants(chatId).Contains(chat)
                ? Mapping.ToMember(doc) : null;
    }

    /// <summary>Everyone ever registered in the group, including those who left. For operators only: it holds real names.</summary>
    public async Task<IReadOnlyList<MemberAccount>> ListAccountsAsync(CancellationToken ct = default)
    {
        var users = db.Collection(DbPaths.Users).WhereIn("chat_id", ChatId.Variants(chatId)).GetSnapshotAsync(ct);
        var profiles = Profiles.GetSnapshotAsync(ct);
        await Task.WhenAll(users, profiles);
        var byId = (await profiles).Documents.ToDictionary(d => d.Id);
        return [.. (await users).Documents.Select(d => Mapping.ToAccount(d, byId.GetValueOrDefault(d.Id)))];
    }

    public async Task<MemberAccount?> FindAccountAsync(string userId, CancellationToken ct = default)
    {
        var user = db.Collection(DbPaths.Users).Document(userId).GetSnapshotAsync(ct);
        var profile = Profiles.Document(userId).GetSnapshotAsync(ct);
        await Task.WhenAll(user, profile);
        return (await user).Exists && (await user).TryGetValue<string>("chat_id", out var chat) && ChatId.Variants(chatId).Contains(chat)
            ? Mapping.ToAccount(await user, await profile) : null;
    }

    /// <summary>Kept apart from "users", which the Telegram webhook rewrites.</summary>
    public Task SetNamesAsync(string userId, string? realName, IReadOnlyList<string> payerNames, string by, DateTimeOffset now, CancellationToken ct = default) =>
        Profiles.Document(userId).SetAsync(
            new Dictionary<string, object?> { ["real_name"] = realName, ["payer_names"] = payerNames, ["by"] = by, ["at"] = now }, cancellationToken: ct);

    // Operators

    public async Task<bool> IsOperatorAsync(string userId, CancellationToken ct = default) =>
        (await Operators.Document(userId).GetSnapshotAsync(ct)).Exists;

    public Task AddOperatorAsync(string userId, string by, DateTimeOffset now, CancellationToken ct = default) =>
        Operators.Document(userId).SetAsync(new Dictionary<string, object> { ["by"] = by, ["at"] = now }, cancellationToken: ct);

    public Task RemoveOperatorAsync(string userId, CancellationToken ct = default) =>
        Operators.Document(userId).DeleteAsync(cancellationToken: ct);

    public async Task<IReadOnlyDictionary<string, int>> CountCertificationsAsync(CertWeek week, CancellationToken ct = default) =>
        Certifications.CountByUser(await ListCertificationsAsync(week, week, ct), week);

    /// <summary>Everyone's certifications, both weeks included. Filtering by user here would need an extra index.</summary>
    public async Task<IReadOnlyList<CertEvent>> ListCertificationsAsync(CertWeek first, CertWeek last, CancellationToken ct = default)
    {
        var snap = await db.Collection(DbPaths.CertEvents)
            .WhereGreaterThanOrEqualTo("telegram_date", first.Start)
            .WhereLessThan("telegram_date", last.End)
            .GetSnapshotAsync(ct);
        return [.. snap.Documents.Select(d => new CertEvent(d.GetValue<string>("user_id"), d.GetValue<DateTimeOffset>("telegram_date")))];
    }

    /// <summary>Saves a photo as a certification. False when it, or its album, was already saved.</summary>
    public async Task<bool> SaveCertificationAsync(PostedPhoto photo, DateTimeOffset now, CancellationToken ct = default)
    {
        var id = $"tg_{chatId}_{(photo.AlbumId is { } album ? "album_" + album : photo.MessageId)}";
        try
        {
            await db.Collection(DbPaths.CertEvents).Document(id).CreateAsync(new Dictionary<string, object?>
            {
                ["event_id"] = id, ["chat_id"] = chatId, ["message_id"] = photo.MessageId, ["user_id"] = photo.From.UserId, ["user_name"] = photo.From.Name,
                ["caption"] = photo.Caption, ["photo_file_id"] = photo.FileId, ["telegram_date"] = photo.At, ["created_at"] = now
            }, ct);
            return true;
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists)
        {
            return false;
        }
    }

    /// <summary>Someone wrote in the group, so they are a member. Ignored when they left after writing it: Telegram may deliver out of order.</summary>
    public Task SeeMemberAsync(GroupPerson person, DateTimeOffset at, CancellationToken ct = default) => SaveMemberAsync(person, true, at, false, ct);

    /// <summary>Someone came in, left or was removed. Their fines and certifications stay either way.</summary>
    public Task SetMembershipAsync(GroupPerson person, bool isIn, DateTimeOffset at, CancellationToken ct = default) => SaveMemberAsync(person, isIn, at, true, ct);

    /// <summary>For someone found missing from the group, when their name is not at hand.</summary>
    public Task MarkLeftAsync(string userId, DateTimeOffset at, CancellationToken ct = default) =>
        db.Collection(DbPaths.Users).Document(userId).UpdateAsync(
            new Dictionary<string, object> { ["is_active"] = false, ["membership_at"] = at, ["updated_at"] = at }, cancellationToken: ct);

    private Task SaveMemberAsync(GroupPerson person, bool isActive, DateTimeOffset at, bool isChange, CancellationToken ct) =>
        db.RunTransactionAsync(async tx =>
        {
            var user = db.Collection(DbPaths.Users).Document(person.UserId);
            var saved = await tx.GetSnapshotAsync(user);
            if (!saved.Exists && !isActive) return; // Left without ever being registered.
            if (Mapping.Time(saved, "membership_at") is { } known && (known > at || (known == at && !isChange))) return;

            var member = new Dictionary<string, object?>
            {
                ["user_id"] = person.UserId, ["chat_id"] = chatId, ["display_name"] = person.Name, ["username"] = person.Username,
                ["first_name"] = person.FirstName, ["last_name"] = person.LastName, ["is_active"] = isActive
            };
            if (!isChange && member.All(f => saved.TryGetValue<object?>(f.Key, out var v) && Equals(v, f.Value))) return; // Most messages change nothing.

            member["updated_at"] = at;
            if (isChange) member["membership_at"] = at;
            if (!saved.Exists) member["joined_at"] = member["created_at"] = at;
            tx.Set(user, member, SetOptions.MergeAll);
        }, cancellationToken: ct);

    // Fine policies

    public async Task<FinePolicies> GetFinePoliciesAsync(CancellationToken ct = default) =>
        new((await Policies.GetSnapshotAsync(ct)).Documents.Select(Mapping.ToPolicy));

    public Task SetFinePolicyAsync(FinePolicy policy, string by, DateTimeOffset now, CancellationToken ct = default) =>
        Policies.Document(policy.From.ToString()).SetAsync(
            new Dictionary<string, object> { ["steps"] = policy.Fines.Steps, ["by"] = by, ["at"] = now }, cancellationToken: ct);

    public Task RemoveFinePolicyAsync(CertWeek from, DateTimeOffset now, CancellationToken ct = default)
    {
        FinePolicy.RequirePlanned(from, now);
        return Policies.Document(from.ToString()).DeleteAsync(cancellationToken: ct);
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
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TrySettleAsync(week, now, ct);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Aborted && attempt < 5)
            {
                // Firestore gave way to another run settling at the same moment. Its result is there on the next try.
                await Task.Delay(TimeSpan.FromMilliseconds(100 << attempt), ct);
            }
        }
    }

    private async Task<Settlement> TrySettleAsync(CertWeek week, DateTimeOffset now, CancellationToken ct)
    {
        if (await FindSettlementAsync(week, ct) is { } saved) return saved;

        var members = ListActiveMembersAsync(ct);
        var counts = CountCertificationsAsync(week, ct);
        var passes = ListAllPassesAsync(ct);
        var groupRests = ListGroupRestWeeksAsync(ct);
        var policies = GetFinePoliciesAsync(ct);
        await Task.WhenAll(members, counts, passes, groupRests, policies);

        var settlement = Settlement.Calculate(
            week, await members, await counts, await passes, await groupRests, rules, (await policies).For(week), now);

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
        var state = BankState.GetSnapshotAsync(ct);
        await Task.WhenAll(entries, claim, state);
        return BuildLedger(userId, await entries, await claim, await state);
    }

    /// <summary>Every member's ledger that has any entry.</summary>
    public async Task<IReadOnlyDictionary<string, MemberLedger>> ListLedgersAsync(CancellationToken ct = default)
    {
        var entries = Entries.GetSnapshotAsync(ct);
        var claims = Claims.GetSnapshotAsync(ct);
        var state = BankState.GetSnapshotAsync(ct);
        await Task.WhenAll(entries, claims, state);
        var start = Mapping.ToStart(await state);
        var claimed = (await claims).Documents.ToDictionary(d => d.Id, d => d.GetValue<List<string>>("charge_ids"));
        return (await entries).Documents.Select(Mapping.ToEntry).GroupBy(e => e.UserId)
            .ToDictionary(g => g.Key, g => MemberLedger.Build(g.Key, g, claimed.GetValueOrDefault(g.Key), start));
    }

    /// <summary>The raw records, newest first, voided ones included.</summary>
    public async Task<IReadOnlyList<LedgerEntry>> ListEntriesAsync(string userId, CancellationToken ct = default) =>
        [.. (await EntriesOf(userId).GetSnapshotAsync(ct)).Documents.Select(Mapping.ToEntry).OrderByDescending(e => e.At)];

    /// <summary>One per member. A mistaken one can be voided and entered again.</summary>
    public Task SetOpeningBalanceAsync(string userId, long amount, string by, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var earlier = (await tx.GetSnapshotAsync(EntriesOf(userId))).Documents.Select(Mapping.ToEntry)
                .Where(e => e.Kind == EntryKind.OpeningBalance).ToList();
            if (earlier.Any(e => e.VoidedAt is null)) throw new RuleViolationException("시작 미납액이 이미 등록돼 있어요.");
            var entry = LedgerEntry.Opening(userId, amount, by, now);
            var id = earlier.Count == 0 ? entry.Id : $"{entry.Id}_{earlier.Count + 1}";
            tx.Create(Entries.Document(id), Mapping.From(entry));
        }, cancellationToken: ct);

    /// <summary>
    /// An operator saw the money arrive. The member's report is then settled, so whatever this payment does not cover is unpaid again.
    /// Returns false when the same payment id was already recorded.
    /// </summary>
    public Task<bool> ConfirmPaymentAsync(string paymentId, string userId, long amount, string by, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var doc = Entries.Document(paymentId);
            if ((await tx.GetSnapshotAsync(doc)).Exists) return false;
            tx.Create(doc, Mapping.From(LedgerEntry.Payment(paymentId, userId, amount, by, now)));
            ClearClaim(tx, userId, by, now);
            return true;
        }, cancellationToken: ct);

    /// <summary>The member said they paid but no money came: the fines are unpaid again.</summary>
    public Task RejectClaimAsync(string userId, string by, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(tx =>
        {
            ClearClaim(tx, userId, by, now);
            return Task.CompletedTask;
        }, cancellationToken: ct);

    private void ClearClaim(Transaction tx, string userId, string by, DateTimeOffset now) =>
        tx.Set(Claims.Document(userId), new Dictionary<string, object>
        {
            ["user_id"] = userId, ["charge_ids"] = new List<string>(), ["cleared_by"] = by, ["cleared_at"] = now
        });

    /// <param name="paymentId">A stable id, such as the bank transaction's, so one payment is never recorded twice.</param>
    public Task AddPaymentAsync(string paymentId, string userId, long amount, string by, DateTimeOffset now, string? note = null, CancellationToken ct = default) =>
        CreateAsync(LedgerEntry.Payment(paymentId, userId, amount, by, now, note), "이미 처리한 납부예요.", ct);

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
            // If it came from a bank deposit, that deposit waits for an operator again.
            var deposits = await tx.GetSnapshotAsync(db.Collection(DbPaths.BankTransactions).WhereEqualTo("entry_id", entryId));
            await VoidAsync(tx, entryId, by, now);
            foreach (var d in deposits.Documents)
            {
                tx.Update(d.Reference, new Dictionary<string, object?>
                {
                    ["status"] = nameof(BankStatus.Review), ["user_id"] = null, ["entry_id"] = null, ["hold"] = true,
                    ["reason"] = "운영자가 되돌린 입금이에요.", ["by"] = by, ["changed_at"] = now
                });
            }
        }, cancellationToken: ct);

    internal async Task VoidAsync(Transaction tx, string entryId, string by, DateTimeOffset now)
    {
        var doc = await tx.GetSnapshotAsync(Entries.Document(entryId));
        if (!doc.Exists) throw new RuleViolationException("기록을 찾을 수 없어요.");
        var entry = Mapping.ToEntry(doc);
        if (entry.Kind == EntryKind.Fine) throw new RuleViolationException("벌금 기록은 취소할 수 없어요. 대신 면책해 주세요.");
        if (entry.VoidedAt is not null) throw new RuleViolationException("이미 취소한 기록이에요.");
        tx.Set(doc.Reference, Mapping.From(entry with { VoidedAt = now, VoidedBy = by }));
    }

    internal void Add(Transaction tx, LedgerEntry entry) => tx.Create(Entries.Document(entry.Id), Mapping.From(entry));

    internal async Task<(IReadOnlyList<LedgerEntry> Entries, MemberLedger Ledger)> ReadEntriesAsync(Transaction tx, string userId)
    {
        var entries = await tx.GetSnapshotAsync(EntriesOf(userId));
        return ([.. entries.Documents.Select(Mapping.ToEntry)], BuildLedger(userId, entries, await tx.GetSnapshotAsync(Claims.Document(userId)), await tx.GetSnapshotAsync(BankState)));
    }

    /// <summary>When each member last said they paid, for reports not yet cleared.</summary>
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ListClaimTimesAsync(CancellationToken ct = default) =>
        (await Claims.GetSnapshotAsync(ct)).Documents.Where(d => d.ContainsField("claimed_at")).ToDictionary(d => d.Id, d => d.GetValue<DateTimeOffset>("claimed_at"));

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
        await ResolveAsync(PassesOf(userId), ct);

    public async Task<IReadOnlyList<RestPass>> ListAllPassesAsync(CancellationToken ct = default) =>
        await ResolveAsync(Passes, ct);

    private async Task<IReadOnlyList<RestPass>> ResolveAsync(Query passes, CancellationToken ct)
    {
        var groupRests = ListGroupRestWeeksAsync(ct);
        var found = passes.GetSnapshotAsync(ct);
        await Task.WhenAll(groupRests, found);
        return RestSchedule.Resolve((await found).Documents.Select(Mapping.ToPass), await groupRests);
    }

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

    /// <summary>Applies one change to a member's pass, seeing all of their passes in the same transaction, and records who did it.</summary>
    /// <param name="by">Null when the member did it themselves.</param>
    public Task<RestPass> ChangePassAsync(string userId, string passId, Func<RestPass, IReadOnlyList<RestPass>, IReadOnlySet<CertWeek>, RestPass> change, CancellationToken ct = default, string? by = null) =>
        db.RunTransactionAsync(async tx =>
        {
            var groupRests = ToWeeks(await tx.GetSnapshotAsync(GroupRests));
            var all = RestSchedule.Resolve((await tx.GetSnapshotAsync(PassesOf(userId))).Documents.Select(Mapping.ToPass), groupRests);
            var pass = all.FirstOrDefault(p => p.Id == passId) ?? throw new RuleViolationException("휴독권을 찾을 수 없어요.");
            var changed = change(pass, all, groupRests);
            tx.Set(Passes.Document(passId), Mapping.From(changed));
            var record = Mapping.From(changed);
            (record["pass_id"], record["changed_by"], record["changed_at"]) = (passId, by ?? userId, FieldValue.ServerTimestamp);
            tx.Create(PassEvents.Document(), record);
            return changed;
        }, cancellationToken: ct);

    public async Task<IReadOnlySet<CertWeek>> ListGroupRestWeeksAsync(CancellationToken ct = default) =>
        ToWeeks(await GroupRests.GetSnapshotAsync(ct));

    private static HashSet<CertWeek> ToWeeks(QuerySnapshot groupRests) => [.. groupRests.Documents.Select(d => CertWeek.Parse(d.Id))];

    public async Task AddGroupRestWeekAsync(CertWeek week, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        if (await FindSettlementAsync(week, ct) is not null)
        {
            throw new RuleViolationException("이미 정산한 주차는 전체 휴독으로 지정할 수 없어요.");
        }

        await GroupRests.Document(week.ToString()).SetAsync(new Dictionary<string, object> { ["by"] = by, ["at"] = now }, cancellationToken: ct);
    }

    public async Task RemoveGroupRestWeekAsync(CertWeek week, CancellationToken ct = default)
    {
        if (await FindSettlementAsync(week, ct) is not null) throw new RuleViolationException("이미 정산한 주차는 바꿀 수 없어요.");
        await GroupRests.Document(week.ToString()).DeleteAsync(cancellationToken: ct);
    }

    private Query EntriesOf(string userId) => Entries.WhereEqualTo("user_id", userId);

    private Query PassesOf(string userId) => Passes.WhereEqualTo("user_id", userId);

    private async Task<MemberLedger> ReadLedgerAsync(Transaction tx, string userId) =>
        BuildLedger(userId, await tx.GetSnapshotAsync(EntriesOf(userId)), await tx.GetSnapshotAsync(Claims.Document(userId)), await tx.GetSnapshotAsync(BankState));

    private static MemberLedger BuildLedger(string userId, QuerySnapshot entries, DocumentSnapshot claim, DocumentSnapshot state) =>
        MemberLedger.Build(userId, entries.Documents.Select(Mapping.ToEntry), claim.Exists ? claim.GetValue<List<string>>("charge_ids") : null, Mapping.ToStart(state));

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

/// <summary>A Telegram account as it appears in the group.</summary>
public sealed record GroupPerson(string UserId, string? FirstName, string? LastName, string? Username)
{
    public string Name => string.Join(" ", new[] { FirstName, LastName }.Where(n => !string.IsNullOrWhiteSpace(n))) is { Length: > 0 } name
        ? name : Username ?? $"user_{UserId}";
}

/// <summary>A photo as Telegram delivered it.</summary>
public sealed record PostedPhoto(GroupPerson From, long MessageId, string? AlbumId, string FileId, string Caption, DateTimeOffset At);
