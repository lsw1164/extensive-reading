using System.Text.Json.Serialization;
using ExtensiveReading.Core;
using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

public sealed record TelegramUpdate([property: JsonPropertyName("callback_query")] CallbackQuery? CallbackQuery);

public sealed record CallbackQuery(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("from")] TelegramUser From,
    [property: JsonPropertyName("data")] string? Data,
    [property: JsonPropertyName("message")] CallbackMessage? Message);

public sealed record TelegramUser([property: JsonPropertyName("id")] long Id);

public sealed record CallbackMessage([property: JsonPropertyName("chat")] TelegramChat Chat);

public sealed record TelegramChat([property: JsonPropertyName("id")] long Id);

public sealed class TelegramUpdateHandler(ClubStore store, TelegramClient telegram, AppSettings settings, TimeProvider clock)
{
    public async Task HandleAsync(TelegramUpdate update, CancellationToken ct)
    {
        if (update.CallbackQuery is not { Data: SettlementMessage.PaidCallback, Message: { } message } query) return;
        if (!ChatId.Variants(settings.GroupChatId).Contains(message.Chat.Id.ToString())) return;

        await telegram.AnswerButtonAsync(query.Id, await ClaimAsync(query.From.Id.ToString(), ct), ct);
    }

    private async Task<string> ClaimAsync(string userId, CancellationToken ct)
    {
        var before = await store.GetLedgerAsync(userId, ct);
        if (before.Outstanding == 0) return "낼 벌금이 없어요.";
        if (before.Unpaid == 0) return $"{SettlementMessage.Won(before.Outstanding)}은 이미 확인을 기다리고 있어요.";

        var claimed = await store.ClaimPaidAsync(userId, clock.GetUtcNow(), ct);
        return $"{SettlementMessage.Won(claimed)}을 냈다고 표시했어요. 통장에서 입금이 확인되면 납부 완료로 바뀌어요.";
    }
}
