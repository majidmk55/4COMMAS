using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FourCommas.OfflineIntegration;

/// <summary>Strict synthetic adapter contract; it does not assert compatibility with NumericPoc.</summary>
public sealed record DResultEnvelopeV1(int SchemaVersion, string Status, string InputDigest,
    string AmountNumerator, string AmountDenominator, bool Representable);

public static class OfflineDResultAdapter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static DResultEnvelopeV1 Validate(string json, string expectedInputDigest)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16_384 || !IsDigest(expectedInputDigest))
            throw new InvalidDataException("D result or expected input digest is invalid.");
        var result = JsonSerializer.Deserialize<DResultEnvelopeV1>(json, Options)
            ?? throw new InvalidDataException("D result is empty.");
        if (result.SchemaVersion != 1 || result.Status != "ExactResult" || !result.Representable ||
            !IsDigest(result.InputDigest) || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(result.InputDigest), Convert.FromHexString(expectedInputDigest)) ||
            !CanonicalPositiveRational(result.AmountNumerator, result.AmountDenominator))
            throw new InvalidDataException("D result failed the synthetic v1 exact-output contract.");
        return result;
    }

    public static string ComputeInputDigest(string canonicalInput) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonicalInput))).ToLowerInvariant();

    private static bool CanonicalPositiveRational(string numerator, string denominator)
    {
        if (!System.Numerics.BigInteger.TryParse(numerator, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var n) ||
            !System.Numerics.BigInteger.TryParse(denominator, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var d) || n <= 0 || d <= 0 ||
            n.ToString(System.Globalization.CultureInfo.InvariantCulture) != numerator ||
            d.ToString(System.Globalization.CultureInfo.InvariantCulture) != denominator ||
            n.ToString().Length > 80 || d.ToString().Length > 80)
            return false;
        return System.Numerics.BigInteger.GreatestCommonDivisor(n, d) == System.Numerics.BigInteger.One &&
               n * 10_000 >= d && n <= d * 1_000_000;
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
