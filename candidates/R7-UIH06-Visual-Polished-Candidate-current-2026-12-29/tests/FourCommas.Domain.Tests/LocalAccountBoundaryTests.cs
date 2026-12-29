using System.Security.Claims;
using FourCommas.Host;
using Microsoft.Extensions.Configuration;

namespace FourCommas.Domain.Tests;

public sealed class LocalAccountBoundaryTests
{
    [Fact]
    public void Pairing_code_is_single_use_and_rejects_bad_or_expired_values()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["LocalAuth:BootstrapCode"] = "synthetic-test-pairing-code" }).Build();
        var bootstrap = new LocalSessionBootstrap(configuration, isDevelopment: true);
        var now = DateTimeOffset.UtcNow;

        Assert.False(bootstrap.TryConsume("incorrect", now));
        Assert.True(bootstrap.TryConsume("synthetic-test-pairing-code", now));
        Assert.False(bootstrap.TryConsume("synthetic-test-pairing-code", now));

        var expired = new LocalSessionBootstrap(configuration, isDevelopment: true);
        Assert.False(expired.TryConsume("synthetic-test-pairing-code", expired.ExpiresAtUtc));
        Assert.Throws<InvalidOperationException>(() => new LocalSessionBootstrap(configuration, isDevelopment: false));
    }

    [Fact]
    public void Session_principal_contains_only_the_host_configured_account_scope()
    {
        var accountId = Guid.NewGuid();
        var boundary = new LocalAccountBoundary(accountId, "scope-a", "synthetic-offline");
        var principal = boundary.CreatePrincipal();

        Assert.Equal(accountId.ToString("D"), principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("scope-a", principal.FindFirstValue("4commas:account_scope"));
        Assert.Equal("synthetic-offline", principal.FindFirstValue("4commas:environment"));
        Assert.Equal("local-owner", principal.FindFirstValue("4commas:session_kind"));
    }
}
