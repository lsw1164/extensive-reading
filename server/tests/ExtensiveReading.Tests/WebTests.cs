using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ExtensiveReading.Data;
using ExtensiveReading.Core;
using ExtensiveReading.Web;
using ExtensiveReading.Web.Auth;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ExtensiveReading.Tests;

public sealed class WebTests : IDisposable
{
    private static readonly CertWeek Week = CertWeek.Parse("2027-01-11");

    /// <summary>Stands in for Telegram, so no test ever reaches the real one.</summary>
    private sealed class FakeTelegram : HttpMessageHandler
    {
        public List<(string Method, JsonNode Body)> Calls { get; } = [];
        public bool Down { get; set; }
        public Dictionary<long, object> Members { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            if (request.RequestUri!.Segments[^1] == "getChatMember")
            {
                var found = Members.TryGetValue((long)body["user_id"]!, out var member) && !Down;
                return new HttpResponseMessage(found ? HttpStatusCode.OK : HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { ok = found, result = member }) };
            }

            Calls.Add((request.RequestUri!.Segments[^1], body));
            return new HttpResponseMessage(Down ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = !Down }) };
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Week.End.AddHours(5);
    }

    /// <summary>Telegram's login server, with its own signing key.</summary>
    private sealed class FakeLogin : HttpMessageHandler
    {
        private readonly RsaSecurityKey key = new(RSA.Create(2048)) { KeyId = "k" };
        public Dictionary<string, object> Claims { get; } = new() { ["sub"] = "555", ["id"] = 1 };
        public string Audience { get; set; } = "test-bot";
        public bool WrongKey { get; set; }
        public string? TokenRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string url = "https://oauth.telegram.org";
            object body;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/.well-known/openid-configuration":
                    body = new { issuer = url, authorization_endpoint = url + "/auth", token_endpoint = url + "/token", jwks_uri = url + "/keys" };
                    break;
                case "/keys":
                    var p = key.Rsa.ExportParameters(false);
                    body = new { keys = new[] { new { kty = "RSA", kid = "k", alg = "RS256", n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) } } };
                    break;
                default:
                    TokenRequest = await request.Content!.ReadAsStringAsync(ct);
                    var signer = WrongKey ? new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k" } : key;
                    body = new { access_token = "a", token_type = "Bearer", id_token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                    {
                        Issuer = url, Audience = Audience, Claims = Claims, Expires = DateTime.UtcNow.AddHours(1), SigningCredentials = new(signer, "RS256")
                    }) };
                    break;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }

    private readonly FakeLogin login = new();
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
        b.UseSetting("TELEGRAM_LOGIN_SECRET", "login-secret");
        b.UseSetting("DASHBOARD_URL", "https://t.me/test_bot/app");
        b.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(new FixedClock());
            s.Configure<OpenIdConnectOptions>(TelegramLogin.Scheme, o => o.BackchannelHttpHandler = login);
            s.AddHttpClient<TelegramClient>().ConfigurePrimaryHttpMessageHandler(() => telegram);
        });
    });

    public void Dispose() => factory.Dispose();

    private ClubStore Store => factory.Services.GetRequiredService<ClubStore>();

    private Task AddUser(string id) => factory.Services.GetRequiredService<FirestoreDb>().Collection(DbPaths.Users).Document(id)
        .SetAsync(new { user_id = id, display_name = "멤버" + id, chat_id = "-100777", is_active = true });

    private Task<HttpResponseMessage> Post(string path, string header, string value, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add(header, value);
        return factory.CreateClient().SendAsync(request);
    }

    private Task<HttpResponseMessage> RunJob(string query = "", string token = "job") => Post("/jobs/weekly-settlement" + query, "Authorization", "Bearer " + token);

    /// <summary>Reports the fines as paid on the page the group button opens.</summary>
    private async Task Press(long user) =>
        Assert.Equal("/?done=paid", (await Submit(await SignIn(user.ToString()), "/", "/actions/paid")).Headers.Location!.ToString());

    [EmulatorFact]
    public async Task Wrong_secrets_are_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await RunJob(token: "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/telegram/webhook", "X-Telegram-Bot-Api-Secret-Token", "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsJsonAsync("/jobs/weekly-settlement", new { })).StatusCode);
        Assert.Empty(telegram.Calls);
    }

    [EmulatorFact]
    public async Task Posts_the_settlement_once_with_a_button()
    {
        await AddUser("1");
        (await RunJob()).EnsureSuccessStatusCode();
        (await RunJob()).EnsureSuccessStatusCode();

        var (method, body) = Assert.Single(telegram.Calls);
        Assert.Equal("sendMessage", method);
        Assert.Contains("👉 낼 돈 6,000원", (string)body["text"]!);
        var rows = body["reply_markup"]!["inline_keyboard"]!.AsArray();
        Assert.Equal("""{"text":"내 벌금 확인 및 납부 알리기","url":"https://t.me/test_bot/app"}""",
            Assert.Single(Assert.Single(rows)!.AsArray())!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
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
    public async Task Opening_the_payment_page_reports_nothing_until_confirmed()
    {
        await AddUser("1");
        await AddUser("2");
        await RunJob();
        telegram.Calls.Clear();

        var browser = await SignIn("1");
        Assert.Contains("href=\"/paid\"", await Html(browser, "/"));
        Assert.Contains("6,000원을 입금하셨나요?", await Html(browser, "/paid"));
        Assert.Empty(telegram.Calls);

        await Press(1);
        await Press(1);
        Assert.Equal("📢 멤버1 님이 벌금 6,000원을 납부했다고 알렸어요.\n통장 확인 전이에요.", Assert.Single(Notices));
        Assert.Contains("이미 알렸어요", await Html(browser, "/paid"));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
        Assert.Equal(6000, (await Store.GetLedgerAsync("2")).Unpaid);
    }

    [EmulatorFact]
    public async Task Paid_is_saved_even_when_the_group_cannot_be_told()
    {
        await AddUser("1");
        await RunJob();
        telegram.Down = true;
        await Press(1);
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
        await factory.Services.GetRequiredService<FirestoreDb>().Collection(DbPaths.Users).Document("1").UpdateAsync("is_active", false);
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
    public async Task A_rest_over_a_group_week_shows_the_same_longer_period_everywhere()
    {
        await AddUser("1");
        await Store.AddGroupRestWeekAsync(CertWeek.Parse("2027-02-01"), "op", Now);
        var browser = await SignIn("1");
        await browser.GetAsync("/");
        const string page = "/rest/annual_2027_1";
        Assert.Contains("1/25 ~ 3/1 새벽 2시 (4주 + 전체 휴독 1주)", await Html(browser, page));

        telegram.Calls.Clear();
        await Submit(browser, page, "/actions/rest", ("passId", "annual_2027_1"), ("start", "2027-01-25"));
        Assert.Equal("📚 멤버1 님이 휴독을 신청했어요.\n1/25 ~ 3/1 새벽 2시 (4주 + 전체 휴독 1주)", Assert.Single(Notices));
        Assert.Contains("사용 예정 · 1/25 ~ 3/1 새벽 2시", await Html(browser, "/"));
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
        foreach (var page in new[] { "/ops", "/ops/members", "/ops/member/1", "/ops/rest", "/ops/bank" })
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

    // Bank statements

    private static string Deposit(string at, string amount, string balance, string payer) => $"{at},입금,\"{amount}\",\"{balance}\",일반입금,{payer}";

    private static async Task<string> Bank(HttpClient browser, string action, params (string, string)[] fields)
    {
        var reply = await Submit(browser, "/ops/bank", "/actions/ops/" + action, fields);
        return await Html(browser, reply.Headers.Location!.ToString());
    }

    private static async Task<string> Upload(HttpClient browser, string csv)
    {
        var html = await browser.GetStringAsync("/ops/bank");
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var reply = await browser.PostAsync("/actions/ops/bank-upload", new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" }, { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(csv)), "file", "k.csv" }
        });
        Assert.Equal("/ops/bank", reply.Headers.Location!.OriginalString.Split('?')[0]);
        return await Html(browser, reply.Headers.Location!.ToString());
    }

    private BankStore Deposits => factory.Services.GetRequiredService<BankStore>();

    /// <summary>Members 1 to 3 owe 6,000 won; 1 and 2 have real names. Deposits count from 11 January.</summary>
    private async Task<HttpClient> BankReady()
    {
        foreach (var id in new[] { "1", "2", "3" }) await AddUser(id);
        await RunJob();
        var op = await Operator();
        await Do(op, "names", "1", ("real", "김하늘"), ("payers", ""));
        await Do(op, "names", "2", ("real", "박나무"), ("payers", ""));
        await Deposits.SetStartAsync(new DateOnly(2027, 1, 11), "9", Week.End);
        telegram.Calls.Clear();
        return op;
    }

    [EmulatorFact]
    public async Task Statement_books_clear_payments_once_and_leaves_the_rest_to_the_operator()
    {
        var op = await BankReady();
        var csv = BankTests.Csv("2027.01.01", "2027.01.18 06:00:00",
            Deposit("2027.01.05 10:00:00", "6,000", "6,000", "김하늘"), Deposit("2027.01.12 10:00:00", "2,000", "8,000", "김하늘"),
            Deposit("2027.01.13 10:00:00", "4,000", "12,000", "김하늘(2주)"), Deposit("2027.01.14 10:00:00", "2,000", "14,000", "박나무"),
            Deposit("2027.01.14 11:00:00", "50,000", "64,000", "박나무"), Deposit("2027.01.15 10:00:00", "6,000", "70,000", "최바람"),
            "2027.01.16 10:00:00,출금,\"-9,000\",\"61,000\",일반이체,입장료", "2027.01.17 10:00:00,입금,5,\"61,005\",예금이자,이자");

        var page = await Upload(op, csv);
        Assert.Contains("새 거래 8건을 저장했어요. 3건을 벌금 납부로 처리", page);
        Assert.Contains("확인할 입금 2건", page);
        Assert.Contains("등록된 이름이 없어요", page);
        Assert.Contains("남은 벌금보다 많은", page);
        Assert.Equal("✅ 벌금 납부가 확인됐어요.\n\n멤버1 님 6,000원\n멤버2 님 2,000원", Assert.Single(Notices));
        Assert.Equal((0L, 4000L, 6000L), ((await Store.GetLedgerAsync("1")).Outstanding, (await Store.GetLedgerAsync("2")).Outstanding, (await Store.GetLedgerAsync("3")).Outstanding));

        Assert.Contains("새 거래 0건", await Upload(op, csv));
        Assert.Single(Notices);

        // Naming the payer afterwards settles the waiting deposit.
        Assert.Contains("기다리던 입금 1건", await Do(op, "names", "3", ("real", "다른이름"), ("payers", "최바람")));
        Assert.Equal(0, (await Store.GetLedgerAsync("3")).Outstanding);
        Assert.Equal("✅ 멤버3 님의 벌금 6,000원 납부가 확인됐어요.", Notices[^1]);
        Assert.Contains("6,000원 납부 완료", await Html(op, "/?who=3"));
    }

    [EmulatorFact]
    public async Task Payment_confirmed_by_hand_is_not_counted_again()
    {
        var op = await BankReady();
        await Do(op, "pay", "1", ("payment", Guid.NewGuid().ToString()), ("amount", "2000"));
        await Do(op, "pay", "2", ("payment", Guid.NewGuid().ToString()), ("amount", "3000"));
        telegram.Calls.Clear();
        var page = await Upload(op, BankTests.Csv("2027.01.11", "2027.01.18 06:00:00",
            Deposit("2027.01.12 10:00:00", "2,000", "2,000", "김하늘"), Deposit("2027.01.13 10:00:00", "2,000", "4,000", "김하늘"),
            Deposit("2027.01.13 11:00:00", "2,000", "6,000", "박나무")));
        Assert.Contains("금액이 달라요", page);
        Assert.Equal(2000, (await Store.GetLedgerAsync("1")).Outstanding); // One linked, one new.
        Assert.Equal(3000, (await Store.GetLedgerAsync("2")).Outstanding);
        Assert.Equal("✅ 멤버1 님의 벌금 2,000원 납부가 확인됐어요.", Assert.Single(Notices));
    }

    [EmulatorFact]
    public async Task Money_from_before_the_opening_balance_waits_but_operators_pay_like_anyone()
    {
        var op = await BankReady();
        await SetStart(op, "2027-01-04");
        await Do(op, "opening", "1", ("amount", "4000"));
        await Do(op, "names", "9", ("real", "운영자"), ("payers", ""));
        await RunJob("?week=2027-01-04");
        var page = await Upload(op, BankTests.Csv("2027.01.04", "2027.01.18 06:00:00",
            Deposit("2027.01.12 10:00:00", "2,000", "2,000", "김하늘"), Deposit("2027.01.13 10:00:00", "2,000", "4,000", "운영자")));
        Assert.Contains("시작 미납액을 등록하기 전", page);
        Assert.Equal("✅ 멤버9 님의 벌금 2,000원 납부가 확인됐어요.", Assert.Single(Notices, n => n.StartsWith('✅')));
        Assert.Equal(4000, (await Store.GetLedgerAsync("9")).Outstanding);
    }

    [EmulatorFact]
    public async Task Operator_assigns_dismisses_and_undoes_deposits()
    {
        var op = await BankReady();
        await Upload(op, BankTests.Csv("2027.01.11", "2027.01.18 06:00:00",
            Deposit("2027.01.12 10:00:00", "6,000", "6,000", "누구지"), Deposit("2027.01.13 10:00:00", "9,000", "15,000", "회식비")));
        var waiting = (await Deposits.ListAsync(BankStatus.Review)).ToDictionary(t => t.Payer, t => ("deposit", t.Id));

        Assert.Contains("멤버3 님의 납부로", await Bank(op, "bank-assign", waiting["누구지"], ("payer", "3")));
        Assert.Contains("이미 처리한", await Bank(op, "bank-assign", waiting["누구지"], ("payer", "2")));
        Assert.Contains("사유를", await Bank(op, "bank-notfine", waiting["회식비"], ("reason", " ")));
        Assert.Contains("벌금 아님: 정산", await Bank(op, "bank-notfine", waiting["회식비"], ("reason", "정산")));
        Assert.Equal(0, (await Store.GetLedgerAsync("3")).Outstanding);

        await Bank(op, "bank-undo", waiting["누구지"]);
        Assert.Equal(6000, (await Store.GetLedgerAsync("3")).Outstanding);
        // Undone deposits are never booked automatically again, but can be assigned again.
        await Do(op, "names", "2", ("real", "박나무"), ("payers", "누구지"));
        Assert.Equal(6000, (await Store.GetLedgerAsync("2")).Outstanding);
        await Bank(op, "bank-assign", waiting["누구지"], ("payer", "2"));
        Assert.Equal(0, (await Store.GetLedgerAsync("2")).Outstanding);

        // Cancelling the payment on the member's page returns the deposit too.
        var entry = (await Store.ListEntriesAsync("2")).Single(e => e.Kind == EntryKind.Payment);
        await Do(op, "void", "2", ("entry", entry.Id));
        Assert.Equal("누구지", Assert.Single(await Deposits.ListAsync(BankStatus.Review)).Payer);
    }

    [EmulatorFact]
    public async Task Statement_with_a_gap_or_from_another_account_is_refused()
    {
        var op = await BankReady();
        Assert.Contains("빠지는 기간", await Upload(op, BankTests.Csv("2027.01.12", "2027.01.14 06:00:00")));
        await Upload(op, BankTests.Csv("2027.01.11", "2027.01.14 06:00:00"));
        Assert.Contains("빠지는 기간", await Upload(op, BankTests.Csv("2027.01.15", "2027.01.18 06:00:00")));
        Assert.Contains("다른 계좌", await Upload(op, BankTests.Csv("2027.01.14", "2027.01.18 06:00:00").Replace("0000,,요청", "1111,,요청")));
        Assert.Contains("CSV", await Upload(op, "PK not a statement"));
        Assert.Equal(DateTimeOffset.Parse("2027-01-14T06:00+09:00"), (await Deposits.GetStateAsync())!.Through);
    }

    private static async Task<string> SetStart(HttpClient op, string monday) =>
        await Html(op, (await Submit(op, "/ops", "/actions/ops/start", ("start", monday))).Headers.Location!.ToString());

    [EmulatorFact]
    public async Task Everything_before_the_start_is_left_out_and_comes_back_when_it_moves()
    {
        await AddUser("1");
        await RunJob("?week=2027-01-04");
        var op = await Operator();
        await SetStart(op, "2027-01-04");
        await Do(op, "names", "1", ("real", "김하늘"), ("payers", ""));
        await Upload(op, BankTests.Csv("2027.01.04", "2027.01.18 06:00:00",
            Deposit("2027.01.10 10:00:00", "2,000", "2,000", "김하늘"), Deposit("2027.01.10 11:00:00", "3,000", "5,000", "누구지")));
        await Do(op, "waive", "1", ("charge", "fine_2027-01-04_1"), ("amount", "1000"), ("reason", "병원"));
        async Task<(long, long, long, long)> Sums() => await Store.GetLedgerAsync("1") is var l ? (l.Charged, l.Waived, l.Received, l.Outstanding) : default;
        Assert.Equal((6000, 1000, 2000, 3000), await Sums());

        Assert.Contains("2027.1.11부터 계산해요", await SetStart(op, "2027-01-11"));
        Assert.Equal((0, 0, 0, 0), await Sums());
        Assert.Equal(0, (await Store.ListLedgersAsync())["1"].Charged);
        Assert.Contains("확인할 입금 0건", await Html(op, "/ops/bank"));
        Assert.Contains("(계산 제외)", await Html(op, "/ops/member/1"));
        await RunJob();
        Assert.Equal((6000, 0, 0, 6000), await Sums());
        Assert.DoesNotContain("밀린 벌금", Notices[^1]);

        await SetStart(op, "2027-01-04");
        Assert.Equal((12000, 1000, 2000, 9000), await Sums());
        Assert.Contains("확인할 입금 1건", await Html(op, "/ops/bank"));
        Assert.Contains("월요일", await SetStart(op, "2027-01-05") + await Html(op, "/ops"));
        Assert.Equal(new DateOnly(2027, 1, 4), (await Deposits.GetStateAsync())!.Start);
    }

    [EmulatorFact]
    public async Task Fine_policy_applies_from_its_week_and_settled_weeks_keep_theirs()
    {
        await AddUser("1");
        var op = await Operator();
        async Task<string> Policy(string action, params (string, string)[] fields) =>
            await Html(op, (await Submit(op, "/ops", "/actions/ops/" + action, fields)).Headers.Location!.ToString());

        Assert.Contains("이미 시작한", await Policy("policy", ("week", "2027-01-18"), ("steps", "1000")));
        Assert.Contains("처럼 적어", await Policy("policy", ("week", "2027-01-25"), ("steps", "삼천")));
        Assert.Contains("1/25 주부터 주 2회, 인증 0회면 벌금 4,000원, 1회면 1,000원", await Policy("policy", ("week", "2027-01-25"), ("steps", "3000, 1000")));
        Assert.Contains("이번 주 0/3회", await Html(op, "/members"));

        var next = CertWeek.Parse("2027-01-25");
        Assert.Equal(6000, Assert.Single((await Store.SettleAsync(Week, Week.End)).Results, r => r.UserId == "1").Fine);
        await Store.SettleAsync(next, next.End);
        var saved = (await Store.FindSettlementAsync(next))!;
        Assert.Equal(4000, Assert.Single(saved.Results, r => r.UserId == "1").Fine);
        Assert.Equal([3000L, 1000L], saved.Fines.Steps);

        Assert.Contains("취소했어요", await Policy("policy-remove", ("week", "2027-01-25")));
        Assert.Equal(3, (await Store.GetFinePoliciesAsync()).For(next).Target);
        Assert.Equal(2, (await Store.FindSettlementAsync(next))!.Fines.Target);
    }

    [EmulatorFact]
    public async Task A_week_before_a_future_start_is_saved_but_not_announced()
    {
        await AddUser("1");
        var op = await Operator();
        await SetStart(op, "2027-01-25");
        await RunJob();
        Assert.Empty(telegram.Calls);
        Assert.NotNull(await Store.FindSettlementAsync(Week));
        Assert.Equal(0, (await Store.GetLedgerAsync("1")).Outstanding);
        Assert.Contains("반영되지 않아요", await Do(op, "pay", "1", ("payment", Guid.NewGuid().ToString()), ("amount", "6000")));

        // The start also applies to people without operator rights: they cannot change it.
        var member = await SignIn("1");
        Assert.DoesNotContain("/actions/ops/start", await Html(member, "/"));
        Assert.NotEqual("/ops", (await Submit(member, "/", "/actions/ops/start", ("start", "2027-01-04"))).Headers.Location?.OriginalString.Split('?')[0]);
        Assert.Equal(new DateOnly(2027, 1, 25), (await Deposits.GetStateAsync())!.Start);
    }

    [EmulatorFact]
    public async Task Moving_the_start_earlier_books_older_deposits_and_the_settlement_shows_the_bank_time()
    {
        var op = await BankReady();
        await Upload(op, BankTests.Csv("2027.01.01", "2027.01.18 06:00:00", Deposit("2027.01.10 10:00:00", "6,000", "6,000", "김하늘")));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Outstanding);
        await SetStart(op, "2027-01-04");
        Assert.Equal(0, (await Store.GetLedgerAsync("1")).Outstanding);
        await RunJob("?week=2027-01-04");
        Assert.Contains("통장 반영: 01-18 06:00까지", Notices[^1]);
    }

    [EmulatorFact]
    public async Task Reported_payment_without_a_deposit_is_listed()
    {
        var op = await BankReady();
        await Press(1);
        await Upload(op, BankTests.Csv("2027.01.11", "2027.01.18 06:00:00"));
        Assert.DoesNotContain("입금이 안 보이는 멤버", await Html(op, "/ops/bank")); // Reported after the statement.
        await Upload(op, BankTests.Csv("2027.01.11", "2027.01.18 08:00:00"));
        Assert.Contains("입금이 안 보이는 멤버", await Html(op, "/ops/bank"));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);
    }

    // Sign-in from an ordinary browser

    /// <summary>Goes to Telegram and back, and returns where the browser ends up.</summary>
    private static async Task<string> LogIn(HttpClient browser, string returnUrl = "/members", string? state = null)
    {
        var start = (await browser.GetAsync("/auth/login?returnUrl=" + Uri.EscapeDataString(returnUrl))).Headers.Location!;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(start.Query);
        Assert.Equal(("oauth.telegram.org", "test-bot", "https://localhost/auth/callback", "S256"),
            (start.Host, query["client_id"].ToString(), query["redirect_uri"].ToString(), query["code_challenge_method"].ToString()));
        Assert.InRange(query["state"].ToString().Length, 32, 64); // Telegram refuses a long one.
        var back = await browser.GetAsync("/auth/callback?code=c&state=" + Uri.EscapeDataString(state ?? query["state"].ToString()));
        return back.Headers.Location!.OriginalString;
    }

    [EmulatorFact]
    public async Task Browser_login_uses_the_telegram_id_and_signs_out()
    {
        await AddUser("1");
        await AddUser("555"); // The "sub" value must not be taken for a user id.
        var browser = Browser();
        Assert.Contains("href=\"/auth/login?returnUrl=%2Fmembers\"", await browser.GetStringAsync("/open?ReturnUrl=%2Fmembers"));
        Assert.Equal("/members", await LogIn(browser));
        Assert.Contains("code_verifier=", login.TokenRequest);
        Assert.Contains("data-user=\"1\"", await Html(browser, "/"));

        Assert.DoesNotContain("Sign out", await Html(Browser(), "/open"));
        foreach (var page in new[] { "/", "/members", "/not-member" }) Assert.Contains("Sign out", await Html(browser, page));
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("/auth/sign-out", null)).StatusCode);
        Assert.Equal("/open", (await Submit(browser, "/", "/auth/sign-out")).Headers.Location!.OriginalString);
        Assert.Equal("/open", (await browser.GetAsync("/")).Headers.Location!.AbsolutePath);
        Assert.Equal("/", await LogIn(browser, "//evil.example"));
    }

    [EmulatorFact]
    public async Task Browser_login_refuses_forged_tokens_and_outsiders()
    {
        await AddUser("1");
        async Task Refused(string? state = null)
        {
            var browser = Browser();
            Assert.Equal("/open?failed=true", await LogIn(browser, state: state));
            Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/")).StatusCode);
        }

        await Refused(state: "made-up");
        await Refused(state: new string('a', 32));
        login.WrongKey = true;
        await Refused();
        login.WrongKey = false;
        login.Audience = "another-bot";
        await Refused();
        login.Audience = "test-bot";
        login.Claims.Remove("id");
        await Refused();

        login.Claims["id"] = 77;
        var outsider = Browser();
        await LogIn(outsider);
        Assert.Equal("/not-member", (await outsider.GetAsync("/")).Headers.Location!.AbsolutePath);
    }

    [EmulatorFact]
    public async Task Operator_can_look_at_the_app_as_a_member_and_come_back()
    {
        await AddUser("1");
        await RunJob();
        var op = await Operator();
        Assert.Contains("View as member", await Html(op, "/"));
        Assert.Contains("6,000원 미납", await Html(op, "/?who=1"));

        Assert.Equal("/", (await Submit(op, "/", "/actions/view", ("as", "member"))).Headers.Location!.OriginalString);
        Assert.DoesNotContain("/ops", await Html(op, "/"));
        Assert.DoesNotContain("6,000원 미납", await Html(op, "/?who=1"));
        Assert.Equal("/not-member", (await op.GetAsync("/ops")).Headers.Location!.AbsolutePath);
        await Submit(op, "/", "/actions/ops/opening", ("user", "1"), ("amount", "4000"));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Outstanding);

        Assert.Contains("View as admin", await Html(op, "/not-member"));
        Assert.Equal("/ops", (await Submit(op, "/not-member", "/actions/view", ("as", "admin"))).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/ops")).StatusCode);

        // An ordinary member has no such button and gains nothing by sending the form.
        var member = await SignIn("1");
        Assert.DoesNotContain("View as", await Html(member, "/"));
        await Submit(member, "/", "/actions/view", ("as", "admin"));
        Assert.Equal("/not-member", (await member.GetAsync("/ops")).Headers.Location!.AbsolutePath);
    }

    [EmulatorFact]
    public async Task Payments_page_shows_what_was_received_and_what_is_left()
    {
        await AddUser("1");
        await AddUser("2");
        await RunJob("?week=2027-01-04");
        await RunJob();
        var op = await Operator();
        await Do(op, "pay", "1", ("payment", Guid.NewGuid().ToString()), ("amount", "5000"));
        await Do(op, "waive", "1", ("charge", "fine_2027-01-11_1"), ("amount", "2000"), ("reason", "병원"));
        await Do(op, "pay", "2", ("payment", Guid.NewGuid().ToString()), ("amount", "13000"));

        string Text(string html) => System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ");
        var page = Text(await Html(op, "/ops"));
        Assert.Contains("벌금 24,000원 면책 2,000원 입금 18,000원 미리 낸 돈 1,000원 남은 금액 5,000원", page);
        Assert.Contains("벌금이 남은 멤버 1명 멤버 입금 남은 금액 멤버1 실명 없음 · 벌금 12,000원 · 면책 2,000원 5,000원 5,000원", page);
        Assert.Contains("남은 벌금이 없는 멤버 1명 멤버 입금 남은 금액 멤버2 실명 없음 · 벌금 12,000원 13,000원 0원", page);
        Assert.Contains("벌금 12,000원 면책 2,000원 입금 5,000원 남은 금액 5,000원", Text(await Html(op, "/ops/member/1")));
    }

    [EmulatorFact]
    public async Task People_who_left_come_last_even_when_they_owe_more()
    {
        foreach (var id in new[] { "1", "2", "3" }) await AddUser(id);
        await RunJob();
        var op = await Operator();
        await Do(op, "opening", "1", ("amount", "50000"));
        await Press(1);
        await Do(op, "opening", "3", ("amount", "4000"));
        await factory.Services.GetRequiredService<FirestoreDb>().Collection(DbPaths.Users).Document("1").UpdateAsync("is_active", false);
        await Deposits.SetStartAsync(new DateOnly(2027, 1, 11), "9", Week.End);
        await Upload(op, BankTests.Csv("2027.01.11", "2027.01.18 06:00:00", Deposit("2027.01.12 10:00:00", "2,000", "2,000", "누구지")));

        foreach (var page in new[] { "/ops", "/ops/members", "/ops/bank" })
        {
            var html = await Html(op, page);
            html = html[html.IndexOf("</nav>", StringComparison.Ordinal)..];
            var order = new[] { "멤버2", "멤버3", "멤버1" }.Select(n => html.IndexOf(n, StringComparison.Ordinal)).ToList();
            Assert.True(order[0] > 0 && order[1] > 0 && order[2] > order[0] && order[2] > order[1], $"{page}: {string.Join(",", order)}");
            Assert.Contains("나감", html);
        }
    }

    [EmulatorFact]
    public async Task Waiving_a_paid_week_moves_the_money_to_the_next_fine()
    {
        await AddUser("1");
        await RunJob("?week=2027-01-04");
        await RunJob();
        var op = await Operator();
        await Do(op, "pay", "1", ("payment", Guid.NewGuid().ToString()), ("amount", "6000"));
        Assert.Contains("(납부됨)", await Html(op, "/ops/member/1"));
        Assert.Contains("6,000원을 면책", await Do(op, "waive", "1", ("charge", "fine_2027-01-04_1"), ("amount", ""), ("reason", "휴독")));
        var ledger = await Store.GetLedgerAsync("1");
        Assert.Equal([ChargeStatus.Waived, ChargeStatus.Paid], ledger.Charges.Select(c => c.Status));
        Assert.Equal((0L, 0L), (ledger.Outstanding, ledger.Credit));
        Assert.Contains("그 주의 벌금보다 클 수 없어요", await Do(op, "waive", "1", ("charge", "fine_2027-01-04_1"), ("amount", "2000"), ("reason", "휴독")));
    }

    private Task<HttpResponseMessage> PostPhoto(long id, string kst, long user = 1, string? album = null, long chat = -100777, bool bot = false, bool photo = true) =>
        Post("/telegram/webhook", "X-Telegram-Bot-Api-Secret-Token", "hook", new
        {
            update_id = id,
            message = new
            {
                message_id = id, date = DateTimeOffset.Parse(kst + "+09:00").ToUnixTimeSeconds(), chat = new { id = chat }, media_group_id = album,
                from = new { id = user, is_bot = bot, first_name = "책", last_name = "벌레" }, photo = photo ? new[] { new { file_id = "small" }, new { file_id = "large" } } : null
            }
        });

    [EmulatorFact]
    public async Task A_photo_is_saved_and_answered_with_its_day()
    {
        (await PostPhoto(10, "2027-01-11T21:00")).EnsureSuccessStatusCode();
        await PostPhoto(10, "2027-01-11T21:00"); // Telegram sends it again.
        await PostPhoto(11, "2027-01-11T22:00");
        await PostPhoto(12, "2027-01-13T01:30");
        await PostPhoto(13, "2027-01-13T09:00", album: "a");
        await PostPhoto(14, "2027-01-13T09:00", album: "a");

        Assert.Equal([
            "✅ 1월 11일(월) 인증 완료!\n이번 주 1/3회",
            "✅ 1월 11일(월)은 이미 인증됐어요.\n이번 주 1/3회",
            "✅ 1월 12일(화) 인증 완료!\n이번 주 2/3회\n새벽 2시까지 올린 사진은 전날 인증으로 기록돼요.",
            "✅ 1월 13일(수) 인증 완료!\n이번 주 3/3회 · 목표 달성 🎉"
        ], Notices);
        Assert.Equal(10, (long)telegram.Calls[0].Body["reply_parameters"]!["message_id"]!);
        Assert.Equal("책 벌레", Assert.Single(await Store.ListActiveMembersAsync()).Name);
        Assert.Equal(3, (await Store.CountCertificationsAsync(Week))["1"]);
    }

    [EmulatorFact]
    public async Task Other_messages_are_not_certifications()
    {
        foreach (var r in new[] { await PostPhoto(1, "2027-01-11T21:00", photo: false), await PostPhoto(2, "2027-01-11T21:00", chat: -100888), await PostPhoto(3, "2027-01-11T21:00", bot: true) })
            r.EnsureSuccessStatusCode();
        Assert.Empty(telegram.Calls);
        Assert.Empty(await Store.CountCertificationsAsync(Week));

        telegram.Down = true;
        (await PostPhoto(4, "2027-01-11T21:00")).EnsureSuccessStatusCode();
        Assert.Equal(1, (await Store.CountCertificationsAsync(Week))["1"]);
    }

    private static object Person(long id, bool bot = false) => new { id, is_bot = bot, first_name = "새", last_name = "멤버" + id };

    private async Task Hook(object update) => (await Post("/telegram/webhook", "X-Telegram-Bot-Api-Secret-Token", "hook", update)).EnsureSuccessStatusCode();

    private static long Unix(string kst) => DateTimeOffset.Parse(kst + "+09:00").ToUnixTimeSeconds();

    private Task Message(string kst, object from, object? senderChat = null, object[]? joined = null, object? left = null, long chat = -100777) => Hook(new
    {
        update_id = 1, message = new { message_id = 1, date = Unix(kst), chat = new { id = chat }, from, text = "안녕", sender_chat = senderChat, new_chat_members = joined, left_chat_member = left }
    });

    private Task Change(string kst, long user, string status, bool? isMember = null, bool bot = false, long chat = -100777) => Hook(new
    {
        update_id = 1, chat_member = new { chat = new { id = chat }, date = Unix(kst), from = Person(9), new_chat_member = new { user = Person(user, bot), status, is_member = isMember } }
    });

    private async Task<string> Active() => string.Join(",", (await Store.ListActiveMembersAsync()).Select(m => m.UserId).Order());

    [EmulatorFact]
    public async Task Writing_joining_and_leaving_keep_the_member_list_right()
    {
        await Message("2027-01-11T10:00", Person(1));
        var member = Assert.Single(await Store.ListActiveMembersAsync());
        Assert.Equal(("새 멤버1", DateTimeOffset.Parse("2027-01-11T10:00+09:00")), (member.Name, member.JoinedAt));

        // Nobody's account, a bot, or another group.
        await Message("2027-01-11T10:00", Person(777000), senderChat: new { id = -100999 });
        await Message("2027-01-11T10:00", Person(5, bot: true));
        await Message("2027-01-11T10:00", Person(6), chat: -100888);
        await Change("2027-01-11T10:00", 6, "member", chat: -100888);
        await Change("2027-01-11T10:00", 5, "member", bot: true);
        await Change("2027-01-11T10:00", 6, "left"); // Never registered.
        Assert.Equal("1", await Active());

        await Change("2027-01-12T10:00", 2, "member");
        await Message("2027-01-12T10:00", Person(1), joined: [Person(3), Person(5, bot: true)]);
        Assert.Equal("1,2,3", await Active());

        await Change("2027-01-13T10:00", 2, "kicked");
        await Message("2027-01-13T10:00", Person(3), left: Person(3)); // The notice comes from the person who left.
        Assert.Equal("1", await Active());
        await Message("2027-01-13T09:59", Person(2)); // Written before leaving, delivered after.
        await Change("2027-01-12T10:00", 2, "member");
        Assert.Equal("1", await Active());

        await Change("2027-01-14T10:00", 2, "restricted", isMember: true);
        await Change("2027-01-14T10:00", 1, "restricted", isMember: false);
        Assert.Equal("2", await Active());
        Assert.Equal(DateTimeOffset.Parse("2027-01-12T10:00+09:00"), Assert.Single(await Store.ListActiveMembersAsync()).JoinedAt); // Coming back is not a new first week.
        Assert.Empty(telegram.Calls);
    }

    [EmulatorFact]
    public async Task Someone_whose_leaving_was_missed_is_not_fined()
    {
        foreach (var id in new[] { "1", "2", "3" }) await AddUser(id);
        telegram.Members[1] = new { user = Person(1), status = "member" };
        telegram.Members[2] = new { user = Person(2), status = "left" };
        await RunJob(); // Telegram does not know 3, which is no proof of leaving.
        Assert.Equal("1,3", await Active());
        Assert.Equal((6000L, 0L, 6000L), ((await Store.GetLedgerAsync("1")).Outstanding, (await Store.GetLedgerAsync("2")).Outstanding, (await Store.GetLedgerAsync("3")).Outstanding));
        Assert.Single(telegram.Calls);
    }
}
