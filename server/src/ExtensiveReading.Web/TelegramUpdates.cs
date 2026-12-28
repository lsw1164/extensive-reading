using System.Text.Json.Serialization;
using ExtensiveReading.Core;
using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

public sealed record TelegramUpdate(
    [property: JsonPropertyName("callback_query")] CallbackQuery? CallbackQuery,
    [property: JsonPropertyName("message")] PhotoMessage? Message = null);

/// <summary>Any new message. Only those with a photo matter.</summary>
public sealed record PhotoMessage(
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("date")] long Date,
    [property: JsonPropertyName("chat")] TelegramChat Chat,
    [property: JsonPropertyName("from")] TelegramSender? From,
    [property: JsonPropertyName("photo")] IReadOnlyList<TelegramPhoto>? Photo,
    [property: JsonPropertyName("caption")] string? Caption,
    [property: JsonPropertyName("media_group_id")] string? AlbumId);

public sealed record TelegramSender(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("is_bot")] bool IsBot,
    [property: JsonPropertyName("first_name")] string? FirstName,
    [property: JsonPropertyName("last_name")] string? LastName,
    [property: JsonPropertyName("username")] string? Username);

public sealed record TelegramPhoto([property: JsonPropertyName("file_id")] string FileId);

public sealed record CallbackQuery(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("from")] TelegramUser From,
    [property: JsonPropertyName("data")] string? Data,
    [property: JsonPropertyName("message")] CallbackMessage? Message);

public sealed record TelegramUser([property: JsonPropertyName("id")] long Id);

public sealed record CallbackMessage([property: JsonPropertyName("chat")] TelegramChat Chat);

public sealed record TelegramChat([property: JsonPropertyName("id")] long Id);

public sealed class TelegramUpdateHandler(ClubStore store, PaymentReports reports, CertReceipts receipts, TelegramClient telegram, AppSettings settings, ILogger<TelegramUpdateHandler> log)
{
    public async Task HandleAsync(TelegramUpdate update, CancellationToken ct)
    {
        if (update.Message is { } posted)
        {
            if (InGroup(posted.Chat)) await receipts.HandleAsync(posted, ct);
            return;
        }

        if (update.CallbackQuery is not { Data: SettlementMessage.PaidCallback, Message: { } message } query) return;
        if (!InGroup(message.Chat)) return;

        var answer = await ClaimAsync(query.From.Id.ToString(), ct);
        try
        {
            await telegram.AnswerButtonAsync(query.Id, answer, ct);
        }
        catch (HttpRequestException e)
        {
            // The claim is saved and only the popup is lost. Failing here would make Telegram send the same press again and again.
            log.LogWarning("Could not answer a button press: {Status}", e.StatusCode?.ToString() ?? "refused by Telegram");
        }
    }

    private bool InGroup(TelegramChat chat) => ChatId.Variants(settings.GroupChatId).Contains(chat.Id.ToString());

    private async Task<string> ClaimAsync(string userId, CancellationToken ct)
    {
        var reported = await reports.ReportAsync(userId, ct);
        if (reported == 0)
        {
            var waiting = (await store.GetLedgerAsync(userId, ct)).AwaitingConfirmation;
            return waiting == 0 ? "낼 벌금이 없어요." : $"{SettlementMessage.Won(waiting)}은 이미 확인을 기다리고 있어요.";
        }

        return $"{SettlementMessage.Won(reported)} 납부했다고 알렸어요. 통장에서 확인되면 납부 완료로 바뀌어요.";
    }
}
