using ExtensiveReading.Core;
using ExtensiveReading.Data;
using Google.Cloud.Firestore;

namespace ExtensiveReading.Web;

/// <summary>Sample data and a sign-in without Telegram. Exists only in development and only against the emulator.</summary>
public static class DevPreview
{
    private static readonly string[] Names = ["책읽는곰", "bookworm", "Min", "해질녘", "달팽이"];

    public static bool IsOn(IHostEnvironment environment) =>
        environment.IsDevelopment() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));

    public static void Map(WebApplication app, Func<HttpContext, string, Task> signIn)
    {
        app.MapGet("/dev", async (FirestoreDb db, ClubStore store, AppSettings settings, TimeProvider clock) =>
        {
            await SeedAsync(db, store, settings.GroupChatId, clock.GetUtcNow());
            var links = string.Concat(Names.Select((n, i) => $"<li><a href=\"/dev/{i + 1}\">{n}</a></li>"));
            return Results.Content($"<!DOCTYPE html><meta charset=utf-8><title>미리보기</title><h1>누구로 볼까요?</h1><ul>{links}</ul>", "text/html");
        });
        app.MapGet("/dev/{id:int}", async (int id, HttpContext context) =>
        {
            await signIn(context, id.ToString());
            return Results.LocalRedirect("/");
        });
    }

    private static async Task SeedAsync(FirestoreDb db, ClubStore store, string chatId, DateTimeOffset now)
    {
        if ((await store.ListActiveMembersAsync()).Count > 0) return;

        var week = CertWeek.At(now);
        var today = CertCalendar.DayOf(now);
        int[][] days = [[1, 3, 5], [0, 2, 4], [1, 4], [0, 1, 3, 5], []];
        var batch = db.StartBatch();
        for (var u = 0; u < Names.Length; u++)
        {
            var id = $"{u + 1}";
            batch.Set(db.Collection(DbPaths.Users).Document(id), new { user_id = id, display_name = Names[u], chat_id = chatId, is_active = true, username = $"sample{id}" });
            for (var back = 0; back <= 6; back++)
            {
                foreach (var d in days[u].Skip((u + back) % 3 == 0 ? 1 : 0))
                {
                    var day = week.AddWeeks(-back).Monday.AddDays(d);
                    if (day > today) continue;
                    batch.Set(db.Collection(DbPaths.CertEvents).Document($"{id}-{day:yyyyMMdd}"), new { user_id = id, telegram_date = CertCalendar.StartOf(day).AddMinutes(1) });
                }
            }
        }

        await batch.CommitAsync();
        await store.GrantPassAsync("1", 2, "운영자 지급 · 출장", "dev", now);
        await store.GrantPassAsync("1", 4, "운영자 지급", "dev", now);
        var rest = await store.GrantPassAsync("5", 8, "장기 출장", "dev", now);
        var before = week.AddWeeks(-5).Start;
        await store.ChangePassAsync("5", rest.Id, (p, all, groupRests) => p.Use(week.AddWeeks(-4), all, groupRests, before));
        await store.SetNamesAsync("2", "김하늘", ["김바다"], "dev", now);
        await store.SetOpeningBalanceAsync("3", 4000, "dev", now);
        for (var back = 4; back >= 1; back--) await store.SettleAsync(week.AddWeeks(-back), now);
    }
}
