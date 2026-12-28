using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

/// <summary>Tells the group what just happened. The change is already saved, so a failure here is logged and not shown as an error.</summary>
public sealed class GroupNotices(TelegramClient telegram, ILogger<GroupNotices> log)
{
    /// <summary>One message for everything a bank statement confirmed. Uses Telegram names, never the bank's.</summary>
    public async Task SendPaymentsAsync(IReadOnlyList<BankMatch> matches, CancellationToken ct)
    {
        var people = matches.GroupBy(m => m.UserId).Select(g => (g.First().Name, Amount: g.Sum(m => m.Amount))).ToList();
        if (people.Count == 1)
        {
            await SendAsync($"✅ {people[0].Name} 님의 벌금 {SettlementMessage.Won(people[0].Amount)} 납부가 확인됐어요.", ct);
            return;
        }

        foreach (var part in people.Chunk(40)) // Keeps each message under Telegram's length limit.
        {
            await SendAsync("✅ 벌금 납부가 확인됐어요.\n\n" + string.Join("\n", part.Select(p => $"{p.Name} 님 {SettlementMessage.Won(p.Amount)}")), ct);
        }
    }

    public async Task SendAsync(string text, CancellationToken ct)
    {
        try
        {
            await telegram.SendToGroupAsync(text, null, ct);
        }
        catch (HttpRequestException e)
        {
            log.LogWarning("Could not post a notice to the group: {Status}", e.StatusCode?.ToString() ?? "refused by Telegram");
        }
    }
}
