using ExtensiveReading.Core;
using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

public sealed class WeeklySettlementJob(
    ClubStore store, BankStore bank, TelegramClient telegram, ClubRules rules, AppSettings settings, TimeProvider clock, ILogger<WeeklySettlementJob> log)
{
    /// <summary>
    /// Settles the week and posts it. A repeat run changes nothing once the message is out, but posts it if an earlier run failed to.
    /// </summary>
    public async Task<(CertWeek Week, bool Posted)> RunAsync(CertWeek? requested, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var week = requested ?? CertWeek.At(now).AddWeeks(-1);
        var settlement = await store.SettleAsync(week, now, ct);
        if (settlement.PostedAt is not null) return (week, false);

        // Saved, so that moving the start earlier later on finds it, but not announced: these fines are not counted.
        var state = await bank.GetStateAsync(ct);
        if (week.Monday < state?.Start) return (week, false);

        var ledgers = await Task.WhenAll(settlement.Results.Select(r => store.GetLedgerAsync(r.UserId, ct)));
        var messages = SettlementMessage.Build(
            settlement, ledgers.ToDictionary(l => l.UserId), await store.ListAllPassesAsync(ct), rules, state?.Through);

        InlineButton[]? buttons = settings.DashboardUrl is { } url ? [new("내 벌금 확인 및 납부 알리기", url)] : null;

        for (var i = 0; i < messages.Count; i++)
        {
            await telegram.SendToGroupAsync(messages[i], i == messages.Count - 1 ? buttons : null, ct);
        }

        await store.MarkSettlementPostedAsync(week, clock.GetUtcNow(), CancellationToken.None);
        log.LogInformation("Posted settlement for {Week} with {Count} members", week, settlement.Results.Count);
        return (week, true);
    }
}
