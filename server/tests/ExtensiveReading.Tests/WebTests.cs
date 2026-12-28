using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ExtensiveReading.Data;
using ExtensiveReading.Core;
using ExtensiveReading.Web;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ExtensiveReading.Tests;

public sealed class WebTests : IDisposable
{
    private static readonly CertWeek Week = CertWeek.Parse("2027-01-11");

    /// <summary>Stands in for Telegram, so no test ever reaches the real one.</summary>
    private sealed class FakeTelegram : HttpMessageHandler
    {
        public List<(string Method, JsonNode Body)> Calls { get; } = [];
        public bool Down { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.RequestUri!.Segments[^1], JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!));
            return new HttpResponseMessage(Down ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = !Down }) };
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Week.End.AddHours(5);
    }

    private readonly FakeTelegram telegram = new();
    private readonly WebApplicationFactory<Program> factory;

    public WebTests() => factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("GOOGLE_CLOUD_PROJECT", "demo-" + Guid.NewGuid().ToString("N")[..12]);
        b.UseSetting("TELEGRAM_GROUP_CHAT_ID", "-100777");
        b.UseSetting("TELEGRAM_BOT_TOKEN", "test-bot");
        b.UseSetting("TELEGRAM_WEBHOOK_SECRET_TOKEN", "hook");
        b.UseSetting("JOB_TOKEN", "job");
        b.UseSetting("DASHBOARD_URL", "https://t.me/test_bot/app");
        b.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(new FixedClock());
            s.AddHttpClient<TelegramClient>().ConfigurePrimaryHttpMessageHandler(() => telegram);
        });
    });

    public void Dispose() => factory.Dispose();

    private ClubStore Store => factory.Services.GetRequiredService<ClubStore>();

    private Task AddUser(string id) => factory.Services.GetRequiredService<FirestoreDb>().Collection("users").Document(id)
        .SetAsync(new { user_id = id, display_name = "멤버" + id, chat_id = "-100777", is_active = true });

    private Task<HttpResponseMessage> Post(string path, string header, string value, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add(header, value);
        return factory.CreateClient().SendAsync(request);
    }

    private Task<HttpResponseMessage> RunJob(string query = "", string token = "job") => Post("/jobs/weekly-settlement" + query, "Authorization", "Bearer " + token);

    private Task<HttpResponseMessage> Press(long user, long chat = -100777, string secret = "hook") => Post("/telegram/webhook", "X-Telegram-Bot-Api-Secret-Token", secret,
        new { update_id = 1, callback_query = new { id = "cb", from = new { id = user }, data = "paid", message = new { chat = new { id = chat } } } });

    [EmulatorFact]
    public async Task Wrong_secrets_are_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await RunJob(token: "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Press(1, secret: "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsJsonAsync("/jobs/weekly-settlement", new { })).StatusCode);
        Assert.Empty(telegram.Calls);
    }

    [EmulatorFact]
    public async Task Posts_the_settlement_once_with_buttons()
    {
        await AddUser("1");
        (await RunJob()).EnsureSuccessStatusCode();
        (await RunJob()).EnsureSuccessStatusCode();

        var (method, body) = Assert.Single(telegram.Calls);
        Assert.Equal("sendMessage", method);
        Assert.Contains("👉 낼 돈 6,000원", (string)body["text"]!);
        var row = body["reply_markup"]!["inline_keyboard"]![0]!.AsArray();
        Assert.Equal("""{"text":"냈어요","callback_data":"paid"}""", row[0]!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("https://t.me/test_bot/app", (string)row[1]!["url"]!);
    }

    [EmulatorFact]
    public async Task Failed_post_is_sent_by_the_next_run_without_a_second_fine()
    {
        await AddUser("1");
        telegram.Down = true;
        Assert.Equal(HttpStatusCode.InternalServerError, (await RunJob()).StatusCode);
        telegram.Down = false;
        (await RunJob()).EnsureSuccessStatusCode();
        Assert.Equal(2, telegram.Calls.Count);
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Outstanding);
    }

    [EmulatorFact]
    public async Task Bad_weeks_are_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await RunJob("?week=2027-01-12")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RunJob("?week=2027-01-18")).StatusCode);
    }

    [EmulatorFact]
    public async Task Paid_button_marks_only_the_person_who_pressed_it()
    {
        await AddUser("1");
        await AddUser("2");
        await RunJob();
        telegram.Calls.Clear();

        foreach (var user in new long[] { 1, 1, 99 }) (await Press(user)).EnsureSuccessStatusCode();
        await Press(2, chat: -100888);

        Assert.All(telegram.Calls, c => Assert.Equal("answerCallbackQuery", c.Method));
        var answers = telegram.Calls.Select(c => (string)c.Body["text"]!).ToList();
        Assert.Equal(3, answers.Count);
        Assert.StartsWith("6,000원을 냈다고", answers[0]);
        Assert.Contains("이미 확인을 기다리고", answers[1]);
        Assert.Equal("낼 벌금이 없어요.", answers[2]);
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
        Assert.Equal(6000, (await Store.GetLedgerAsync("2")).Unpaid);
    }
}
