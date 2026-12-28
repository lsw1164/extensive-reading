using System.Text.Json.Serialization;
using ExtensiveReading.Data;
using Google.Cloud.Firestore;

namespace ExtensiveReading.Web;

/// <summary>
/// Fetches button presses from Telegram, so the dev bot can be tried on this computer without a public address.
/// Started only by "dev.sh --telegram". Whoever presses a button becomes a sample member with a fine.
/// </summary>
public sealed class DevTelegramPolling(
    IHttpClientFactory http, IServiceScopeFactory scopes, ClubStore store, FirestoreDb db, AppSettings settings, TimeProvider clock,
    ILogger<DevTelegramPolling> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Starting at -1 skips presses made while nothing was running; Telegram no longer accepts answers to them.
        var offset = -1L;
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await FetchAsync(offset, first ? 0 : 20, ct);
                if (updates.Count > 0) offset = updates[^1].Id + 1;
                else if (first) offset = 0;
                if (first) log.LogInformation("Listening for button presses");
                else foreach (var u in updates) await HandleAsync(u, ct);
                first = false;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // The exception text is left out because it can hold the address with the bot token.
                log.LogWarning("Could not process Telegram updates: {Error}", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task<List<Update>> FetchAsync(long offset, int waitSeconds, CancellationToken ct)
    {
        using var client = http.CreateClient();
        using var response = await client.PostAsJsonAsync($"https://api.telegram.org/bot{settings.BotToken}/getUpdates",
            new { offset, timeout = waitSeconds, allowed_updates = new[] { "callback_query" } }, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Reply>(ct))!.Result;
    }

    private async Task HandleAsync(Update update, CancellationToken ct)
    {
        if (update.CallbackQuery is not { } query) return;
        var id = query.From.Id.ToString();
        if (await store.FindActiveMemberAsync(id, ct) is null)
        {
            await db.Collection(DbPaths.Users).Document(id).SetAsync(
                new { user_id = id, display_name = "시험 멤버", chat_id = settings.GroupChatId, is_active = true }, cancellationToken: ct);
            await store.SetOpeningBalanceAsync(id, 6000, "dev", clock.GetUtcNow(), ct);
        }

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TelegramUpdateHandler>().HandleAsync(new TelegramUpdate(query), ct);
        log.LogInformation("Button press handled, awaiting confirmation: {Amount}", (await store.GetLedgerAsync(id, ct)).AwaitingConfirmation);
    }

    private sealed record Reply([property: JsonPropertyName("result")] List<Update> Result);

    private sealed record Update(
        [property: JsonPropertyName("update_id")] long Id, [property: JsonPropertyName("callback_query")] CallbackQuery? CallbackQuery);
}
