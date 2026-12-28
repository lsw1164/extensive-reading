namespace ExtensiveReading.Core;

public static class ChatId
{
    /// <summary>Telegram writes the same group with and without the -100 prefix.</summary>
    public static IReadOnlyList<string> Variants(string chatId)
    {
        var id = chatId.Trim();
        if (id.StartsWith("-100", StringComparison.Ordinal))
        {
            return [id, $"-{id[4..]}"];
        }

        return id.StartsWith('-') ? [id, $"-100{id[1..]}"] : [id];
    }
}
