using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ExtensiveReading.Core;

/// <param name="Amount">Negative for money going out.</param>
/// <param name="Payer">What the bank shows for the other side, usually the sender's real name.</param>
public sealed record BankRow(DateTimeOffset At, long Amount, long Balance, string Type, string Payer)
{
    /// <summary>The same for a transaction in every export, so uploading overlapping periods is safe.</summary>
    public string Id { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"{At.ToUnixTimeSeconds()}|{Amount}|{Balance}"))))[..24];

    public bool IsInterest => Type == "예금이자";
}

/// <summary>A KakaoBank transaction export saved as CSV.</summary>
/// <param name="Account">The account number as printed, partly masked.</param>
/// <param name="From">First day the export covers.</param>
/// <param name="Through">Everything up to this moment is in the export.</param>
public sealed partial record BankStatement(string? Account, DateOnly From, DateTimeOffset Through, IReadOnlyList<BankRow> Rows)
{
    private const string AtColumn = "거래일시", AmountColumn = "거래금액", BalanceColumn = "거래 후 잔액", TypeColumn = "거래구분", PayerColumn = "내용";

    public static BankStatement Parse(string csv)
    {
        var lines = ReadCsv(csv);
        var header = lines.FindIndex(l => l.Contains(AtColumn));
        if (header < 0) throw new RuleViolationException("카카오뱅크 거래내역 CSV가 아니에요. '거래일시' 열을 찾을 수 없어요.");
        var columns = lines[header];
        int Column(string name) => columns.IndexOf(name) is >= 0 and var i ? i : throw new RuleViolationException($"거래내역에 '{name}' 열이 없어요.");
        var (at, amount, balance, type, payer) = (Column(AtColumn), Column(AmountColumn), Column(BalanceColumn), Column(TypeColumn), Column(PayerColumn));

        var rows = new List<BankRow>();
        foreach (var line in lines.Skip(header + 1).Where(l => l.Any(c => c.Length > 0)))
        {
            // A row that cannot be read stops the upload: skipping it could lose someone's payment.
            if (line.Count <= new[] { at, amount, balance, type, payer }.Max()
                || Time(line[at]) is not { } time || Won(line[amount]) is not { } won || Won(line[balance]) is not { } left)
            {
                throw new RuleViolationException($"거래내역 {rows.Count + 1}번째 줄을 읽을 수 없어요. 파일을 고치지 말고 그대로 내보내 주세요.");
            }

            rows.Add(new BankRow(time, won, left, line[type], line[payer]));
        }

        string? Label(string name) => lines.Take(header).Select(l => l.IndexOf(name) is >= 0 and var i ? l.Skip(i + 1).FirstOrDefault(c => c.Length > 0) : null).FirstOrDefault(v => v is not null);
        var period = Period().Match(Label("조회기간") ?? "");
        if (!period.Success || Time(Label("요청일시") ?? "") is not { } asked) throw new RuleViolationException("거래내역에서 조회기간과 요청일시를 찾을 수 없어요.");
        var end = Kst(Day(period.Groups[2].Value).AddDays(1).ToDateTime(TimeOnly.MinValue));
        return new BankStatement(Label("계좌번호"), Day(period.Groups[1].Value), asked < end ? asked : end, rows);
    }

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy.MM.dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Time(string text) =>
        DateTime.TryParseExact(text, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? Kst(t) : null;

    private static DateTimeOffset Kst(DateTime t) => new DateTimeOffset(t, TimeSpan.FromHours(9)).ToUniversalTime();

    private static long? Won(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var won) ? won : null;

    private static List<List<string>> ReadCsv(string text)
    {
        var (lines, line, cell, quoted) = (new List<List<string>>(), new List<string>(), new StringBuilder(), false);
        void EndCell() { line.Add(cell.ToString().Trim()); cell.Clear(); }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') EndCell();
            else if (c == '\n') { EndCell(); lines.Add(line); line = []; }
            else if (c != '\r') cell.Append(c);
        }

        EndCell();
        lines.Add(line);
        return lines;
    }

    [GeneratedRegex(@"(\d{4}\.\d{2}\.\d{2})\s*[-~]\s*(\d{4}\.\d{2}\.\d{2})")]
    private static partial Regex Period();
}

public static partial class PayerName
{
    /// <summary>Everyone the money could be from. People add a note such as "김하늘(2주)", which is ignored; any other addition is not.</summary>
    public static IReadOnlyList<MemberAccount> FindOwners(string payer, IEnumerable<MemberAccount> accounts)
    {
        var exact = Clean(payer);
        var plain = Clean(WeeksNote().Replace(payer.Normalize(), ""));
        return [.. accounts.Where(a => a.PayerNames.Append(a.RealName ?? "").Select(Clean).Any(n => n.Length > 0 && (n == exact || n == plain)))];
    }

    private static string Clean(string name) => string.Concat(name.Normalize().Where(c => !char.IsWhiteSpace(c)));

    // The bank cuts long names, so the closing bracket can be missing.
    [GeneratedRegex(@"\s*\([^()]*\d[^()]*주[^()]*\)?\s*$")]
    private static partial Regex WeeksNote();
}

public enum BankStatus { Withdrawal, BeforeStart, Review, Matched, NotFine }

/// <param name="Reason">Why it waits for an operator, or why it is not a fine.</param>
/// <param name="Hold">An operator undid it, so it is never matched automatically again.</param>
public sealed record BankTransaction(
    string Id, DateTimeOffset At, long Amount, string Payer, BankStatus Status, string? UserId, string? EntryId, string? Reason, bool Hold, int Attempts);

/// <param name="Start">The calculation starts on this Monday: earlier fines, waivers and deposits are kept but not counted.</param>
public sealed record BankState(DateOnly Start, string? Account, DateTimeOffset? Through);

public static class BankRules
{
    /// <summary>How long after a deposit an operator may have confirmed it by hand.</summary>
    private static readonly TimeSpan ManualWindow = TimeSpan.FromDays(14);

    public const string ManualPrefix = "manual_";

    /// <summary>A payment an operator already confirmed by hand for this deposit, so that the same money is not counted twice.</summary>
    /// <param name="linked">Entries that already belong to another deposit.</param>
    public static IReadOnlyList<LedgerEntry> ManualPayments(BankTransaction deposit, IEnumerable<LedgerEntry> entries, IReadOnlySet<string> linked) =>
        [.. entries.Where(e => e.Kind == EntryKind.Payment && e.VoidedAt is null && e.Id.StartsWith(ManualPrefix, StringComparison.Ordinal)
            && !linked.Contains(e.Id) && e.At >= deposit.At && e.At <= deposit.At + ManualWindow).OrderBy(e => e.At)];

    /// <summary>Why this member's deposit must not be booked automatically, or null when it can be.</summary>
    public static string? Problem(BankTransaction deposit, IReadOnlyList<LedgerEntry> entries, MemberLedger ledger, bool hasOtherManual) =>
        hasOtherManual ? "운영자가 확인한 납부와 금액이 달라요. 같은 돈인지 확인해 주세요."
        : entries.Any(e => e.Kind == EntryKind.OpeningBalance && e.VoidedAt is null && deposit.At < e.At) ? "시작 미납액을 등록하기 전에 들어온 돈이에요."
        : deposit.Amount > ledger.Outstanding ? "남은 벌금보다 많은 금액이에요."
        : null;
}
