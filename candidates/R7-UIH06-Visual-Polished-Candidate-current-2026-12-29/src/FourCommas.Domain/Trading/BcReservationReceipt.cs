using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace FourCommas.Domain.Trading;

public sealed record BcReservationReceiptScopeV1(Guid AccountId, string Environment, Guid DealId,
    int DealGeneration, int StrategyRevision, Guid BIntentId, string ClientOrderId);

public sealed record BcReservationReceiptRequestV1(
    BcReservationReceiptScopeV1 Scope,
    Guid OperationId,
    string AmountNumerator,
    string AmountDenominator,
    int CapacityVersionBefore,
    string SnapshotId,
    string SnapshotDigest,
    int PolicyRevision,
    int ConfigurationRevision,
    string DecisionDigest);

public sealed record BcReservationReceiptV1(
    int SchemaVersion,
    int DigestSchemaVersion,
    string Issuer,
    BcReservationReceiptScopeV1 Scope,
    Guid OperationId,
    Guid ReservationId,
    Guid ReceiptId,
    string AmountNumerator,
    string AmountDenominator,
    string AmountDimension,
    string AmountUnit,
    string ReservationStatus,
    int CapacityVersionBefore,
    int CapacityVersionAfter,
    int ReservationStateVersion,
    string SnapshotId,
    string SnapshotDigest,
    int PolicyRevision,
    int ConfigurationRevision,
    string DecisionDigest,
    string RequestDigest,
    string ReceiptDigest);

/// <summary>Version 1 canonical encoder for the isolated synthetic B/C reservation receipt.</summary>
public static class BcReservationReceiptCodec
{
    public const string Issuer = "C_LOCAL_RESERVATION_STORE";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static BcReservationReceiptV1 Create(BcReservationReceiptRequestV1 request, Guid reservationId,
        Guid receiptId, int capacityVersionAfter, int reservationStateVersion = 1)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (reservationId == Guid.Empty || receiptId == Guid.Empty || capacityVersionAfter != request.CapacityVersionBefore + 1 ||
            reservationStateVersion != 1 || !ValidRequest(request))
            throw new ArgumentException("Receipt request or committed C versions are invalid.", nameof(request));

        var receipt = new BcReservationReceiptV1(1, 1, Issuer, request.Scope, request.OperationId,
            reservationId, receiptId, request.AmountNumerator, request.AmountDenominator, "QUOTE_NOTIONAL", "USDT", "HELD",
            request.CapacityVersionBefore, capacityVersionAfter, reservationStateVersion, request.SnapshotId,
            request.SnapshotDigest, request.PolicyRevision, request.ConfigurationRevision, request.DecisionDigest,
            ComputeRequestDigest(request), string.Empty);
        return receipt with { ReceiptDigest = ComputeReceiptDigest(receipt) };
    }

    public static bool IsValid(BcReservationReceiptV1? receipt)
    {
        if (receipt is null || receipt.SchemaVersion != 1 || receipt.DigestSchemaVersion != 1 ||
            receipt.Issuer != Issuer || receipt.OperationId == Guid.Empty || receipt.ReservationId == Guid.Empty ||
            receipt.ReceiptId == Guid.Empty || receipt.AmountDimension != "QUOTE_NOTIONAL" || receipt.AmountUnit != "USDT" ||
            receipt.ReservationStatus != "HELD" || receipt.CapacityVersionBefore < 1 ||
            receipt.CapacityVersionAfter != receipt.CapacityVersionBefore + 1 || receipt.ReservationStateVersion != 1 ||
            string.IsNullOrEmpty(receipt.SnapshotId) || receipt.PolicyRevision < 1 || receipt.ConfigurationRevision < 1 ||
            !ValidScope(receipt.Scope) || !CanonicalPositiveRational(receipt.AmountNumerator, receipt.AmountDenominator) ||
            !IsDigest(receipt.SnapshotDigest) || !IsDigest(receipt.DecisionDigest) || !IsDigest(receipt.RequestDigest) ||
            !IsDigest(receipt.ReceiptDigest))
            return false;

        var request = new BcReservationReceiptRequestV1(receipt.Scope, receipt.OperationId, receipt.AmountNumerator,
            receipt.AmountDenominator, receipt.CapacityVersionBefore, receipt.SnapshotId, receipt.SnapshotDigest,
            receipt.PolicyRevision, receipt.ConfigurationRevision, receipt.DecisionDigest);
        return FixedHexEquals(receipt.RequestDigest, ComputeRequestDigest(request)) &&
               FixedHexEquals(receipt.ReceiptDigest, ComputeReceiptDigest(receipt));
    }

    public static string ComputeRequestDigest(BcReservationReceiptRequestV1 request) =>
        Sha256(Encode(RequestValues(request)));

    public static string ComputeReceiptDigest(BcReservationReceiptV1 receipt) =>
        Sha256(Encode(ReceiptValues(receipt)));

    private static bool ValidRequest(BcReservationReceiptRequestV1 request) =>
        ValidScope(request.Scope) && request.OperationId != Guid.Empty &&
        CanonicalPositiveRational(request.AmountNumerator, request.AmountDenominator) &&
        request.CapacityVersionBefore >= 1 && !string.IsNullOrEmpty(request.SnapshotId) &&
        IsDigest(request.SnapshotDigest) && request.PolicyRevision > 0 && request.ConfigurationRevision > 0 &&
        IsDigest(request.DecisionDigest);

    private static bool ValidScope(BcReservationReceiptScopeV1? scope) => scope is not null &&
        scope.AccountId != Guid.Empty && !string.IsNullOrWhiteSpace(scope.Environment) &&
        scope.DealId != Guid.Empty && scope.DealGeneration > 0 && scope.StrategyRevision > 0 &&
        scope.BIntentId != Guid.Empty && !string.IsNullOrWhiteSpace(scope.ClientOrderId) &&
        !scope.Environment.Contains('|') && !scope.ClientOrderId.Contains('|');

    private static bool CanonicalPositiveRational(string numerator, string denominator)
    {
        if (string.IsNullOrEmpty(numerator) || string.IsNullOrEmpty(denominator) ||
            numerator.Length > 80 || denominator.Length > 80)
            return false;
        if (!BigInteger.TryParse(numerator, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ||
            !BigInteger.TryParse(denominator, NumberStyles.None, CultureInfo.InvariantCulture, out var d) || n <= 0 || d <= 0 ||
            n.ToString(CultureInfo.InvariantCulture) != numerator || d.ToString(CultureInfo.InvariantCulture) != denominator)
            return false;
        return BigInteger.GreatestCommonDivisor(n, d) == BigInteger.One && n * 10_000 >= d && n <= d * 1_000_000;
    }

    private static IEnumerable<string> RequestValues(BcReservationReceiptRequestV1 x)
    {
        yield return "1"; yield return "1"; yield return Issuer;
        foreach (var value in ScopeValues(x.Scope)) yield return value;
        yield return GuidValue(x.OperationId); yield return x.AmountNumerator; yield return x.AmountDenominator;
        yield return "QUOTE_NOTIONAL"; yield return "USDT"; yield return IntValue(x.CapacityVersionBefore);
        yield return x.SnapshotId; yield return x.SnapshotDigest; yield return IntValue(x.PolicyRevision);
        yield return IntValue(x.ConfigurationRevision); yield return x.DecisionDigest;
    }

    private static IEnumerable<string> ReceiptValues(BcReservationReceiptV1 x)
    {
        yield return IntValue(x.SchemaVersion); yield return IntValue(x.DigestSchemaVersion); yield return x.Issuer;
        foreach (var value in ScopeValues(x.Scope)) yield return value;
        yield return GuidValue(x.OperationId); yield return GuidValue(x.ReservationId); yield return GuidValue(x.ReceiptId);
        yield return x.AmountNumerator; yield return x.AmountDenominator; yield return x.AmountDimension; yield return x.AmountUnit;
        yield return x.ReservationStatus; yield return IntValue(x.CapacityVersionBefore); yield return IntValue(x.CapacityVersionAfter);
        yield return IntValue(x.ReservationStateVersion); yield return x.SnapshotId; yield return x.SnapshotDigest;
        yield return IntValue(x.PolicyRevision); yield return IntValue(x.ConfigurationRevision); yield return x.DecisionDigest;
        yield return x.RequestDigest;
    }

    private static IEnumerable<string> ScopeValues(BcReservationReceiptScopeV1 x)
    {
        yield return GuidValue(x.AccountId); yield return x.Environment; yield return GuidValue(x.DealId);
        yield return IntValue(x.DealGeneration); yield return IntValue(x.StrategyRevision);
        yield return GuidValue(x.BIntentId); yield return x.ClientOrderId;
    }

    private static byte[] Encode(IEnumerable<string> fields)
    {
        using var output = new MemoryStream();
        Span<byte> length = stackalloc byte[sizeof(uint)];
        foreach (var field in fields)
        {
            var value = StrictUtf8.GetBytes(field ?? throw new InvalidDataException("Canonical receipt fields cannot be null."));
            BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)value.Length));
            output.Write(length);
            output.Write(value);
        }
        return output.ToArray();
    }

    private static string GuidValue(Guid value) => value.ToString("D", CultureInfo.InvariantCulture).ToLowerInvariant();
    private static string IntValue(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Sha256(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool FixedHexEquals(string left, string right) =>
        IsDigest(left) && IsDigest(right) && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));
}
