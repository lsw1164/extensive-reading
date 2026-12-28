using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace ExtensiveReading.Web.Auth;

/// <summary>
/// Telegram refuses the long "state" that ASP.NET sends ("state too long"). This keeps the encrypted value in a cookie and sends only its random name.
/// </summary>
public sealed class ShortLoginState(IDataProtectionProvider protection, IHttpContextAccessor http)
    : ISecureDataFormat<AuthenticationProperties>, IConfigureNamedOptions<OpenIdConnectOptions>
{
    private static readonly CookieOptions Cookie = new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/auth/callback", MaxAge = TimeSpan.FromMinutes(15) };
    private readonly PropertiesDataFormat format = new(protection.CreateProtector("telegram-login-state"));

    private HttpContext Context => http.HttpContext ?? throw new InvalidOperationException("There is no request.");

    public string Protect(AuthenticationProperties data) => Protect(data, null);

    public string Protect(AuthenticationProperties data, string? purpose)
    {
        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        Context.Response.Cookies.Append(Name(id), format.Protect(data, purpose), Cookie);
        return id;
    }

    public AuthenticationProperties? Unprotect(string? protectedText) => Unprotect(protectedText, null);

    public AuthenticationProperties? Unprotect(string? protectedText, string? purpose)
    {
        if (protectedText is not { Length: 32 } id || !id.All(char.IsAsciiHexDigitLower) || !Context.Request.Cookies.TryGetValue(Name(id), out var value)) return null;
        Context.Response.Cookies.Delete(Name(id), Cookie);
        return format.Unprotect(value, purpose);
    }

    public void Configure(string? name, OpenIdConnectOptions options)
    {
        if (name == TelegramLogin.Scheme) options.StateDataFormat = this;
    }

    public void Configure(OpenIdConnectOptions options) { }

    private static string Name(string id) => "login." + id;
}
