using System.Security.Cryptography;
using System.Text.Json;
using FourCommas.Domain.Trading;

namespace FourCommas.OfflineIntegration;

public enum SyntheticO2CommitmentState { Planned, Reserved, Pending, PartiallyFilled, Filled, Unknown }

/// <summary>One uniquely identified synthetic deal/order obligation. UNKNOWN retains its full planned quote.</summary>
public sealed record SyntheticO2Commitment(string Identity, Guid DealId, string QuoteNotional,
    SyntheticO2CommitmentState State);

/// <summary>Complete, revision-bound commitment set for the isolated local synthetic account.</summary>
public sealed record SyntheticO2CommitmentSnapshot(string AccountScope, string Environment, int Revision,
    string DrawdownConsumed, bool Complete, string SourceSetId,
    IReadOnlyList<SyntheticO2Commitment> Commitments, string Digest);

/// <summary>
/// Versioned FC-D05 synthetic fixture. The loss components are the existing bounded-downside-v1
/// amounts normalized to 100 USDT and applied to every configured plan order and exposure prefix.
/// This fixture has no production or external-account authority.
/// </summary>
public static class SyntheticO2RiskFixture
{
    public const string FixtureId = "r7-o2-full-dca-v1";
    public const string CommitmentSourceSetId = "r7-local-synthetic-deals-and-c-orders-v1";
    public const int ProfileRevision = 1;
    public const int TerminalHorizonHours = 24;
    public const int ExitDelayBoundSeconds = 30;
    public const int ReconciliationDelayBoundSeconds = 30;
    public const string Budget = "1000";
    public const string StressCashReserve = "25";
    public const string CashReserve = "25";
    public const string AvailableMargin = "1000";
    public const string RequiredMargin = "50";
    public const string DrawdownConsumed = "0";
    public const string LossNotionalBaseline = "100";

    private static readonly IReadOnlyDictionary<RiskCostCategory, string> BaselineLossComponents =
        new Dictionary<RiskCostCategory, string>
        {
            [RiskCostCategory.AdversePriceLoss] = "3",
            [RiskCostCategory.Slippage] = "0.5",
            [RiskCostCategory.ResidualGap] = "0.5",
            [RiskCostCategory.TradingFees] = "0.5",
            [RiskCostCategory.Funding] = "0",
            [RiskCostCategory.LiquidationCost] = "0.5",
            [RiskCostCategory.MaintenanceMarginShortfall] = "0"
        };

    public static SyntheticO2CommitmentSnapshot CreateCommitmentSnapshot(string accountScope,
        string environment, int revision, string drawdownConsumed,
        IReadOnlyList<SyntheticO2Commitment> commitments, bool complete = true,
        string sourceSetId = CommitmentSourceSetId)
    {
        ArgumentNullException.ThrowIfNull(commitments);
        var snapshot = new SyntheticO2CommitmentSnapshot(accountScope, environment, revision,
            drawdownConsumed, complete, sourceSetId, commitments.ToArray(), string.Empty);
        return snapshot with { Digest = ComputeCommitmentSnapshotDigest(snapshot) };
    }

    public static string ComputeCommitmentSnapshotDigest(SyntheticO2CommitmentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var canonical = snapshot with
        {
            Commitments = (snapshot.Commitments ?? []).OrderBy(x => x.Identity, StringComparer.Ordinal).ToArray(),
            Digest = string.Empty
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical))).ToLowerInvariant();
    }

    internal static IReadOnlyList<RiskScenarioInput> CreateScenarios(DcaPlan plan, string planDigest)
    {
        var scenarios = new List<RiskScenarioInput>(plan.Orders.Count * 2);
        var branches = new[] { "bounded-exit", "liquidation" };
        for (var prefix = 0; prefix < plan.Orders.Count; prefix++)
        {
            foreach (var branch in branches)
            {
                var id = $"fill-prefix-{prefix}-{branch}";
                var components = BaselineLossComponents.OrderBy(x => x.Key).Select(x => new RiskCostComponent(
                    $"{FixtureId}:{id}:{x.Key}", x.Key,
                    ExactRational.Parse(x.Value) * plan.RequiredQuoteNotional / ExactRational.Parse(LossNotionalBaseline),
                    "USDT", $"{FixtureId}:bounded-downside-v1-per-100-USDT")).ToArray();
                var pathDigest = Digest(string.Join("|", FixtureId, planDigest, id,
                    "all-configured-order-prefixes", "pending-remainder-retained", "partial-fill-covered-by-full-order-obligation"));
                scenarios.Add(new RiskScenarioInput(id, components, pathDigest));
            }
        }
        return scenarios.AsReadOnly();
    }

    public static string ComputePlanDigest(DcaPlan plan) => Digest(string.Join("\n",
        FixtureId,
        plan.AveragingOrderCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
        plan.RequiredQuoteNotional.Numerator.ToString(System.Globalization.CultureInfo.InvariantCulture),
        plan.RequiredQuoteNotional.Denominator.ToString(System.Globalization.CultureInfo.InvariantCulture),
        string.Join("\n", plan.Orders.Select(order => string.Join("|", order.Index, order.IsBase,
            order.Price.Numerator, order.Price.Denominator, order.CoinQuantity.Numerator,
            order.CoinQuantity.Denominator, order.QuoteNotional.Numerator, order.QuoteNotional.Denominator)))));

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
