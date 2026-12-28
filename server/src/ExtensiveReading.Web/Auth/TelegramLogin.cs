using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace ExtensiveReading.Web.Auth;

/// <summary>
/// Signs people in from an ordinary browser, where there is no Mini App data: https://core.telegram.org/bots/telegram-login
/// Off unless TELEGRAM_LOGIN_SECRET is set.
/// </summary>
public static class TelegramLogin
{
    public const string Scheme = "telegram";

    public static void Add(AuthenticationBuilder auth, string botToken, string secret) => auth.AddOpenIdConnect(Scheme, o =>
    {
        o.Authority = "https://oauth.telegram.org";
        o.ClientId = botToken.Split(':')[0]; // Telegram uses the bot's id.
        o.ClientSecret = secret;
        o.CallbackPath = "/auth/callback"; // Registered in BotFather.
        o.ResponseType = "code";
        o.ResponseMode = "query";
        o.UsePkce = true;
        o.ProtocolValidator.RequireNonce = false; // Telegram documents none for this flow; PKCE and state protect it.
        o.CorrelationCookie.SameSite = SameSiteMode.Lax;
        o.MapInboundClaims = false;
        o.Scope.Clear();
        o.Scope.Add("openid");
        o.Scope.Add("profile"); // Needed for "id"; "sub" is a different number from the Telegram user id.
        o.Events.OnTokenValidated = context =>
        {
            if (context.Principal?.FindFirstValue("id") is not { } id || !long.TryParse(id, out _))
            {
                context.Fail("The token has no Telegram user id.");
                return Task.CompletedTask;
            }

            context.Principal = Principal(id);
            return Task.CompletedTask;
        };
        o.Events.OnRemoteFailure = context =>
        {
            // Cancelled, expired or refused. The details may hold tokens, so only the kind is logged.
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TelegramLogin))
                .LogWarning("Telegram login failed: {Error}", context.Failure?.GetType().Name);
            context.Response.Redirect("/open?failed=true");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    });

    public static ClaimsPrincipal Principal(string userId) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>Only paths inside this app, so a link cannot send anyone to another site.</summary>
    public static string SafePath(string? path) => path is ['/', ..] and not ['/', '/' or '\\', ..] && !path.Any(char.IsControl) ? path : "/";
}
