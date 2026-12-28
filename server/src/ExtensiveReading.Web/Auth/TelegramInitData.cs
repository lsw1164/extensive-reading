using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace ExtensiveReading.Web.Auth;

/// <summary>Checks the signed data Telegram gives a Mini App: https://core.telegram.org/bots/webapps#validating-data-received-via-the-mini-app</summary>
public static class TelegramInitData
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>The Telegram user id, or null if the data is forged, damaged or too old.</summary>
    public static string? Validate(string initData, string botToken, DateTimeOffset now)
    {
        var fields = QueryHelpers.ParseQuery(initData);
        if (fields.Values.Any(v => v.Count != 1) || !fields.TryGetValue("hash", out var hash)) return null;

        var checkString = string.Join('\n', fields.Where(f => f.Key != "hash").OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}={f.Value}"));
        var key = HMACSHA256.HashData("WebAppData"u8, Encoding.UTF8.GetBytes(botToken));
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(checkString)));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(hash.ToString()))) return null;

        if (!fields.TryGetValue("auth_date", out var date) || !long.TryParse(date, out var seconds)) return null;
        var age = now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (age > MaxAge || age < -ClockSkew) return null;

        if (!fields.TryGetValue("user", out var user)) return null;
        try
        {
            using var json = JsonDocument.Parse(user.ToString());
            return json.RootElement.GetProperty("id").GetInt64().ToString();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
