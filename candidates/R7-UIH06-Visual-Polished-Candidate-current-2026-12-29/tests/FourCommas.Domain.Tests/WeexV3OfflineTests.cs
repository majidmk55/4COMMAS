using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using FourCommas.Domain.Weex;

namespace FourCommas.Domain.Tests;

public class WeexV3OfflineTests
{
    [Fact]
    public void SignsExactBytes()
    {
        var key = Encoding.UTF8.GetBytes("synthetic");
        var expected = Convert.ToBase64String(HMACSHA256.HashData(key,
            Encoding.UTF8.GetBytes("123POST/capi/v3/order?a=1{\"x\":1}")));
        Assert.Equal("YzT/Y4e52LhzSr8B3Mi70ilaEq/EAg90vYLUi00y0wk=", expected);
        Assert.Equal(expected, WeexV3Signing.Sign(key, "123", "post", "/capi/v3/order", "a=1", "{\"x\":1}"u8));
        Assert.NotEqual(expected, WeexV3Signing.Sign(key, "123", "post", "/capi/v3/order", "a=1", "{\"x\": 1}"u8));
    }

    [Theory]
    [InlineData("/capi/v2/order", "123")]
    [InlineData("/capi/v3/order?x=1", "123")]
    [InlineData("/capi/v3/order", "-1")]
    public void RejectsInvalidSigningInputs(string path, string timestamp) =>
        Assert.Throws<ArgumentException>(() => WeexV3Signing.Sign("synthetic"u8, timestamp, "GET", path, "", []));

    [Fact]
    public void RejectsEmptyKeyAndMalformedHeaders()
    {
        Assert.Throws<ArgumentException>(() => WeexV3Signing.Sign([], "1", "GET", "/capi/v3/order", "", []));
        Assert.Throws<ArgumentException>(() => WeexV3Signing.Sign("synthetic"u8, "1", "GET\n", "/capi/v3/order", "", []));
        Assert.Throws<ArgumentException>(() => WeexV3Signing.Sign("synthetic"u8, "1", "GET", "/capi/v3/order", "?a=1", []));
    }

    [Fact]
    public void RejectsDuplicateFields()
    {
        using var doc = JsonDocument.Parse("""{"id":10,"id":11,"symbol":"BTCUSDT","side":"LONG","marginType":"CROSSED","separatedMode":"COMBINED"}""");
        Assert.Throws<InvalidDataException>(() => WeexV3Position.Parse(doc.RootElement, "BTCUSDT"));
    }

    [Fact]
    public void ParsesScopedPosition()
    {
        using var doc = JsonDocument.Parse("""{"id":10,"symbol":"BTCUSDT","side":"LONG","marginType":"CROSSED","separatedMode":"SEPARATED","separatedOpenOrderId":12}""");
        Assert.Equal(12L, WeexV3Position.Parse(doc.RootElement, "BTCUSDT").SeparatedOpenOrderId);
        Assert.Throws<InvalidDataException>(() => WeexV3Position.Parse(doc.RootElement, "ETHUSDT"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"id":10,"symbol":"BTCUSDT","side":"UNKNOWN","marginType":"CROSSED","separatedMode":"COMBINED"}""")]
    [InlineData("""{"id":10,"symbol":"BTCUSDT","side":"LONG","marginType":"CROSSED","separatedMode":"SEPARATED"}""")]
    public void RejectsUnknownPosition(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => WeexV3Position.Parse(doc.RootElement, "BTCUSDT"));
    }
}
