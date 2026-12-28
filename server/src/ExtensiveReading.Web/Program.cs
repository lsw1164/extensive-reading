using System.Security.Cryptography;
using System.Text;
using ExtensiveReading.Core;
using ExtensiveReading.Data;
using ExtensiveReading.Web;
using ExtensiveReading.Web.Auth;
using ExtensiveReading.Web.Components;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;
var preview = DevPreview.IsOn(builder.Environment); // Plain HTTP on this computer, where the cookies below would not work.
services.AddSingleton(sp => AppSettings.From(sp.GetRequiredService<IConfiguration>()));
services.AddSingleton(new ClubRules());
services.AddSingleton(TimeProvider.System);
services.AddSingleton(sp => new FirestoreDbBuilder
{
    ProjectId = sp.GetRequiredService<AppSettings>().ProjectId, EmulatorDetection = EmulatorDetection.EmulatorOrProduction
}.Build());
services.AddSingleton(sp => new ClubStore(
    sp.GetRequiredService<FirestoreDb>(), sp.GetRequiredService<AppSettings>().GroupChatId, sp.GetRequiredService<ClubRules>()));
services.AddSingleton(sp => new BankStore(sp.GetRequiredService<FirestoreDb>(), sp.GetRequiredService<ClubStore>()));
services.AddHttpClient<TelegramClient>();
services.AddScoped<WeeklySettlementJob>();
services.AddScoped<GroupNotices>();
services.AddScoped<PaymentReports>();
services.AddScoped<CertReceipts>();
services.AddScoped<OperatorActions>();
services.AddSingleton<Flash>();
services.AddScoped<TelegramUpdateHandler>();


services.AddDataProtection().SetApplicationName("extensive-reading");
services.AddOptions<KeyManagementOptions>().Configure<FirestoreDb>((o, db) => o.XmlRepository = new FirestoreKeyRepository(db));
services.AddHttpContextAccessor();
services.AddScoped<Viewer>();
services.AddScoped<IAuthorizationHandler, ActiveMemberHandler>();
var auth = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.LoginPath = "/open";
    o.AccessDeniedPath = "/not-member";
    o.ExpireTimeSpan = TimeSpan.FromDays(1);
    if (!preview) InsideTelegram(o.Cookie);
});
var startup = AppSettings.From(builder.Configuration);
if (startup.LoginSecret is { } loginSecret)
{
    TelegramLogin.Add(auth, startup.BotToken, loginSecret);
    services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>, ShortLoginState>();
}

services.AddAuthorizationBuilder().AddPolicy("member", p => p.RequireAuthenticatedUser().AddRequirements(new ActiveMemberRequirement()))
    .AddPolicy("operator", p => p.RequireAuthenticatedUser().AddRequirements(new ActiveMemberRequirement(), new OperatorRequirement()));
services.AddAntiforgery(o =>
{
    if (!preview) InsideTelegram(o.Cookie);
    o.SuppressXFrameOptionsHeader = true; // frame-ancestors below does this and still lets Telegram Web in.
});
services.AddRazorComponents();
services.Configure<ForwardedHeadersOptions>(o =>
{
    // Cloud Run ends HTTPS in front of the app and is the only way in.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();
var settings = app.Services.GetRequiredService<AppSettings>();

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(error => error.Run(context =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync("""
            <!DOCTYPE html><html lang="ko"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>오류</title>
            <h1>잠시 문제가 생겼어요</h1><p>조금 뒤에 다시 열어 주세요.</p></html>
            """);
    }));
}

app.Use((context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'self' https://web.telegram.org";
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    return next();
});
app.Use((context, next) =>
{
    // Telegram opens the Mini App at one fixed address and adds the link's value to it.
    if (context.Request.Query["tgWebAppStartParam"] != AppSettings.PaidStart) return next();
    context.Response.Redirect("/paid");
    return Task.CompletedTask;
});
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().RequireAuthorization("member");

app.MapGet("/health", () => "ok");

app.MapPost("/auth/telegram", async (SignIn body, HttpContext context, TimeProvider clock) =>
{
    if (TelegramInitData.Validate(body.InitData ?? "", settings.BotToken, clock.GetUtcNow()) is not { } userId) return Results.Unauthorized();
    await SignInAsync(context, userId);
    return Results.NoContent();
});

if (settings.LoginSecret is not null)
{
    app.MapGet("/auth/login", (string? returnUrl) =>
        Results.Challenge(new AuthenticationProperties { RedirectUri = TelegramLogin.SafePath(returnUrl) }, [TelegramLogin.Scheme]));
}

var actions = app.MapGroup("/actions").RequireAuthorization("member").AddEndpointFilter(async (context, next) =>
{
    try
    {
        await context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context.HttpContext);
    }
    catch (AntiforgeryValidationException)
    {
        return Results.BadRequest();
    }

    return await next(context);
});

app.MapPost("/auth/sign-out", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
    MemberView.Set(context, false, SignInCookie(context));
    await context.SignOutAsync();
    return Results.LocalRedirect("/open");
});

actions.MapPost("/view", (HttpContext context, [FromForm(Name = "as")] string view, Viewer viewer) =>
{
    if (!viewer.CanSwitchView) return Results.Forbid();
    MemberView.Set(context, view == "member", SignInCookie(context));
    return Results.LocalRedirect(view == "member" ? "/" : "/ops");
});

actions.MapPost("/paid", async (Viewer viewer, PaymentReports reports, CancellationToken ct) =>
{
    await reports.ReportAsync(viewer.Member.UserId, ct);
    return Results.LocalRedirect("/?done=paid");
});

actions.MapPost("/rest", async ([FromForm] string passId, [FromForm] string start, Viewer viewer, ClubStore store, GroupNotices notices, TimeProvider clock, CancellationToken ct) =>
{
    if (!DateOnly.TryParseExact(start, "yyyy-MM-dd", out var monday) || monday.DayOfWeek != DayOfWeek.Monday) return Results.BadRequest();
    try
    {
        var pass = await store.ChangePassAsync(viewer.Member.UserId, passId, (pass, all) => pass.Use(new CertWeek(monday), all, clock.GetUtcNow()), ct);
        await notices.SendAsync($"📚 {viewer.Member.Name} 님이 휴독을 신청했어요.\n{RestText.Period(pass)} ({pass.Weeks}주)", ct);
    }
    catch (RuleViolationException)
    {
        return Results.LocalRedirect($"/rest/{Uri.EscapeDataString(passId)}?problem=overlap");
    }

    return Results.LocalRedirect("/?done=rest");
});

actions.MapPost("/rest/cancel", async ([FromForm] string passId, Viewer viewer, ClubStore store, GroupNotices notices, TimeProvider clock, CancellationToken ct) =>
{
    try
    {
        await store.ChangePassAsync(viewer.Member.UserId, passId, (pass, _) => pass.CancelUse(clock.GetUtcNow()), ct);
        await notices.SendAsync($"📚 {viewer.Member.Name} 님이 휴독 신청을 취소했어요.", ct);
    }
    catch (RuleViolationException)
    {
        return Results.LocalRedirect("/"); // It started in the meantime; the page shows that.
    }

    return Results.LocalRedirect("/?done=rest-cancelled");
});

// Every operator button. The member is null for actions about the whole group.
actions.MapPost("/ops/{action}", async (string action, HttpRequest request, OperatorActions ops, Flash flash, CancellationToken ct) =>
{
    var form = await request.ReadFormAsync(ct);
    var user = form["user"].ToString();
    var page = user.Length > 0 ? "/ops/member/" + Uri.EscapeDataString(user) : action.StartsWith("bank-", StringComparison.Ordinal) ? "/ops/bank" : "/ops/rest";
    try
    {
        return Results.LocalRedirect($"{page}?done={flash.Hide(await ops.RunAsync(action, user, form, ct))}");
    }
    catch (RuleViolationException e)
    {
        return Results.LocalRedirect($"{page}?problem={flash.Hide(e.Message)}");
    }
}).RequireAuthorization("operator");

// Called by GitHub Actions. ?week=2027-01-11 settles a week that was missed.
app.MapPost("/jobs/weekly-settlement", async (HttpRequest request, WeeklySettlementJob job, DateOnly? week, CancellationToken ct) =>
{
    if (!SameSecret(request.Headers.Authorization, $"Bearer {settings.JobToken}")) return Results.Unauthorized();
    if (week is { DayOfWeek: not DayOfWeek.Monday }) return Results.BadRequest(new { error = "week must be a Monday" });
    try
    {
        var (settled, posted) = await job.RunAsync(week is { } monday ? new CertWeek(monday) : null, ct);
        return Results.Ok(new { week = settled.ToString(), posted });
    }
    catch (RuleViolationException e)
    {
        return Results.BadRequest(new { error = e.Message });
    }
});

app.MapPost("/telegram/webhook", async (HttpRequest request, TelegramUpdate update, TelegramUpdateHandler handler, CancellationToken ct) =>
{
    if (!SameSecret(request.Headers["X-Telegram-Bot-Api-Secret-Token"], settings.WebhookSecret)) return Results.Unauthorized();
    await handler.HandleAsync(update, ct);
    return Results.Ok();
});

if (preview) DevPreview.Map(app, SignInAsync);
app.Run();

static Task SignInAsync(HttpContext context, string userId) => context.SignInAsync(TelegramLogin.Principal(userId));

static CookieBuilder SignInCookie(HttpContext context) => context.RequestServices
    .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme).Cookie;

// Telegram Web shows the app in a frame of another site, where only such cookies are kept.
static void InsideTelegram(CookieBuilder cookie)
{
    cookie.HttpOnly = true;
    cookie.SameSite = SameSiteMode.None;
    cookie.SecurePolicy = CookieSecurePolicy.Always;
    cookie.Extensions.Add("Partitioned");
}

static bool SameSecret(string? given, string expected) =>
    CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(given ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

internal sealed record SignIn(string? InitData);

public partial class Program;
