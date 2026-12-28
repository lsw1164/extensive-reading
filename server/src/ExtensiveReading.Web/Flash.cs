using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace ExtensiveReading.Web;

/// <summary>Carries a message across a redirect. Encrypted, because it can hold names and because links must not be able to put words on the page.</summary>
public sealed class Flash(IDataProtectionProvider provider)
{
    private readonly ITimeLimitedDataProtector protector = provider.CreateProtector("flash").ToTimeLimitedDataProtector();

    public string Hide(string message) => protector.Protect(message, TimeSpan.FromMinutes(5));

    public string? Read(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return protector.Unprotect(value); }
        catch (CryptographicException) { return null; }
    }
}
