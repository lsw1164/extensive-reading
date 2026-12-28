using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExtensiveReading.Web;

public sealed record InlineButton(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("callback_data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CallbackData = null,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null);

/// <summary>The bot token is part of the address, so requests are never logged with their URL.</summary>
public sealed class TelegramClient(HttpClient http, AppSettings settings)
{
    /// <param name="buttons">One per row, so long labels are not cut off on phones.</param>
    public async Task SendToGroupAsync(string text, IReadOnlyList<InlineButton>? buttons, CancellationToken ct)
    {
        object Body(string chatId) => buttons is null
            ? new { chat_id = chatId, text }
            : new { chat_id = chatId, text, reply_markup = new { inline_keyboard = buttons.Select(b => new[] { b }) } };

        var reply = await CallAsync("sendMessage", Body(settings.GroupChatId), ct);
        if (!reply.Ok && reply.Parameters?.MigrateToChatId is { } newId)
        {
            reply = await CallAsync("sendMessage", Body(newId.ToString()), ct);
        }

        reply.ThrowIfFailed("sendMessage");
    }

    /// <summary>Shows a popup only to the person who pressed the button. Telegram allows 200 characters.</summary>
    public async Task AnswerButtonAsync(string callbackId, string text, CancellationToken ct) =>
        (await CallAsync("answerCallbackQuery", new { callback_query_id = callbackId, text, show_alert = true }, ct))
            .ThrowIfFailed("answerCallbackQuery");

    private async Task<Reply> CallAsync(string method, object body, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"https://api.telegram.org/bot{settings.BotToken}/{method}", body, ct);
        try
        {
            return await response.Content.ReadFromJsonAsync<Reply>(ct) ?? new Reply(false, "empty reply", null);
        }
        catch (JsonException)
        {
            return new Reply(false, $"HTTP {(int)response.StatusCode}", null);
        }
    }

    private sealed record Reply(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("parameters")] ReplyParameters? Parameters)
    {
        public void ThrowIfFailed(string method)
        {
            if (!Ok) throw new HttpRequestException($"Telegram {method} failed: {Description}");
        }
    }

    private sealed record ReplyParameters([property: JsonPropertyName("migrate_to_chat_id")] long? MigrateToChatId);
}
