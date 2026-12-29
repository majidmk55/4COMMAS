namespace FourCommas.Domain.Trading;

public enum OrderMinimumEvidence { OwnerReportedSymbolValue, OwnerDefaultForUnlistedSymbol }

/// <summary>
/// Internal planning floor. Owner-reported/UI values take precedence by canonical Futures symbol;
/// this is not a WEEX V3 verified order contract or permission to submit an order.
/// </summary>
public sealed record DcaOrderMinimumPolicy(string Symbol, ExactRational MinimumNotional,
    ExactRational? MaximumCalibrationCandidate, OrderMinimumEvidence Evidence, bool VenueVerified);

public static class DcaOrderMinimumPolicies
{
    private static readonly ExactRational DefaultMinimum = ExactRational.FromInteger(10);
    private static readonly ExactRational UnlistedCalibrationCeiling = ExactRational.FromInteger(14);
    private static readonly IReadOnlyDictionary<string, ExactRational> OwnerReportedMinimums =
        new Dictionary<string, ExactRational>(StringComparer.Ordinal)
        {
            ["BTCUSDT"] = ExactRational.Parse("7.5"),
            ["ETHUSDT"] = ExactRational.Parse("2.1"),
            ["ZECUSDT"] = ExactRational.Parse("115.4"),
            ["PEPEUSDT"] = ExactRational.Parse("1"),
            ["NVDAUSDT"] = ExactRational.Parse("1.8"),
            ["SOLUSDT"] = ExactRational.Parse("8.5"),
            ["XRPUSDT"] = ExactRational.Parse("11"),
            ["AVAXUSDT"] = ExactRational.Parse("8.3"),
            ["SNDKUSDT"] = ExactRational.Parse("1"),
            ["MUUSDT"] = ExactRational.Parse("7.3")
        };

    public static DcaOrderMinimumPolicy Resolve(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            throw new DcaCalculationException("P_SYMBOL_REQUIRED", "A Futures symbol is required to resolve its order-notional floor.");

        var canonical = symbol.Trim().ToUpperInvariant();
        if (!canonical.EndsWith("USDT", StringComparison.Ordinal)) canonical += "USDT";
        if (OwnerReportedMinimums.TryGetValue(canonical, out var exactOwnerValue))
            return new DcaOrderMinimumPolicy(canonical, exactOwnerValue, null,
                OrderMinimumEvidence.OwnerReportedSymbolValue, false);

        return new DcaOrderMinimumPolicy(canonical, DefaultMinimum, UnlistedCalibrationCeiling,
            OrderMinimumEvidence.OwnerDefaultForUnlistedSymbol, false);
    }
}
