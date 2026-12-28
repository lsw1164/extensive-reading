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
        b.UseEnvironment("Production"); // The cookie rules differ in the local preview.
        b.UseSetting("GOOGLE_CLOUD_PROJECT", "demo-" + Guid.NewGuid().ToString("N")[..12]);
        b.UseSetting("TELEGRAM_GROUP_CHAT_ID", "-100777");
        b.UseSetting("TELEGRAM_BOT_TOKEN", "test-bot");
        b.UseSetting("TELEGRAM_WEBHOOK_SECRET_TOKEN", "hook");
        b.UseSetting("JOB_TOKEN", "job");
        b.UseSetting("OPERATOR_IDS", "9");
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
        var rows = body["reply_markup"]!["inline_keyboard"]!.AsArray();
        Assert.Equal("""{"text":"벌금 납부 알리기","callback_data":"paid"}""", rows[0]![0]!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("https://t.me/test_bot/app", (string)rows[1]![0]!["url"]!);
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

        Assert.Equal("📢 멤버1 님이 벌금 6,000원을 납부했다고 알렸어요.\n통장 확인 전이에요.",
            (string)Assert.Single(telegram.Calls, c => c.Method == "sendMessage").Body["text"]!);
        var answers = telegram.Calls.Where(c => c.Method == "answerCallbackQuery").Select(c => (string)c.Body["text"]!).ToList();
        Assert.Equal(3, answers.Count);
        Assert.StartsWith("6,000원 납부했다고", answers[0]);
        Assert.Contains("이미 확인을 기다리고", answers[1]);
        Assert.Equal("낼 벌금이 없어요.", answers[2]);
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
        Assert.Equal(6000, (await Store.GetLedgerAsync("2")).Unpaid);
    }

    [EmulatorFact]
    public async Task Paid_is_saved_even_when_the_popup_cannot_be_shown()
    {
        await AddUser("1");
        await RunJob();
        telegram.Down = true;
        (await Press(1)).EnsureSuccessStatusCode();
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
    }

    [EmulatorFact]
    public async Task Only_the_newly_reported_amount_is_announced()
    {
        await AddUser("1");
        await RunJob("?week=2027-01-04");
        await Press(1);
        await RunJob();
        Assert.Equal(12000, (await Store.GetLedgerAsync("1")).Outstanding);
        telegram.Calls.Clear();

        await Press(1);

        Assert.Contains("벌금 6,000원을", (string)Assert.Single(telegram.Calls, c => c.Method == "sendMessage").Body["text"]!);
        Assert.Equal(12000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
    }

    // Dashboard

    private static readonly DateTimeOffset Now = Week.End.AddHours(5);

    private HttpClient Browser() => factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private async Task<HttpClient> SignIn(string user)
    {
        var browser = Browser();
        var reply = await browser.PostAsJsonAsync("/auth/telegram", new { initData = TelegramInitDataTests.Sign(user, Now) });
        Assert.Equal(HttpStatusCode.NoContent, reply.StatusCode);
        return browser;
    }

    private static async Task<HttpResponseMessage> Submit(HttpClient browser, string page, string action, params (string, string)[] fields)
    {
        var html = await browser.GetStringAsync(page);
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        return await browser.PostAsync(action, new FormUrlEncodedContent(
            fields.Append(("__RequestVerificationToken", token)).Select(f => KeyValuePair.Create(f.Item1, f.Item2))));
    }

    private static async Task<string> Html(HttpClient browser, string path) => WebUtility.HtmlDecode(await browser.GetStringAsync(path));

    [EmulatorFact]
    public async Task Signed_out_and_former_members_see_nothing()
    {
        await AddUser("1");
        var signedOut = await Browser().GetAsync("/");
        Assert.Equal("/open", signedOut.Headers.Location!.AbsolutePath);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().PostAsJsonAsync("/auth/telegram", new { initData = "user=1&hash=0" })).StatusCode);

        Assert.Equal("/not-member", (await (await SignIn("99")).GetAsync("/")).Headers.Location!.AbsolutePath);

        var browser = await SignIn("1");
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
        await factory.Services.GetRequiredService<FirestoreDb>().Collection("users").Document("1").UpdateAsync("is_active", false);
        Assert.Equal("/not-member", (await browser.GetAsync("/")).Headers.Location!.AbsolutePath);
    }

    [EmulatorFact]
    public async Task Own_fines_are_shown_and_other_peoples_are_not()
    {
        await AddUser("1");
        await AddUser("2");
        await RunJob();
        var browser = await SignIn("1");

        var own = await Html(browser, "/");
        Assert.Contains("낼 돈 6,000원", own);
        Assert.Contains("6,000원 미납", own);
        Assert.Contains("4주 휴독권", own);

        var other = await Html(browser, "/?who=2");
        Assert.Contains("멤버2", other);
        Assert.DoesNotContain("원", other.Replace("새벽", ""));
        Assert.DoesNotContain("휴독권", other);
        Assert.Contains("멤버2", await Html(browser, "/members"));
    }

    [EmulatorFact]
    public async Task Paid_form_works_and_needs_its_token()
    {
        await AddUser("1");
        await RunJob();
        var browser = await SignIn("1");

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("/actions/paid", new FormUrlEncodedContent([]))).StatusCode);
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Unpaid);

        telegram.Calls.Clear();
        Assert.Equal("/?done=paid", (await Submit(browser, "/paid", "/actions/paid")).Headers.Location!.ToString());
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
        Assert.Contains("멤버1 님이 벌금 6,000원을", (string)Assert.Single(telegram.Calls).Body["text"]!);
        Assert.Contains("확인 대기", await Html(browser, "/?done=paid"));
    }

    [EmulatorFact]
    public async Task Rest_can_be_requested_and_cancelled_but_only_with_ones_own_pass()
    {
        await AddUser("1");
        await AddUser("2");
        var foreign = await Store.GrantPassAsync("2", 4, "출장", "op", Now);
        var browser = await SignIn("1");
        await browser.GetAsync("/");
        const string page = "/rest/annual_2027_1";

        Assert.Equal("/?done=rest", (await Submit(browser, page, "/actions/rest", ("passId", "annual_2027_1"), ("start", "2027-01-25"))).Headers.Location!.ToString());
        Assert.Contains("사용 예정 · 1/25 ~ 2/22 새벽 2시", await Html(browser, "/"));
        Assert.Contains("휴독 예정", await Html(browser, "/"));

        Assert.Equal("/?done=rest-cancelled", (await Submit(browser, "/", "/actions/rest/cancel", ("passId", "annual_2027_1"))).Headers.Location!.ToString());
        Assert.Contains("problem", (await Submit(browser, page, "/actions/rest", ("passId", "annual_2027_1"), ("start", "2027-01-18"))).Headers.Location!.ToString());
        Assert.Contains("problem", (await Submit(browser, page, "/actions/rest", ("passId", foreign.Id), ("start", "2027-01-25"))).Headers.Location!.ToString());
        Assert.Null(Assert.Single(await Store.ListPassesAsync("2")).StartWeek);
    }

    [EmulatorFact]
    public async Task Open_page_never_points_to_another_site()
    {
        Assert.Contains("data-return=\"/members\"", await Browser().GetStringAsync("/open?ReturnUrl=%2Fmembers"));
        foreach (var bad in new[] { "https://evil.example", "//evil.example", "/\\evil.example" })
        {
            Assert.Contains("data-return=\"/\"", await Browser().GetStringAsync("/open?ReturnUrl=" + Uri.EscapeDataString(bad)));
        }
    }

    [EmulatorFact]
    public async Task Preview_sign_in_does_not_exist_in_production()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await factory.CreateClient().GetAsync("/dev/1")).StatusCode);
        var cookie = (await Browser().PostAsJsonAsync("/auth/telegram", new { initData = TelegramInitDataTests.Sign("1", Now) })).Headers.GetValues("Set-Cookie").Single();
        Assert.All(new[] { "secure", "samesite=none", "httponly", "partitioned" }, part => Assert.Contains(part, cookie, StringComparison.OrdinalIgnoreCase));
    }

    // Operators

    private List<string> Notices => [.. telegram.Calls.Where(c => c.Method == "sendMessage").Select(c => (string)c.Body["text"]!)];

    private async Task<HttpClient> Operator()
    {
        await AddUser("9");
        return await SignIn("9");
    }

    /// <summary>Sends an operator form and returns the page it leads to.</summary>
    private static async Task<string> Do(HttpClient browser, string action, string user, params (string, string)[] fields)
    {
        var reply = await Submit(browser, "/ops/member/1", "/actions/ops/" + action, [("user", user), .. fields]);
        Assert.Equal(HttpStatusCode.Redirect, reply.StatusCode);
        return await Html(browser, reply.Headers.Location!.ToString());
    }

    [EmulatorFact]
    public async Task Members_cannot_open_or_use_operator_screens()
    {
        await AddUser("1");
        await RunJob();
        var member = await SignIn("1");
        foreach (var page in new[] { "/ops", "/ops/members", "/ops/member/1", "/ops/rest" })
        {
            Assert.Equal("/not-member", (await member.GetAsync(page)).Headers.Location!.AbsolutePath);
        }

        var forbidden = await Submit(member, "/paid", "/actions/ops/waive", ("user", "1"), ("charge", "fine_2027-01-11_1"), ("reason", "x"));
        Assert.Equal("/not-member", forbidden.Headers.Location!.AbsolutePath);
        await Submit(member, "/paid", "/actions/ops/operator-add", ("user", "1"));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Unpaid);
        Assert.False(await Store.IsOperatorAsync("1"));
        Assert.DoesNotContain("/ops", await Html(member, "/"));
    }

    [EmulatorFact]
    public async Task Added_operator_gets_in_and_loses_access_when_removed()
    {
        await AddUser("1");
        var first = await Operator();
        var second = await SignIn("1");
        await Do(first, "operator-add", "1");
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/ops")).StatusCode);
        await Do(first, "operator-remove", "1");
        Assert.Equal(HttpStatusCode.Redirect, (await second.GetAsync("/ops")).StatusCode);
        Assert.Contains("설정으로 지정한 운영자", await Do(first, "operator-remove", "9"));
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/ops")).StatusCode);
    }

    [EmulatorFact]
    public async Task Confirming_part_of_a_reported_payment_announces_it_once_and_leaves_the_rest_unpaid()
    {
        await AddUser("1");
        await RunJob("?week=2027-01-04");
        await RunJob();
        await Press(1);
        var op = await Operator();
        telegram.Calls.Clear();
        var payment = ("payment", Guid.NewGuid().ToString());

        Assert.Contains("6,000원 납부를 확인했어요", await Do(op, "pay", "1", payment, ("amount", "6,000")));
        Assert.Contains("이미 처리한 납부", await Do(op, "pay", "1", payment, ("amount", "6,000")));

        Assert.Equal("✅ 멤버1 님의 벌금 6,000원 납부가 확인됐어요.", Assert.Single(Notices));
        var ledger = await Store.GetLedgerAsync("1");
        Assert.Equal((6000L, 0L), (ledger.Unpaid, ledger.AwaitingConfirmation));

        foreach (var bad in new[] { "0", "-5", "abc", "99999999999" }) await Do(op, "pay", "1", ("payment", Guid.NewGuid().ToString()), ("amount", bad));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Unpaid);
        Assert.Single(Notices);
    }

    [EmulatorFact]
    public async Task Rejected_report_waiver_and_void_change_the_ledger_quietly()
    {
        await AddUser("1");
        await RunJob();
        await Press(1);
        var op = await Operator();
        telegram.Calls.Clear();
        const string charge = "fine_2027-01-11_1";

        await Do(op, "reject", "1");
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Unpaid);

        await Do(op, "waive", "1", ("charge", charge), ("amount", "2000"), ("reason", "병원"));
        Assert.Equal(4000, (await Store.GetLedgerAsync("1")).Unpaid);
        Assert.Contains("사유를 적어", await Do(op, "waive", "1", ("charge", charge), ("amount", ""), ("reason", " ")));
        await Do(op, "waive", "1", ("charge", charge), ("amount", ""), ("reason", "병원"));
        Assert.Equal(0, (await Store.GetLedgerAsync("1")).Outstanding);

        var waivers = (await Store.ListEntriesAsync("1")).Where(e => e.Kind == EntryKind.Waiver).ToList();
        await Do(op, "void", "1", ("entry", waivers.Single(e => e.Amount == 4000).Id));
        Assert.Equal(4000, (await Store.GetLedgerAsync("1")).Unpaid);
        Assert.Empty(Notices);
    }

    [EmulatorFact]
    public async Task Real_names_and_other_peoples_fines_reach_operators_only()
    {
        await AddUser("1");
        await AddUser("2");
        await RunJob();
        var op = await Operator();
        await Do(op, "names", "1", ("real", " 김하늘 "), ("payers", "김바다, ,김바다"));
        Assert.Contains("김하늘", await Html(op, "/ops/members"));
        Assert.Equal(["김바다"], (await Store.FindAccountAsync("1"))!.PayerNames);
        Assert.Contains("6,000원 미납", await Html(op, "/?who=1"));
        Assert.DoesNotContain("href=\"/paid\"", await Html(op, "/?who=1"));
        Assert.Contains("<base href=\"/\"", await Html(op, "/ops/member/1")); // Without it, scripts and styles are missing on nested pages.

        var member = await SignIn("2");
        foreach (var page in new[] { "/?who=1", "/members", "/" }) Assert.DoesNotContain("김하늘", await Html(member, page));
    }

    [EmulatorFact]
    public async Task Mistaken_opening_balance_can_be_entered_again()
    {
        await AddUser("1");
        var op = await Operator();
        await Do(op, "opening", "1", ("amount", "40000"));
        Assert.Contains("이미 등록", await Do(op, "opening", "1", ("amount", "4000")));
        await Do(op, "void", "1", ("entry", "opening_1"));
        await Do(op, "opening", "1", ("amount", "4000"));
        Assert.Equal(4000, (await Store.GetLedgerAsync("1")).Unpaid);
    }

    [EmulatorFact]
    public async Task Operators_manage_passes_and_group_rest_weeks()
    {
        await AddUser("1");
        var op = await Operator();
        await Do(op, "grant", "1", ("weeks", "2"), ("reason", "출장"));
        var pass = Assert.Single(await Store.ListPassesAsync("1"), p => p.Reason == "출장");
        await Do(op, "pass-weeks", "1", ("pass", pass.Id), ("weeks", "8"));
        Assert.Equal(8, (await Store.ListPassesAsync("1")).Single(p => p.Id == pass.Id).Weeks);
        await Do(op, "pass-revoke", "1", ("pass", pass.Id));
        Assert.True((await Store.ListPassesAsync("1")).Single(p => p.Id == pass.Id).IsRevoked);

        await Submit(op, "/ops/rest", "/actions/ops/group-rest", ("week", "2027-01-18"));
        Assert.Contains(CertWeek.Parse("2027-01-18"), await Store.ListGroupRestWeeksAsync());
        await Submit(op, "/ops/rest", "/actions/ops/group-rest-remove", ("week", "2027-01-18"));
        await Submit(op, "/ops/rest", "/actions/ops/group-rest", ("week", "2027-01-11"));
        Assert.Empty(await Store.ListGroupRestWeeksAsync());
    }

    [EmulatorFact]
    public async Task Rest_request_and_cancellation_are_announced()
    {
        await AddUser("1");
        var browser = await SignIn("1");
        await browser.GetAsync("/");
        await Submit(browser, "/rest/annual_2027_1", "/actions/rest", ("passId", "annual_2027_1"), ("start", "2027-01-25"));
        await Submit(browser, "/", "/actions/rest/cancel", ("passId", "annual_2027_1"));
        Assert.Equal(["📚 멤버1 님이 휴독을 신청했어요.\n1/25 ~ 2/22 새벽 2시 (4주)", "📚 멤버1 님이 휴독 신청을 취소했어요."], Notices);
    }
}
