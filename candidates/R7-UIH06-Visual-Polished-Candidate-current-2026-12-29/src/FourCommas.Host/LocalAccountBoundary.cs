using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace FourCommas.Host;

/// <summary>One host-owned account scope. Request parameters never grant account access.</summary>
public sealed record LocalAccountBoundary(Guid AccountId, string AccountScope, string Environment)
{
    public bool IsConfigured => AccountId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(AccountScope) && !string.IsNullOrWhiteSpace(Environment);

    public static LocalAccountBoundary FromConfiguration(IConfiguration configuration)
    {
        var id = Guid.TryParse(configuration["LocalAccount:AccountId"], out var parsed) ? parsed : Guid.Empty;
        var scope = configuration["LocalAccount:AccountScope"]?.Trim() ?? string.Empty;
        var environment = configuration["LocalAccount:Environment"]?.Trim() ?? string.Empty;
        return new LocalAccountBoundary(id, scope, environment);
    }

    public ClaimsPrincipal CreatePrincipal()
    {
        if (!IsConfigured) throw new InvalidOperationException("A local account boundary is not configured.");
        var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme,
            ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, AccountId.ToString("D")));
        identity.AddClaim(new Claim("4commas:account_scope", AccountScope));
        identity.AddClaim(new Claim("4commas:environment", Environment));
        identity.AddClaim(new Claim("4commas:session_kind", "local-owner"));
        return new ClaimsPrincipal(identity);
    }
}

/// <summary>Short-lived, single-use console pairing code for the loopback browser session.</summary>
public sealed class LocalSessionBootstrap
{
    private readonly byte[] codeDigest;
    private readonly DateTimeOffset expiresAtUtc;
    private int consumed;

    public LocalSessionBootstrap(IConfiguration configuration, bool isDevelopment)
    {
        var configuredCode = configuration["LocalAuth:BootstrapCode"];
        if (!string.IsNullOrWhiteSpace(configuredCode) && !isDevelopment)
            throw new InvalidOperationException("A configured local pairing code is allowed only in Development.");
        Code = string.IsNullOrWhiteSpace(configuredCode) ? CreateRandomCode() : configuredCode;
        codeDigest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Code));
        expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15);
    }

    public string Code { get; }
    public DateTimeOffset ExpiresAtUtc => expiresAtUtc;

    public bool TryConsume(string? suppliedCode, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrEmpty(suppliedCode) || suppliedCode.Length > 128 || nowUtc >= expiresAtUtc ||
            Interlocked.CompareExchange(ref consumed, 1, 0) != 0)
            return false;

        var suppliedDigest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(suppliedCode));
        if (CryptographicOperations.FixedTimeEquals(codeDigest, suppliedDigest)) return true;
        Interlocked.Exchange(ref consumed, 0);
        return false;
    }

    private static string CreateRandomCode() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
