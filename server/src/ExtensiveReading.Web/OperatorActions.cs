using System.Text;
using System.Text.RegularExpressions;
using ExtensiveReading.Core;
using ExtensiveReading.Data;
using ExtensiveReading.Web.Auth;

namespace ExtensiveReading.Web;

/// <summary>What the operator's buttons do. Each returns the message to show, or throws <see cref="RuleViolationException"/>.</summary>
public sealed class OperatorActions(ClubStore store, BankStore bank, GroupNotices notices, Viewer viewer, AppSettings settings, TimeProvider clock)
{
    /// <summary>Catches a slip of the finger; no real fine comes near it.</summary>
    private const long MaxAmount = 10_000_000;

    public async Task<string> RunAsync(string action, string userId, IFormCollection form, CancellationToken ct)
    {
        var by = viewer.Member.UserId;
        var now = clock.GetUtcNow();
        if (action is "group-rest" or "group-rest-remove")
        {
            var week = Week(form["week"].ToString());
            if (action == "group-rest-remove")
            {
                await store.RemoveGroupRestWeekAsync(week, ct);
                return $"{week.Monday:M/d} 주의 전체 휴독을 취소했어요.";
            }

            if (week < CertWeek.At(now)) throw new RuleViolationException("이미 지난 주차는 지정할 수 없어요.");
            await store.AddGroupRestWeekAsync(week, by, now, ct);
            return $"{week.Monday:M/d} 주를 전체 휴독으로 지정했어요.";
        }

        if (action is "policy" or "policy-remove")
        {
            var from = Week(form["week"].ToString());
            if (action == "policy-remove")
            {
                await store.RemoveFinePolicyAsync(from, now, ct);
                return $"{from.Monday:M/d} 주부터 적용하려던 정책을 취소했어요.";
            }

            var steps = form["steps"].ToString().Split([',', '/', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(t => long.TryParse(t, out var step) ? step : throw new RuleViolationException("금액을 3000, 2000, 1000처럼 적어 주세요.")).ToList();
            var policy = FinePolicy.Plan(from, steps, now);
            await store.SetFinePolicyAsync(policy, by, now, ct);
            return $"{from.Monday:M/d} 주부터 주 {policy.Fines.Target}회, {SettlementMessage.FineRule(policy.Fines)}으로 계산해요.";
        }

        if (action == "start")
        {
            var start = Week(form["start"].ToString()).Monday;
            await bank.SetStartAsync(start, by, now, ct);
            return $"{start:yyyy.M.d}부터 계산해요. 그 전의 벌금, 면책, 입금은 계산에서 빠져요.{await MatchAsync(now, ct)}";
        }

        if (action.StartsWith("bank-", StringComparison.Ordinal)) return await RunBankAsync(action, form, by, now, ct);

        var member = (userId.Length > 0 ? await store.FindAccountAsync(userId, ct) : null) ?? throw new RuleViolationException("멤버를 찾을 수 없어요.");
        switch (action)
        {
            case "pay":
            {
                // The id is made when the page is shown, so sending the form twice records one payment.
                if (!Guid.TryParse(form["payment"], out var payment)) throw new RuleViolationException("화면을 새로 연 뒤 다시 시도해 주세요.");
                var amount = Amount(form["amount"].ToString());
                if ((await bank.GetStateAsync(ct))?.Start is { } start && DateOnly.FromDateTime(CertCalendar.ToKst(now)) < start)
                {
                    throw new RuleViolationException($"계산 시작일({start:yyyy.M.d}) 전에 확인한 납부는 반영되지 않아요.");
                }

                if (!await store.ConfirmPaymentAsync($"manual_{payment:N}", member.Id, amount, by, now, ct)) return "이미 처리한 납부예요.";
                await notices.SendAsync($"✅ {member.Name} 님의 벌금 {SettlementMessage.Won(amount)} 납부가 확인됐어요.", ct);
                return $"{SettlementMessage.Won(amount)} 납부를 확인했어요. 그룹에도 알렸어요.";
            }
            case "reject":
                await store.RejectClaimAsync(member.Id, by, now, ct);
                return "미납으로 되돌렸어요. 그룹에는 올리지 않았어요.";
            case "waive":
            {
                var charge = form["charge"].ToString();
                var ledger = await store.GetLedgerAsync(member.Id, ct);
                var amount = form["amount"].ToString() is { Length: > 0 } part ? Amount(part)
                    : ledger.Charges.FirstOrDefault(c => c.Id == charge)?.Waivable ?? 0;
                await store.WaiveAsync(member.Id, charge, amount, form["reason"].ToString(), by, now, ct);
                return $"{SettlementMessage.Won(amount)}을 면책했어요.";
            }
            case "void":
            {
                var entry = form["entry"].ToString();
                if ((await store.ListEntriesAsync(member.Id, ct)).All(e => e.Id != entry)) throw new RuleViolationException("기록을 찾을 수 없어요.");
                await store.VoidEntryAsync(entry, by, now, ct);
                return "기록을 취소했어요.";
            }
            case "opening":
                await store.SetOpeningBalanceAsync(member.Id, Amount(form["amount"].ToString()), by, now, ct);
                return "시작 미납액을 등록했어요.";
            case "names":
            {
                var real = form["real"].ToString().Trim();
                var payers = form["payers"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
                await store.SetNamesAsync(member.Id, real.Length > 0 ? real : null, payers, by, now, ct);
                var found = await bank.MatchAsync(now, ct);
                await notices.SendPaymentsAsync(found, ct);
                return found.Count == 0 ? "이름을 저장했어요." : $"이름을 저장하고 기다리던 입금 {found.Count}건을 납부로 처리했어요. 그룹에도 알렸어요.";
            }
            case "grant":
                await store.GrantPassAsync(member.Id, Weeks(form), form["reason"].ToString(), by, now, ct: ct);
                return $"{Weeks(form)}주 휴독권을 지급했어요.";
            case "pass-weeks":
                await ChangePass((p, _, _) => p.ChangeWeeks(Weeks(form), now));
                return "휴독권 기간을 바꿨어요.";
            case "pass-revoke":
                await ChangePass((p, _, _) => p.Revoke(now));
                return "휴독권을 회수했어요.";
            case "pass-cancel":
                await ChangePass((p, _, _) => p.CancelUse(now));
                return "휴독 신청을 취소했어요.";
            case "pass-end":
                await ChangePass((p, _, _) => p.EndEarly(now));
                return "이번 주까지만 쉬고 다음 주부터 다시 인증해요.";
            case "operator-add":
                if (!member.IsActive) throw new RuleViolationException("그룹에 있는 멤버만 운영자로 지정할 수 있어요.");
                await store.AddOperatorAsync(member.Id, by, now, ct);
                return "운영자로 지정했어요.";
            case "operator-remove":
                if (settings.OperatorIds.Contains(member.Id)) throw new RuleViolationException("설정으로 지정한 운영자는 화면에서 해제할 수 없어요.");
                await store.RemoveOperatorAsync(member.Id, ct);
                return "운영자를 해제했어요.";
            default:
                throw new RuleViolationException("처리할 수 없는 요청이에요.");
        }

        Task ChangePass(Func<RestPass, IReadOnlyList<RestPass>, IReadOnlySet<CertWeek>, RestPass> change) => store.ChangePassAsync(member.Id, form["pass"].ToString(), change, ct, by);
    }

    private async Task<string> RunBankAsync(string action, IFormCollection form, string by, DateTimeOffset now, CancellationToken ct)
    {
        var deposit = form["deposit"].ToString();
        if (action != "bank-upload" && !Regex.IsMatch(deposit, "^[0-9a-f]{24}$")) throw new RuleViolationException("거래를 찾을 수 없어요.");
        switch (action)
        {
            case "bank-upload":
            {
                var added = await bank.ImportAsync(BankStatement.Parse(await ReadAsync(form.Files.GetFile("file"), ct)), by, now, ct);
                return $"새 거래 {added}건을 저장했어요.{await MatchAsync(now, ct)}";
            }
            case "bank-assign":
            {
                var member = await FindMemberAsync(form["payer"].ToString()) ?? throw new RuleViolationException("멤버를 골라 주세요.");
                if (await bank.AssignAsync(deposit, member, by, now, ct) is not { } match) return "이미 확인한 납부와 연결했어요.";
                await notices.SendPaymentsAsync([match], ct);
                return $"{member.Name} 님의 납부로 처리했어요. 그룹에도 알렸어요.";
            }
            case "bank-notfine":
                await bank.MarkNotFineAsync(deposit, form["reason"].ToString(), by, now, ct);
                return "벌금이 아닌 입금으로 처리했어요.";
            case "bank-undo":
                await bank.UndoAsync(deposit, by, now, ct);
                return "확인할 입금으로 되돌렸어요. 그룹에는 올리지 않았어요.";
            default:
                throw new RuleViolationException("처리할 수 없는 요청이에요.");
        }

        async Task<MemberAccount?> FindMemberAsync(string id) => id.Length > 0 ? await store.FindAccountAsync(id, ct) : null;
    }

    private async Task<string> MatchAsync(DateTimeOffset now, CancellationToken ct)
    {
        var found = await bank.MatchAsync(now, ct);
        await notices.SendPaymentsAsync(found, ct);
        return found.Count == 0 ? "" : $" {found.Count}건을 벌금 납부로 처리하고 그룹에 알렸어요.";
    }

    private static async Task<string> ReadAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0) throw new RuleViolationException("파일을 골라 주세요.");
        if (file.Length > 5_000_000) throw new RuleViolationException("파일이 너무 커요.");
        try
        {
            using var reader = new StreamReader(file.OpenReadStream(), new UTF8Encoding(false, throwOnInvalidBytes: true));
            return await reader.ReadToEndAsync(ct);
        }
        catch (DecoderFallbackException)
        {
            throw new RuleViolationException("CSV 파일을 읽을 수 없어요. 엑셀 파일이 아니라 CSV(UTF-8)로 내보냈는지 확인해 주세요.");
        }
    }

    private static long Amount(string text) =>
        long.TryParse(text.Replace(",", "").Trim(), out var amount) && amount is > 0 and <= MaxAmount
            ? amount : throw new RuleViolationException("금액을 숫자로 적어 주세요.");

    private static int Weeks(IFormCollection form) =>
        int.TryParse(form["weeks"], out var weeks) ? weeks : throw new RuleViolationException("기간을 골라 주세요.");

    private static CertWeek Week(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", out var monday) && monday.DayOfWeek == DayOfWeek.Monday
            ? new CertWeek(monday) : throw new RuleViolationException("주차를 골라 주세요.");
}
