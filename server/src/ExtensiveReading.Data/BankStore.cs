using ExtensiveReading.Core;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace ExtensiveReading.Data;

public sealed record BankMatch(string UserId, string Name, long Amount);

/// <summary>Bank transactions (bank_transactions, bank_state) and how they become fine payments. For operators only: it holds real names.</summary>
public sealed class BankStore(FirestoreDb db, ClubStore club)
{
    private const string BankUser = "bank";
    private const int BatchSize = 400;

    private CollectionReference Transactions => db.Collection(DbPaths.BankTransactions);
    private DocumentReference StateDoc => db.Document(DbPaths.BankState);

    public async Task<BankState?> GetStateAsync(CancellationToken ct = default) => ToState(await StateDoc.GetSnapshotAsync(ct));

    /// <summary>Sets the first day whose deposits count. It can move earlier later on, but not later: those deposits may already be booked.</summary>
    public async Task SetStartAsync(DateOnly start, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        var previous = await db.RunTransactionAsync(async tx =>
        {
            var state = ToState(await tx.GetSnapshotAsync(StateDoc));
            if (state is not null && start > state.Start) throw new RuleViolationException("시작일은 더 이른 날로만 바꿀 수 있어요.");
            tx.Set(StateDoc, new Dictionary<string, object> { ["start"] = start.ToString("yyyy-MM-dd"), ["start_by"] = by, ["start_at"] = now }, SetOptions.MergeAll);
            return state;
        }, cancellationToken: ct);
        if (previous is null) return;

        var earlier = (await ListAsync(BankStatus.BeforeStart, ct)).Where(t => t.At >= StartOf(start));
        foreach (var chunk in earlier.Chunk(BatchSize))
        {
            var batch = db.StartBatch();
            foreach (var t in chunk) batch.Update(Transactions.Document(t.Id), "status", nameof(BankStatus.Review));
            await batch.CommitAsync(ct);
        }
    }

    /// <summary>Saves the transactions not seen before and returns how many. Call <see cref="MatchAsync"/> next; it also picks up what an interrupted upload left.</summary>
    public async Task<int> ImportAsync(BankStatement statement, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        var state = await GetStateAsync(ct) ?? throw new RuleViolationException("시작일을 먼저 정해 주세요.");
        if (state.Account is not null && state.Account != statement.Account) throw new RuleViolationException("지난번과 다른 계좌의 거래내역이에요.");
        var needed = state.Through is { } through ? CertCalendar.ToKst(through).Date : state.Start.ToDateTime(TimeOnly.MinValue);
        if (statement.From.ToDateTime(TimeOnly.MinValue) > needed)
        {
            throw new RuleViolationException($"중간에 빠지는 기간이 생겨요. 조회기간을 {needed:yyyy.MM.dd} 또는 그 전부터로 해서 다시 내려받아 주세요.");
        }

        var rows = statement.Rows.DistinctBy(r => r.Id).ToList();
        var known = rows.Count == 0 ? [] : (await db.GetAllSnapshotsAsync(rows.Select(r => Transactions.Document(r.Id)), ct)).Where(d => d.Exists).Select(d => d.Id).ToHashSet();
        var fresh = rows.Where(r => !known.Contains(r.Id)).ToList();
        try
        {
            foreach (var chunk in fresh.Chunk(BatchSize))
            {
                var batch = db.StartBatch();
                foreach (var r in chunk) batch.Create(Transactions.Document(r.Id), New(r, state.Start, by, now));
                await batch.CommitAsync(ct);
            }
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists)
        {
            throw new RuleViolationException("다른 운영자가 같은 거래내역을 올리고 있어요. 잠시 뒤 다시 올려 주세요.");
        }

        await db.RunTransactionAsync(async tx =>
        {
            var latest = ToState(await tx.GetSnapshotAsync(StateDoc))?.Through;
            var changes = new Dictionary<string, object?> { ["account"] = statement.Account };
            if (latest is null || statement.Through > latest) changes["through"] = statement.Through;
            tx.Set(StateDoc, changes, SetOptions.MergeAll);
        }, cancellationToken: ct);
        return fresh.Count;
    }

    /// <summary>Books every waiting deposit whose sender and amount are clear. Returns only new payments, not ones an operator had already confirmed.</summary>
    /// <param name="operatorIds">Operators named in the settings, besides those saved in the database.</param>
    public async Task<IReadOnlyList<BankMatch>> MatchAsync(IEnumerable<string> operatorIds, DateTimeOffset now, CancellationToken ct = default)
    {
        var waiting = (await ListAsync(BankStatus.Review, ct)).Where(t => !t.Hold).OrderBy(t => t.At).ToList();
        if (waiting.Count == 0) return [];
        var accounts = await club.ListAccountsAsync(ct);
        var operators = (await db.Collection(DbPaths.Operators).GetSnapshotAsync(ct)).Documents.Select(d => d.Id).Concat(operatorIds).ToHashSet();

        var matches = new List<BankMatch>();
        foreach (var t in waiting)
        {
            var owners = PayerName.FindOwners(t.Payer, accounts);
            var problem = owners.Count switch
            {
                0 => "등록된 이름이 없어요.",
                > 1 => "같은 이름으로 등록된 멤버가 여러 명이에요.",
                _ => operators.Contains(owners[0].Id) ? "운영자가 보낸 돈이에요. 벌금인지 확인해 주세요." : null
            };
            if (problem is null)
            {
                if (await BookAsync(t.Id, owners[0].Id, BankUser, now, automatic: true, ct)) matches.Add(new BankMatch(owners[0].Id, owners[0].Name, t.Amount));
            }
            else if (problem != t.Reason)
            {
                await SetReasonAsync(t.Id, problem, ct);
            }
        }

        return matches;
    }

    /// <summary>An operator says whose fine payment this is. Returns null when it was already confirmed by hand and is only linked to that record.</summary>
    public async Task<BankMatch?> AssignAsync(string id, MemberAccount member, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        var booked = await BookAsync(id, member.Id, by, now, automatic: false, ct);
        return booked ? new BankMatch(member.Id, member.Name, (await FindAsync(id, ct)).Amount) : null;
    }

    public Task MarkNotFineAsync(string id, string reason, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new RuleViolationException("사유를 적어 주세요.");
        return db.RunTransactionAsync(async tx =>
        {
            var t = Read(await tx.GetSnapshotAsync(Transactions.Document(id)));
            if (t.Status != BankStatus.Review) throw new RuleViolationException("이미 처리한 입금이에요.");
            Update(tx, t with { Status = BankStatus.NotFine, Reason = reason.Trim() }, by, now);
        }, cancellationToken: ct);
    }

    /// <summary>Puts a handled deposit back on the waiting list and cancels the payment it made.</summary>
    public Task UndoAsync(string id, string by, DateTimeOffset now, CancellationToken ct = default) =>
        db.RunTransactionAsync(async tx =>
        {
            var t = Read(await tx.GetSnapshotAsync(Transactions.Document(id)));
            if (t.Status is not (BankStatus.Matched or BankStatus.NotFine)) throw new RuleViolationException("되돌릴 수 없는 거래예요.");
            // A payment confirmed by hand stands on its own and is only unlinked.
            if (t.EntryId is { } entryId && !entryId.StartsWith(BankRules.ManualPrefix, StringComparison.Ordinal)) await club.VoidAsync(tx, entryId, by, now);
            Update(tx, t with { Status = BankStatus.Review, UserId = null, EntryId = null, Hold = true, Reason = "운영자가 되돌린 입금이에요." }, by, now);
        }, cancellationToken: ct);

    public async Task<IReadOnlyList<BankTransaction>> ListAsync(BankStatus status, CancellationToken ct = default) =>
        [.. (await Transactions.WhereEqualTo("status", status.ToString()).GetSnapshotAsync(ct)).Documents.Select(Read)];

    /// <summary>Deposits already handled, newest first.</summary>
    public async Task<IReadOnlyList<BankTransaction>> ListHandledAsync(DateTimeOffset since, CancellationToken ct = default) =>
        [.. (await Transactions.WhereGreaterThanOrEqualTo("at", since).GetSnapshotAsync(ct)).Documents.Select(Read)
            .Where(t => t.Status is BankStatus.Matched or BankStatus.NotFine).OrderByDescending(t => t.At)];

    /// <summary>True when a new payment was written.</summary>
    private Task<bool> BookAsync(string id, string userId, string by, DateTimeOffset now, bool automatic, CancellationToken ct) =>
        db.RunTransactionAsync(async tx =>
        {
            var t = Read(await tx.GetSnapshotAsync(Transactions.Document(id)));
            if (t.Status != BankStatus.Review || (automatic && t.Hold))
            {
                return automatic ? false : throw new RuleViolationException("이미 처리한 입금이에요.");
            }

            var (entries, ledger) = await club.ReadEntriesAsync(tx, userId);
            var linked = (await tx.GetSnapshotAsync(Transactions.WhereEqualTo("user_id", userId))).Documents.Select(Read)
                .Select(x => x.EntryId).OfType<string>().ToHashSet();
            var manual = BankRules.ManualPayments(t, entries, linked);
            if (manual.FirstOrDefault(e => e.Amount == t.Amount) is { } same)
            {
                Update(tx, t with { Status = BankStatus.Matched, UserId = userId, EntryId = same.Id, Reason = null }, by, now);
                return false;
            }

            if (automatic && BankRules.Problem(t, entries, ledger, manual.Count > 0) is { } problem)
            {
                if (problem != t.Reason) tx.Update(Transactions.Document(id), "reason", problem);
                return false;
            }

            // The member's report is left alone: a later deposit may cover the rest.
            var entryId = $"bank_{id}_{t.Attempts + 1}";
            club.Add(tx, LedgerEntry.Payment(entryId, userId, t.Amount, by, now, $"통장 입금 {CertCalendar.ToKst(t.At):M/d HH:mm}"));
            Update(tx, t with { Status = BankStatus.Matched, UserId = userId, EntryId = entryId, Reason = null, Attempts = t.Attempts + 1 }, by, now);
            return true;
        }, cancellationToken: ct);

    private Task SetReasonAsync(string id, string reason, CancellationToken ct) =>
        db.RunTransactionAsync(async tx =>
        {
            var t = Read(await tx.GetSnapshotAsync(Transactions.Document(id)));
            if (t.Status == BankStatus.Review && !t.Hold) tx.Update(Transactions.Document(id), "reason", reason);
        }, cancellationToken: ct);

    private async Task<BankTransaction> FindAsync(string id, CancellationToken ct) => Read(await Transactions.Document(id).GetSnapshotAsync(ct));

    private void Update(Transaction tx, BankTransaction t, string by, DateTimeOffset now) =>
        tx.Update(Transactions.Document(t.Id), new Dictionary<string, object?>
        {
            ["status"] = t.Status.ToString(), ["user_id"] = t.UserId, ["entry_id"] = t.EntryId, ["reason"] = t.Reason,
            ["hold"] = t.Hold, ["attempts"] = t.Attempts, ["by"] = by, ["changed_at"] = now
        });

    private static Dictionary<string, object?> New(BankRow r, DateOnly start, string by, DateTimeOffset now)
    {
        var status = r.Amount <= 0 ? BankStatus.Withdrawal : r.IsInterest ? BankStatus.NotFine : r.At < StartOf(start) ? BankStatus.BeforeStart : BankStatus.Review;
        return new()
        {
            ["at"] = r.At, ["amount"] = r.Amount, ["balance"] = r.Balance, ["type"] = r.Type, ["payer"] = r.Payer, ["status"] = status.ToString(),
            ["user_id"] = null, ["entry_id"] = null, ["reason"] = status == BankStatus.NotFine ? "이자" : null, ["hold"] = false, ["attempts"] = 0,
            ["by"] = by, ["changed_at"] = now
        };
    }

    private static BankTransaction Read(DocumentSnapshot d) => !d.Exists ? throw new RuleViolationException("거래를 찾을 수 없어요.") : new(
        d.Id, d.GetValue<DateTimeOffset>("at"), d.GetValue<long>("amount"), d.GetValue<string>("payer"), Enum.Parse<BankStatus>(d.GetValue<string>("status")),
        d.GetValue<string?>("user_id"), d.GetValue<string?>("entry_id"), d.GetValue<string?>("reason"), d.GetValue<bool>("hold"), d.GetValue<int>("attempts"));

    private static BankState? ToState(DocumentSnapshot d) => !d.Exists ? null : new(
        DateOnly.ParseExact(d.GetValue<string>("start"), "yyyy-MM-dd"),
        d.TryGetValue<string?>("account", out var account) ? account : null, d.TryGetValue<DateTimeOffset?>("through", out var through) ? through : null);

    private static DateTimeOffset StartOf(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(9)).ToUniversalTime();
}
