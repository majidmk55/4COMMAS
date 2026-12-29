using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace FourCommas.Domain.Trading;

// Values and evidence are synthetic until an independently controlled authority verifies them.
public enum DcaRiskDimension { PlannedQuoteNotional, CandidateModeledLoss, RemainingO2LossCapacity, RequiredMargin, AvailableMargin, ProtectedFloor, StressReserve, CashReserve, ManagedBudget, ReferencePrice }
public sealed record DcaRiskValue(DcaRiskDimension Dimension, string ExactAmount, string Unit, string Currency);
public sealed record DcaRiskContractV2(int Version, string Producer, string AccountScope, string Environment,
    string ScopeKey, string ObservationId, int Revision, DateTimeOffset ObservedAtUtc,
    DateTimeOffset ValidUntilUtc, string Provenance, IReadOnlyList<DcaRiskValue> Values, string Digest)
{
    public static string ComputeDigest(DcaRiskContractV2 value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value with { Digest = "" }))).ToLowerInvariant();

    public bool IsValid(DcaExecutionScope scope, DateTimeOffset now, TimeSpan maximumAge)
    {
        if (Version != 2 || scope is null || AccountScope != scope.AccountId.ToString("N") ||
            Environment != scope.Environment || ScopeKey != scope.Key || string.IsNullOrWhiteSpace(Producer) ||
            string.IsNullOrWhiteSpace(ObservationId) || string.IsNullOrWhiteSpace(Provenance) || Revision <= 0 ||
            ObservedAtUtc.Offset != TimeSpan.Zero || ValidUntilUtc.Offset != TimeSpan.Zero || now.Offset != TimeSpan.Zero ||
            ObservedAtUtc > now || now - ObservedAtUtc > maximumAge || ValidUntilUtc < now || ValidUntilUtc < ObservedAtUtc ||
            Values is null || Values.Count != Enum.GetValues<DcaRiskDimension>().Length ||
            Digest is not { Length: 64 } || Digest.Any(c => !Uri.IsHexDigit(c))) return false;
        try
        {
            if (!string.Equals(Digest, ComputeDigest(this), StringComparison.Ordinal)) return false;
            var amounts = new Dictionary<DcaRiskDimension, ExactRational>();
            foreach (var item in Values)
            {
                var requiredUnit = item?.Dimension == DcaRiskDimension.ReferencePrice ? "USDT_PER_BASE" : "USDT";
                if (item is null || !Enum.IsDefined(item.Dimension) || item.Unit != requiredUnit || item.Currency != "USDT" ||
                    string.IsNullOrEmpty(item.ExactAmount) || item.ExactAmount.Length > 40) return false;
                var amount = ExactRational.Parse(item.ExactAmount);
                if (amount.ToCanonicalDecimal() != item.ExactAmount || amount < ExactRational.Zero ||
                    !amounts.TryAdd(item.Dimension, amount)) return false;
            }
            var budget = amounts[DcaRiskDimension.ManagedBudget];
            var referencePrice = amounts[DcaRiskDimension.ReferencePrice];
            return budget > ExactRational.Zero && referencePrice > ExactRational.Zero &&
                amounts[DcaRiskDimension.PlannedQuoteNotional] > ExactRational.Zero &&
                amounts[DcaRiskDimension.PlannedQuoteNotional] <= ExactRational.Parse("200") &&
                amounts[DcaRiskDimension.CandidateModeledLoss] <= amounts[DcaRiskDimension.RemainingO2LossCapacity] &&
                amounts[DcaRiskDimension.RemainingO2LossCapacity] <= ExactRational.Parse("0.05") * budget &&
                amounts[DcaRiskDimension.ProtectedFloor] == FiniteRiskEvaluator.ProtectedBudgetFloor(budget) &&
                amounts[DcaRiskDimension.ProtectedFloor] + amounts[DcaRiskDimension.StressReserve] <= budget &&
                amounts[DcaRiskDimension.RequiredMargin] <= amounts[DcaRiskDimension.AvailableMargin];
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        { return false; }
    }

    public bool MapsBaseQuantityExactly(decimal baseQuantity)
    {
        if (baseQuantity <= 0 || Values is null) return false;
        try
        {
            var values = Values.ToDictionary(x => x.Dimension, x => ExactRational.Parse(x.ExactAmount));
            return values.TryGetValue(DcaRiskDimension.PlannedQuoteNotional, out var quote) &&
                values.TryGetValue(DcaRiskDimension.ReferencePrice, out var price) && price > ExactRational.Zero &&
                quote / price == ExactRational.Parse(baseQuantity.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        { return false; }
    }
}
