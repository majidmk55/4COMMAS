using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FourCommas.Domain.Trading;

namespace FourCommas.OfflineIntegration;

/// <summary>Host-configured synthetic admission source. Its fixed observations are test evidence only.</summary>
public sealed class SyntheticExecutionAuthority(Guid accountId, string accountScope, string environment,
    TimeProvider? clock = null)
{
    private const string ReferencePrice = "100";
    private const string ManagedBudget = "1000";
    private const string StressReserve = "25";
    private const string CashReserve = "25";
    private const string AvailableMargin = "1000";
    private const string RequiredMargin = "50";
    private const string ProfileId = "r3.3-controlled-synthetic-profile";
    private const int Revision = 1;
    private static readonly TimeSpan EvidenceLifetime = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    public string ReferencePriceValue => ReferencePrice;

    public sealed record AdmissionResult(bool Admitted, string Code, decimal BaseQuantity,
        decimal PlannedQuoteNotional, DcaRiskContractV2? RiskContract, RiskEvaluation? Evaluation,
        string SnapshotDigest, DateTimeOffset ObservedAtUtc);

    public AdmissionResult AdmitEntry(DcaExecutionScope scope, string plannedQuoteNotional)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var now = _clock.GetUtcNow();
        if (!scope.IsValid || scope.AccountId != accountId || scope.Environment != environment ||
            accountScope != scope.AccountId.ToString("N") || string.IsNullOrWhiteSpace(environment))
            return Reject("SYNTHETIC_AUTHORITY_SCOPE_MISMATCH", now);

        SyntheticSessionDNumericAdapter.Result numeric;
        try { numeric = SyntheticSessionDNumericAdapter.Divide(plannedQuoteNotional, ReferencePrice); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        { return Reject("SYNTHETIC_NUMERIC_INPUT_INVALID", now); }
        if (numeric.Status != "ExactResult" || numeric.Value is not > 0m || numeric.Coefficient is null || numeric.Scale is null)
            return Reject("SYNTHETIC_NUMERIC_NOT_EXACT_OR_REPRESENTABLE", now);

        ExactRational notional;
        ExactRational quantity;
        try
        {
            notional = ExactRational.Parse(plannedQuoteNotional);
            quantity = ExactRational.Parse(numeric.Value.Value.ToString(CultureInfo.InvariantCulture));
            if (notional <= ExactRational.Zero ||
                quantity * ExactRational.Parse(ReferencePrice) != notional)
                return Reject("SYNTHETIC_NUMERIC_BINDING_MISMATCH", now);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        { return Reject("SYNTHETIC_NUMERIC_INPUT_INVALID", now); }

        var profile = CreateProfile(scope);
        var scenarios = CreateScenario();
        var budget = ExactRational.Parse(ManagedBudget);
        var stress = ExactRational.Parse(StressReserve);
        var cash = ExactRational.Parse(CashReserve);
        var margin = ExactRational.Parse(AvailableMargin);
        var requiredMargin = ExactRational.Parse(RequiredMargin);
        var snapshotDigest = SnapshotDigest(scope, now, plannedQuoteNotional, numeric);
        RiskEvaluation evaluation;
        try
        {
            evaluation = FiniteRiskEvaluator.Admit(profile, budget, notional, "USDT", scenarios, [],
                new RiskCapacityEvidence(accountScope, environment, Revision,
                    $"r3.3-synthetic-{now.ToUnixTimeMilliseconds()}", snapshotDigest, true, "USDT",
                    stress, margin, requiredMargin));
        }
        catch (FinancialContractException ex)
        { return Reject(ex.Code, now, snapshotDigest); }

        if (evaluation.Status != RiskAdmissionStatus.SyntheticOnly || evaluation.ProductionEligible ||
            evaluation.WorstCaseLoss is null || evaluation.RemainingRiskAllowance is null || evaluation.UsableBudget is null)
            return new(false, evaluation.Reason ?? "SYNTHETIC_RISK_REJECTED", numeric.Value.Value,
                decimal.Parse(notional.ToCanonicalDecimal(), CultureInfo.InvariantCulture), null, evaluation, snapshotDigest, now);

        var values = new[]
        {
            Value(DcaRiskDimension.PlannedQuoteNotional, notional),
            Value(DcaRiskDimension.CandidateModeledLoss, evaluation.WorstCaseLoss.Value),
            Value(DcaRiskDimension.RemainingO2LossCapacity, evaluation.RemainingRiskAllowance.Value),
            Value(DcaRiskDimension.RequiredMargin, requiredMargin),
            Value(DcaRiskDimension.AvailableMargin, margin),
            Value(DcaRiskDimension.ProtectedFloor, FiniteRiskEvaluator.ProtectedBudgetFloor(budget)),
            Value(DcaRiskDimension.StressReserve, stress), Value(DcaRiskDimension.CashReserve, cash),
            Value(DcaRiskDimension.ManagedBudget, budget),
            new DcaRiskValue(DcaRiskDimension.ReferencePrice, ReferencePrice, "USDT_PER_BASE", "USDT")
        };
        var risk = new DcaRiskContractV2(2, nameof(SyntheticExecutionAuthority), scope.AccountId.ToString("N"),
            scope.Environment, scope.Key, $"synthetic-risk-{Guid.NewGuid():N}", Revision, now,
            now.Add(EvidenceLifetime), $"controlled-synthetic-profile:{ProfileId}:{snapshotDigest}", values, string.Empty);
        risk = risk with { Digest = DcaRiskContractV2.ComputeDigest(risk) };
        if (!risk.IsValid(scope, now, EvidenceLifetime))
            return Reject("SYNTHETIC_RISK_CONTRACT_INVALID", now, snapshotDigest);

        return new(true, "SYNTHETIC_ONLY", numeric.Value.Value,
            decimal.Parse(notional.ToCanonicalDecimal(), CultureInfo.InvariantCulture), risk, evaluation,
            snapshotDigest, now);
    }

    /// <summary>Evaluates one order against the whole configured LONG deal and a complete revisioned account snapshot.</summary>
    public AdmissionResult AdmitPlan(DcaExecutionScope scope, DcaPlan plan, DcaPlannedOrder candidateOrder,
        SyntheticO2CommitmentSnapshot commitments, int expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var now = _clock.GetUtcNow();
        if (!scope.IsValid || scope.AccountId != accountId || scope.Environment != "SYNTHETIC" ||
            environment != "SYNTHETIC" || accountScope != scope.AccountId.ToString("N"))
            return Reject("SYNTHETIC_O2_SCOPE_MISMATCH", now);
        if (!ValidPlan(plan, candidateOrder))
            return Reject("SYNTHETIC_O2_PLAN_OUTSIDE_ENVELOPE", now);
        if (commitments is null || commitments.AccountScope != accountScope ||
            commitments.Environment != "SYNTHETIC" || commitments.Revision < 1 ||
            expectedRevision < 1 || commitments.Revision != expectedRevision)
            return Reject("SYNTHETIC_O2_SNAPSHOT_STALE", now);
        var snapshotCommitments = commitments.Commitments;
        if (!commitments.Complete || commitments.SourceSetId != SyntheticO2RiskFixture.CommitmentSourceSetId ||
            snapshotCommitments is null || !IsSha256Digest(commitments.Digest) ||
            !string.Equals(commitments.Digest, SyntheticO2RiskFixture.ComputeCommitmentSnapshotDigest(commitments),
                StringComparison.Ordinal))
            return Reject("SYNTHETIC_O2_SNAPSHOT_INCOMPLETE", now);
        try
        {
            var ddConsumed = ExactRational.Parse(commitments.DrawdownConsumed);
            if (ddConsumed != ExactRational.Zero || ddConsumed.ToCanonicalDecimal() != commitments.DrawdownConsumed)
                return Reject("SYNTHETIC_O2_DD_CONSUMED_UNSUPPORTED", now, commitments.Digest);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        { return Reject("SYNTHETIC_O2_SNAPSHOT_INCOMPLETE", now, commitments.Digest); }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        var parsedCommitments = new List<(SyntheticO2Commitment Commitment, ExactRational Quote)>();
        var totalsByDeal = new Dictionary<Guid, ExactRational>();
        try
        {
            foreach (var item in snapshotCommitments)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Identity) || item.Identity.Contains('|') ||
                    item.DealId == Guid.Empty || !Enum.IsDefined(item.State) || !identities.Add(item.Identity))
                    return Reject("SYNTHETIC_O2_COMMITMENT_ID_CONFLICT", now, commitments.Digest);
                var quote = ExactRational.Parse(item.QuoteNotional);
                if (quote <= ExactRational.Zero || quote > ExactRational.Parse("200") ||
                    quote.ToCanonicalDecimal() != item.QuoteNotional)
                    return Reject("SYNTHETIC_O2_COMMITMENT_OUTSIDE_ENVELOPE", now, commitments.Digest);
                parsedCommitments.Add((item, quote));
                totalsByDeal[item.DealId] = totalsByDeal.TryGetValue(item.DealId, out var currentTotal)
                    ? currentTotal + quote : quote;
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        { return Reject("SYNTHETIC_O2_COMMITMENT_OUTSIDE_ENVELOPE", now, commitments.Digest); }

        if (totalsByDeal.Values.Any(total => total > ExactRational.Parse("200")) ||
            totalsByDeal.GetValueOrDefault(scope.DealId) > plan.RequiredQuoteNotional)
            return Reject("SYNTHETIC_O2_COMMITMENT_OUTSIDE_ENVELOPE", now, commitments.Digest);

        SyntheticSessionDNumericAdapter.Result numeric;
        try
        {
            numeric = SyntheticSessionDNumericAdapter.Divide(candidateOrder.QuoteNotional.ToCanonicalDecimal(),
                candidateOrder.Price.ToCanonicalDecimal());
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        { return Reject("SYNTHETIC_NUMERIC_INPUT_INVALID", now, commitments.Digest); }
        if (numeric.Status != "ExactResult" || numeric.Value is not > 0m || numeric.Coefficient is null || numeric.Scale is null)
            return Reject("SYNTHETIC_NUMERIC_NOT_EXACT_OR_REPRESENTABLE", now, commitments.Digest);

        ExactRational quantity;
        try
        {
            quantity = ExactRational.Parse(numeric.Value.Value.ToString(CultureInfo.InvariantCulture));
            if (quantity * candidateOrder.Price != candidateOrder.QuoteNotional)
                return Reject("SYNTHETIC_NUMERIC_BINDING_MISMATCH", now, commitments.Digest);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        { return Reject("SYNTHETIC_NUMERIC_INPUT_INVALID", now, commitments.Digest); }

        var planDigest = SyntheticO2RiskFixture.ComputePlanDigest(plan);
        var scenarios = SyntheticO2RiskFixture.CreateScenarios(plan, planDigest);
        var profile = CreatePlanProfile(scope, planDigest, scenarios);
        var openRisk = parsedCommitments.Where(x => x.Commitment.DealId != scope.DealId)
            .Select(x => new OpenRiskItem(x.Commitment.Identity,
                x.Quote * ExactRational.Parse("0.05"), "USDT", accountScope,
                SyntheticO2RiskFixture.ProfileRevision)).ToArray();
        var budget = ExactRational.Parse(SyntheticO2RiskFixture.Budget);
        var stress = ExactRational.Parse(SyntheticO2RiskFixture.StressCashReserve);
        var margin = ExactRational.Parse(SyntheticO2RiskFixture.AvailableMargin);
        var requiredMargin = ExactRational.Parse(SyntheticO2RiskFixture.RequiredMargin);
        var snapshotDigest = SyntheticO2RiskFixture.Digest(string.Join("|",
            SyntheticO2RiskFixture.FixtureId, scope.Key, now.ToString("O", CultureInfo.InvariantCulture),
            commitments.Digest, commitments.Revision, planDigest, candidateOrder.Index,
            candidateOrder.QuoteNotional.ToCanonicalDecimal(), candidateOrder.Price.ToCanonicalDecimal(),
            numeric.Coefficient, numeric.Scale));
        RiskEvaluation evaluation;
        try
        {
            evaluation = FiniteRiskEvaluator.Admit(profile, budget, plan.RequiredQuoteNotional, "USDT", scenarios,
                openRisk, new RiskCapacityEvidence(accountScope, "SYNTHETIC", profile.Revision,
                    $"r7-o2-{commitments.Revision}", snapshotDigest, true, "USDT", stress, margin, requiredMargin));
        }
        catch (FinancialContractException ex)
        { return Reject(ex.Code, now, snapshotDigest); }

        if (evaluation.Status != RiskAdmissionStatus.SyntheticOnly || evaluation.ProductionEligible ||
            evaluation.WorstCaseLoss is null || evaluation.RemainingRiskAllowance is null || evaluation.UsableBudget is null)
            return new(false, evaluation.Reason ?? "SYNTHETIC_RISK_REJECTED", numeric.Value.Value,
                decimal.Parse(candidateOrder.QuoteNotional.ToCanonicalDecimal(), CultureInfo.InvariantCulture),
                null, evaluation, snapshotDigest, now);

        evaluation = evaluation with
        {
            DominantScenarioIds = scenarios.Select(x => x.ScenarioId).Order(StringComparer.Ordinal).ToArray()
        };

        var cashReserve = ExactRational.Parse(SyntheticO2RiskFixture.CashReserve);
        var values = new[]
        {
            Value(DcaRiskDimension.PlannedQuoteNotional, candidateOrder.QuoteNotional),
            Value(DcaRiskDimension.CandidateModeledLoss, evaluation.WorstCaseLoss.Value),
            Value(DcaRiskDimension.RemainingO2LossCapacity, evaluation.RemainingRiskAllowance.Value),
            Value(DcaRiskDimension.RequiredMargin, requiredMargin),
            Value(DcaRiskDimension.AvailableMargin, margin),
            Value(DcaRiskDimension.ProtectedFloor, FiniteRiskEvaluator.ProtectedBudgetFloor(budget)),
            Value(DcaRiskDimension.StressReserve, stress), Value(DcaRiskDimension.CashReserve, cashReserve),
            Value(DcaRiskDimension.ManagedBudget, budget),
            new DcaRiskValue(DcaRiskDimension.ReferencePrice, candidateOrder.Price.ToCanonicalDecimal(), "USDT_PER_BASE", "USDT")
        };
        var risk = new DcaRiskContractV2(2, nameof(SyntheticExecutionAuthority), scope.AccountId.ToString("N"),
            scope.Environment, scope.Key, $"r7-o2-{commitments.Revision}-{candidateOrder.Index}-{snapshotDigest[..12]}",
            profile.Revision, now, now.Add(EvidenceLifetime),
            $"controlled-synthetic-profile:{SyntheticO2RiskFixture.FixtureId}:{planDigest}:{snapshotDigest}",
            values, string.Empty);
        risk = risk with { Digest = DcaRiskContractV2.ComputeDigest(risk) };
        if (!risk.IsValid(scope, now, EvidenceLifetime))
            return Reject("SYNTHETIC_RISK_CONTRACT_INVALID", now, snapshotDigest);

        return new(true, "SYNTHETIC_ONLY", numeric.Value.Value,
            decimal.Parse(candidateOrder.QuoteNotional.ToCanonicalDecimal(), CultureInfo.InvariantCulture),
            risk, evaluation, snapshotDigest, now);
    }

    private AdmissionResult Reject(string code, DateTimeOffset now, string? digest = null) =>
        new(false, code, 0m, 0m, null, null, digest ?? Digest($"rejected|{accountId:N}|{environment}|{now:O}"), now);

    private RiskProfile CreateProfile(DcaExecutionScope scope)
    {
        var profileDigest = Digest($"{ProfileId}|{Revision}|{accountScope}|{environment}|{scope.Symbol}|USDT|synthetic-only");
        return new RiskProfile(ProfileId, Revision, accountScope, environment, scope.Symbol, ["bounded-downside-v1"],
            24, true, true, true, true, "Owner-authorized R3.3 isolated synthetic profile", profileDigest,
            true, ExitDelayBoundSeconds: 30, ReconciliationDelayBoundSeconds: 30,
            ProfileDigest: profileDigest, Currency: "USDT");
    }

    private static RiskProfile CreatePlanProfile(DcaExecutionScope scope, string planDigest,
        IReadOnlyList<RiskScenarioInput> scenarios)
    {
        var profileDigest = SyntheticO2RiskFixture.Digest(string.Join("|", SyntheticO2RiskFixture.FixtureId,
            SyntheticO2RiskFixture.ProfileRevision, scope.AccountId.ToString("N"), scope.Environment,
            scope.Symbol, planDigest, SyntheticO2RiskFixture.TerminalHorizonHours,
            SyntheticO2RiskFixture.ExitDelayBoundSeconds, SyntheticO2RiskFixture.ReconciliationDelayBoundSeconds));
        return new RiskProfile(SyntheticO2RiskFixture.FixtureId, SyntheticO2RiskFixture.ProfileRevision,
            scope.AccountId.ToString("N"), scope.Environment, scope.Symbol,
            scenarios.Select(x => x.ScenarioId).ToArray(),
            SyntheticO2RiskFixture.TerminalHorizonHours, true, true, true, true,
            "FC-D05 owner-approved isolated offline synthetic envelope", profileDigest, true,
            ExitDelayBoundSeconds: SyntheticO2RiskFixture.ExitDelayBoundSeconds,
            ReconciliationDelayBoundSeconds: SyntheticO2RiskFixture.ReconciliationDelayBoundSeconds,
            OpenExposurePopulationComplete: true, ProfileDigest: profileDigest, Currency: "USDT");
    }

    private static bool ValidPlan(DcaPlan plan, DcaPlannedOrder candidateOrder)
    {
        if (plan is null || candidateOrder is null || plan.Orders is null || plan.AveragingOrderCount is < 0 or > 29 ||
            plan.TotalOrderCount != plan.Orders.Count || plan.Orders.Count != plan.AveragingOrderCount + 1 ||
            plan.RequiredQuoteNotional <= ExactRational.Zero || plan.RequiredQuoteNotional > ExactRational.Parse("200") ||
            plan.Orders.Count == 0 || plan.Orders[0].Price != ExactRational.Parse("100")) return false;
        var sum = ExactRational.Zero;
        for (var index = 0; index < plan.Orders.Count; index++)
        {
            var order = plan.Orders[index];
            if (order.Index != index || order.IsBase != (index == 0) || order.Price <= ExactRational.Zero ||
                order.CoinQuantity <= ExactRational.Zero || order.QuoteNotional <= ExactRational.Zero ||
                order.CoinQuantity * order.Price != order.QuoteNotional) return false;
            sum += order.QuoteNotional;
        }
        return sum == plan.RequiredQuoteNotional &&
            plan.Orders.SingleOrDefault(x => x.Index == candidateOrder.Index) == candidateOrder;
    }

    private static bool IsSha256Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static IReadOnlyList<RiskScenarioInput> CreateScenario()
    {
        var amounts = new Dictionary<RiskCostCategory, string>
        {
            [RiskCostCategory.AdversePriceLoss] = "3",
            [RiskCostCategory.Slippage] = "0.5",
            [RiskCostCategory.ResidualGap] = "0.5",
            [RiskCostCategory.TradingFees] = "0.5",
            [RiskCostCategory.Funding] = "0",
            [RiskCostCategory.LiquidationCost] = "0.5",
            [RiskCostCategory.MaintenanceMarginShortfall] = "0"
        };
        var components = amounts.OrderBy(x => x.Key).Select(x => new RiskCostComponent(
            $"r3.3-{x.Key}", x.Key, ExactRational.Parse(x.Value), "USDT", "synthetic-controlled-source-v1")).ToArray();
        var path = Digest("bounded-downside-v1|initial-fill|one-averaging-fill|bounded-exit|USDT");
        return [new RiskScenarioInput("bounded-downside-v1", components, path)];
    }

    private static DcaRiskValue Value(DcaRiskDimension dimension, ExactRational value) =>
        new(dimension, value.ToCanonicalDecimal(), "USDT", "USDT");

    private string SnapshotDigest(DcaExecutionScope scope, DateTimeOffset observedAtUtc,
        string requestedNotional, SyntheticSessionDNumericAdapter.Result numeric) => Digest(string.Join("|",
        "r3.3-controlled-synthetic-snapshot-v1", scope.AccountId.ToString("N"), accountScope, environment,
        scope.Symbol, observedAtUtc.ToString("O", CultureInfo.InvariantCulture), ManagedBudget, StressReserve,
        CashReserve, AvailableMargin, RequiredMargin, ReferencePrice, requestedNotional, numeric.Coefficient, numeric.Scale));

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
