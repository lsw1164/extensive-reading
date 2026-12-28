using System.Text.Json.Serialization;
using ExtensiveReading.Core;
using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

public sealed record TelegramUpdate(
    [property: JsonPropertyName("message")] GroupMessage? Message,
    [property: JsonPropertyName("chat_member")] MembershipChange? ChatMember);

/// <summary>Sent only while the bot is an administrator of the group.</summary>
public sealed record MembershipChange(
    [property: JsonPropertyName("chat")] TelegramChat Chat,
    [property: JsonPropertyName("date")] long Date,
    [property: JsonPropertyName("new_chat_member")] TelegramMembership Now);

public sealed record TelegramMembership(
    [property: JsonPropertyName("user")] TelegramSender User,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("is_member")] bool? IsMember)
{
    public bool IsIn => Status is "creator" or "administrator" or "member" || (Status == "restricted" && IsMember == true);
}

public sealed record GroupMessage(
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("date")] long Date,
    [property: JsonPropertyName("chat")] TelegramChat Chat,
    [property: JsonPropertyName("from")] TelegramSender? From,
    [property: JsonPropertyName("photo")] IReadOnlyList<TelegramPhoto>? Photo,
    [property: JsonPropertyName("caption")] string? Caption,
    [property: JsonPropertyName("media_group_id")] string? AlbumId,
    [property: JsonPropertyName("sender_chat")] TelegramChat? SenderChat,
    [property: JsonPropertyName("new_chat_members")] IReadOnlyList<TelegramSender>? Joined,
    [property: JsonPropertyName("left_chat_member")] TelegramSender? Left);

public sealed record TelegramSender(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("is_bot")] bool IsBot,
    [property: JsonPropertyName("first_name")] string? FirstName,
    [property: JsonPropertyName("last_name")] string? LastName,
    [property: JsonPropertyName("username")] string? Username)
{
    public GroupPerson ToPerson() => new(Id.ToString(), FirstName, LastName, Username);
}

public sealed record TelegramPhoto([property: JsonPropertyName("file_id")] string FileId);

public sealed record TelegramChat([property: JsonPropertyName("id")] long Id);

public sealed class TelegramUpdateHandler(ClubStore store, CertReceipts receipts, AppSettings settings)
{
    public async Task HandleAsync(TelegramUpdate update, CancellationToken ct)
    {
        if (update.ChatMember is { } change && IsOurs(change.Chat)) await SetAsync(change.Now.User, change.Now.IsIn, change.Date, ct);
        if (update.Message is not { } message || !IsOurs(message.Chat)) return;

        // The notices Telegram puts in the chat. They arrive even when the bot is not an administrator.
        if (message.Left is { } left)
        {
            await SetAsync(left, false, message.Date, ct);
        }
        else if (message.Joined is { Count: > 0 } joined)
        {
            foreach (var person in joined) await SetAsync(person, true, message.Date, ct);
        }
        // Anonymous admins and linked channels post under an account that is nobody's.
        else if (message.From is { IsBot: false } from && message.SenderChat is null)
        {
            await store.SeeMemberAsync(from.ToPerson(), DateTimeOffset.FromUnixTimeSeconds(message.Date), ct);
            await receipts.HandleAsync(message, from.ToPerson(), ct);
        }
    }

    private bool IsOurs(TelegramChat chat) => ChatId.Variants(settings.GroupChatId).Contains(chat.Id.ToString());

    private Task SetAsync(TelegramSender person, bool isIn, long date, CancellationToken ct) =>
        person.IsBot ? Task.CompletedTask : store.SetMembershipAsync(person.ToPerson(), isIn, DateTimeOffset.FromUnixTimeSeconds(date), ct);
}
