namespace ExtensiveReading.Web;

/// <summary>Read from environment variables. The app refuses to start when a required one is missing.</summary>
public sealed record AppSettings(
    string ProjectId, string GroupChatId, string BotToken, string WebhookSecret, string JobToken, string? DashboardUrl)
{
    public static AppSettings From(IConfiguration config)
    {
        string Required(string name) =>
            config[name] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Missing required setting: {name}");

        return new AppSettings(
            Required("GOOGLE_CLOUD_PROJECT"),
            Required("TELEGRAM_GROUP_CHAT_ID"),
            Required("TELEGRAM_BOT_TOKEN"),
            Required("TELEGRAM_WEBHOOK_SECRET_TOKEN"),
            Required("JOB_TOKEN"),
            config["DASHBOARD_URL"] is { Length: > 0 } url ? url : null);
    }
}
