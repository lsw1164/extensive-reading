namespace ExtensiveReading.Web;

/// <summary>Tells the group what just happened. The change is already saved, so a failure here is logged and not shown as an error.</summary>
public sealed class GroupNotices(TelegramClient telegram, ILogger<GroupNotices> log)
{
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
