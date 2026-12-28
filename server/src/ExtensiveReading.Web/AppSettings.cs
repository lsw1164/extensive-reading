namespace ExtensiveReading.Web;

/// <summary>Read from the configuration: environment variables on Cloud Run, appsettings.Development.json and user-secrets on this computer. The app refuses to start when a required one is missing.</summary>
public sealed record AppSettings(
    string ProjectId, string GroupChatId, string BotToken, string WebhookSecret, string JobToken, string? DashboardUrl)
{
    /// <summary>Operators who cannot be removed on screen. The first one has to come from here.</summary>
    public IReadOnlySet<string> OperatorIds { get; init; } = new HashSet<string>();

    /// <summary>Client Secret from BotFather. Without it, only the Mini App can sign in.</summary>
    public string? LoginSecret { get; init; }

    /// <summary>Asks Telegram before each settlement who is still in the group. Off in dev, whose sample members are not in its group.</summary>
    public bool ChecksMembers { get; init; } = true;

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
            config["DASHBOARD_URL"] is { Length: > 0 } url ? url : null)
        {
            LoginSecret = config["TELEGRAM_LOGIN_SECRET"] is { Length: > 0 } secret ? secret : null,
            ChecksMembers = config["MEMBER_CHECK"] != "off",
            OperatorIds = (config["OPERATOR_IDS"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet()
        };
    }
}
