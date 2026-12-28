using System.Security.Cryptography;
using System.Text;
using ExtensiveReading.Core;
using ExtensiveReading.Data;
using ExtensiveReading.Web;
using Google.Api.Gax;
using Google.Cloud.Firestore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(sp => AppSettings.From(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(new ClubRules());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new FirestoreDbBuilder
{
    ProjectId = sp.GetRequiredService<AppSettings>().ProjectId, EmulatorDetection = EmulatorDetection.EmulatorOrProduction
}.Build());
builder.Services.AddSingleton(sp => new ClubStore(
    sp.GetRequiredService<FirestoreDb>(), sp.GetRequiredService<AppSettings>().GroupChatId, sp.GetRequiredService<ClubRules>()));
builder.Services.AddHttpClient<TelegramClient>();
builder.Services.AddScoped<WeeklySettlementJob>();
builder.Services.AddScoped<TelegramUpdateHandler>();

var app = builder.Build();
var settings = app.Services.GetRequiredService<AppSettings>();

app.MapGet("/health", () => "ok");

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

app.Run();

static bool SameSecret(string? given, string expected) =>
    CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(given ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

public partial class Program;
