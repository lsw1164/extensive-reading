using System.Text.Json.Serialization;
using ExtensiveReading.Core;
using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

public sealed record TelegramUpdate([property: JsonPropertyName("message")] PhotoMessage? Message);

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

public sealed record TelegramChat([property: JsonPropertyName("id")] long Id);

public sealed class TelegramUpdateHandler(CertReceipts receipts, AppSettings settings)
{
    public async Task HandleAsync(TelegramUpdate update, CancellationToken ct)
    {
        if (update.Message is { } message && ChatId.Variants(settings.GroupChatId).Contains(message.Chat.Id.ToString())) await receipts.HandleAsync(message, ct);
    }
}
