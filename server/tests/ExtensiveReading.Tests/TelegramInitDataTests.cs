using System.Security.Cryptography;
using System.Text;
using ExtensiveReading.Web.Auth;

namespace ExtensiveReading.Tests;

public class TelegramInitDataTests
{
    private const string Token = "test-bot";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-01-18T07:01+09:00");

    /// <summary>Signs data the way Telegram documents it.</summary>
    public static string Sign(string userId, DateTimeOffset at, string token = Token)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = at.ToUnixTimeSeconds().ToString(), ["query_id"] = "AAE", ["signature"] = "sig_-",
            ["user"] = $$"""{"id":{{userId}},"first_name":"김 & 이","username":"x"}"""
        };
        var key = HMACSHA256.HashData("WebAppData"u8, Encoding.UTF8.GetBytes(token));
        var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(string.Join('\n', fields.Select(f => $"{f.Key}={f.Value}"))));
        return string.Join('&', fields.Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}")) + "&hash=" + Convert.ToHexStringLower(hash);
    }

    [Fact]
    public void Accepts_what_telegram_signed() => Assert.Equal("6000000001", TelegramInitData.Validate(Sign("6000000001", Now), Token, Now));

    [Fact]
    public void Refuses_a_changed_user() =>
        Assert.Null(TelegramInitData.Validate(Sign("1", Now).Replace("%22id%22%3A1", "%22id%22%3A2"), Token, Now));

    [Fact]
    public void Refuses_another_bots_signature() => Assert.Null(TelegramInitData.Validate(Sign("1", Now, "other"), Token, Now));

    [Fact]
    public void Refuses_old_data() => Assert.Null(TelegramInitData.Validate(Sign("1", Now.AddHours(-2)), Token, Now));

    [Theory]
    [InlineData("")]
    [InlineData("hash=")]
    [InlineData("user=1&hash=zz&hash=yy")]
    public void Refuses_junk(string data) => Assert.Null(TelegramInitData.Validate(data, Token, Now));
}
