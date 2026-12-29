using FourCommas.Host;

namespace FourCommas.Domain.Tests;

public sealed class LocalHostOptionsTests
{
    [Fact]
    public void Default_and_valid_custom_ports_follow_the_host_contract()
    {
        Assert.Equal(49321, LocalHostOptions.GetPort(null));
        Assert.Equal(49152, LocalHostOptions.GetPort("49152"));
        Assert.Equal(65535, LocalHostOptions.GetPort("65535"));
    }

    [Theory]
    [InlineData("49151")]
    [InlineData("65536")]
    [InlineData("abc")]
    [InlineData("+49321")]
    public void Invalid_port_fails_startup_without_fallback(string port) =>
        Assert.Throws<InvalidOperationException>(() => LocalHostOptions.GetPort(port));
}
