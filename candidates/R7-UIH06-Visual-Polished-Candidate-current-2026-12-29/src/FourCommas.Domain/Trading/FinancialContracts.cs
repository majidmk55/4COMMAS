using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FourCommas.Domain.Trading;

public enum FinancialDimension
{
    BaseQuantity,
    AccountBalance,
    AvailableBalance,
    QuoteNotional,
    ReservedCapital,
    PendingOrderCommitment,
    CrossMarginCommitment,
    ModeledWorstCaseLoss,
    RemainingRiskAllowance,
    TradingFee,
    Funding,
    RealizedPnl,
    UnrealizedPnl
}

public enum ArithmeticStatus { Exact, Inexact, Overflow, Unsupported }
public enum EvidenceValidity { Verified, Synthetic, Unknown, Invalid }

/// <summary>Provenance travels with a number. Synthetic evidence is useful for tests and can never be production eligible.</summary>
public sealed record FinancialEvidence(string ProducerId, string CalculationRevision, string AccountScope,
    string ExecutionScope, string SourceSnapshotId, string CanonicalDigest, ArithmeticStatus ArithmeticStatus,
    EvidenceValidity Validity, string ContractId, int ContractVersion, DateTimeOffset ProducedAtUtc);

/// <summary>Exact amount with an explicit economic dimension, asset/currency and evidence envelope.</summary>
public sealed record FinancialValue(ExactRational Amount, FinancialDimension Dimension, string Unit,
    string CurrencyOrAsset, FinancialEvidence Evidence)
{
    public static FinancialValue Create(string exactAmount, FinancialDimension dimension, string currencyOrAsset,
        FinancialEvidence evidence)
    {
        if (string.IsNullOrWhiteSpace(exactAmount))
            throw new FinancialContractException("NUMERIC_MALFORMED", "Financial amount is required.");
        ExactRational amount;
        try { amount = ExactRational.Parse(exactAmount); }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        { throw new FinancialContractException("NUMERIC_MALFORMED", "Financial amount is not a supported exact invariant decimal."); }
        Validate(dimension, currencyOrAsset, evidence);
        return new FinancialValue(amount, dimension, UnitFor(dimension), Normalize(currencyOrAsset), evidence);
    }

    public decimal ToDecimalExact()
    {
        string canonical;
        try { canonical = Amount.ToCanonicalDecimal(); }
        catch (InvalidOperationException ex) { throw new FinancialContractException("NUMERIC_NOT_REPRESENTABLE", ex.Message); }
        if (!decimal.TryParse(canonical, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value))
            throw new FinancialContractException("NUMERIC_NOT_REPRESENTABLE", "Exact amount is outside decimal range.");
        return value;
    }

    public void RequireCompatible(FinancialValue other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Dimension != other.Dimension || Unit != other.Unit)
            throw new FinancialContractException("DIMENSION_MISMATCH", "Financial dimensions and units must match exactly.");
        if (!string.Equals(CurrencyOrAsset, other.CurrencyOrAsset, StringComparison.Ordinal))
            throw new FinancialContractException("CURRENCY_MISMATCH", "Currency or asset mismatch; FX conversion is not implicit.");
        if (Evidence.ArithmeticStatus != ArithmeticStatus.Exact || other.Evidence.ArithmeticStatus != ArithmeticStatus.Exact)
            throw new FinancialContractException("ARITHMETIC_UNSUPPORTED", "Only exact arithmetic evidence is accepted.");
        if (Evidence.Validity is EvidenceValidity.Invalid or EvidenceValidity.Unknown ||
            other.Evidence.Validity is EvidenceValidity.Invalid or EvidenceValidity.Unknown)
            throw new FinancialContractException("EVIDENCE_INVALID", "Unknown or invalid evidence cannot cross a financial boundary.");
        if (Evidence.ProducerId != other.Evidence.ProducerId || Evidence.CalculationRevision != other.Evidence.CalculationRevision ||
            Evidence.AccountScope != other.Evidence.AccountScope || Evidence.ExecutionScope != other.Evidence.ExecutionScope ||
            Evidence.SourceSnapshotId != other.Evidence.SourceSnapshotId || Evidence.CanonicalDigest != other.Evidence.CanonicalDigest ||
            Evidence.ContractId != other.Evidence.ContractId || Evidence.ContractVersion != other.Evidence.ContractVersion)
            throw new FinancialContractException("EVIDENCE_CONFLICT", "Producer, revision, scope, source or digest differs.");
    }

    private static void Validate(FinancialDimension dimension, string currencyOrAsset, FinancialEvidence evidence)
    {
        if (!Enum.IsDefined(dimension) || string.IsNullOrWhiteSpace(currencyOrAsset) || currencyOrAsset.Length > 16 ||
            currencyOrAsset.Any(char.IsWhiteSpace))
            throw new FinancialContractException("FINANCIAL_FIELD_INVALID", "A valid dimension and currency or asset are required.");
        ArgumentNullException.ThrowIfNull(evidence);
        if (string.IsNullOrWhiteSpace(evidence.ProducerId) || string.IsNullOrWhiteSpace(evidence.CalculationRevision) ||
            string.IsNullOrWhiteSpace(evidence.AccountScope) || string.IsNullOrWhiteSpace(evidence.ExecutionScope) ||
            string.IsNullOrWhiteSpace(evidence.SourceSnapshotId) || !IsSha256(evidence.CanonicalDigest) ||
            string.IsNullOrWhiteSpace(evidence.ContractId) || evidence.ContractVersion < 1 ||
            evidence.ProducedAtUtc.Offset != TimeSpan.Zero || !Enum.IsDefined(evidence.ArithmeticStatus) || !Enum.IsDefined(evidence.Validity))
            throw new FinancialContractException("EVIDENCE_INCOMPLETE", "Producer, revision, scope, source digest, version and UTC time are required.");
        if (evidence.ArithmeticStatus != ArithmeticStatus.Exact)
            throw new FinancialContractException("ARITHMETIC_UNSUPPORTED", "Only exact arithmetic is permitted at this boundary.");
        if (evidence.Validity is EvidenceValidity.Invalid or EvidenceValidity.Unknown)
            throw new FinancialContractException("EVIDENCE_INVALID", "Evidence is unknown or invalid.");
    }

    private static string UnitFor(FinancialDimension dimension) => dimension switch
    {
        FinancialDimension.BaseQuantity => "asset",
        FinancialDimension.AccountBalance or FinancialDimension.AvailableBalance or FinancialDimension.QuoteNotional or
            FinancialDimension.ReservedCapital or FinancialDimension.PendingOrderCommitment or FinancialDimension.CrossMarginCommitment or FinancialDimension.ModeledWorstCaseLoss or
            FinancialDimension.RemainingRiskAllowance or FinancialDimension.TradingFee or FinancialDimension.Funding or
            FinancialDimension.RealizedPnl or FinancialDimension.UnrealizedPnl => "currency",
        _ => throw new FinancialContractException("DIMENSION_UNKNOWN", "Unsupported financial dimension.")
    };

    private static string Normalize(string value) => value.Trim().ToUpperInvariant();
    internal static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}

public sealed class FinancialContractException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed record LegacyFinancialField(string Name, string Value, FinancialDimension? ProvenDimension,
    string? CurrencyOrAsset, FinancialEvidence? Evidence);

/// <summary>Quarantines legacy fields until their economic dimension and evidence are explicitly established.</summary>
public static class B04LegacyFieldAdapter
{
    public static FinancialValue Adapt(LegacyFinancialField legacy, FinancialDimension expectedDimension, string expectedCurrency)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        if (legacy.ProvenDimension is null || legacy.CurrencyOrAsset is null || legacy.Evidence is null)
            throw new FinancialContractException("LEGACY_FINANCIAL_SEMANTICS_UNPROVEN", "Legacy value lacks proven dimension, currency or evidence and is quarantined.");
        if (legacy.ProvenDimension != expectedDimension || !string.Equals(legacy.CurrencyOrAsset.Trim(), expectedCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new FinancialContractException("LEGACY_FINANCIAL_SEMANTICS_MISMATCH", "Legacy value does not match the explicitly requested dimension and currency.");
        return FinancialValue.Create(legacy.Value, expectedDimension, legacy.CurrencyOrAsset, legacy.Evidence);
    }
}

public enum RiskAdmissionStatus { SyntheticOnly, Rejected, Inconclusive }

/// <summary>Finite, scoped calibration envelope. A synthetic profile never authorizes production.</summary>
public sealed record RiskProfile(string ProfileId, int Revision, string AccountScope, string Environment,
    string Instrument, IReadOnlyList<string> RequiredScenarioIds, int? TerminalHorizonHours,
    bool InitialAndAveragingFillPrefixesDefined, bool ExitAssumptionsDefined, bool DepthAndGapBoundsDefined,
    bool FeesFundingAndLiquidationDefined, string CalibrationProvenance, string InputDigest,
    bool SyntheticOnly, string MarginMode = "Cross", int Leverage = 1,
    int ExitDelayBoundSeconds = 0, int ReconciliationDelayBoundSeconds = 0,
    bool OpenExposurePopulationComplete = true, string? ProfileDigest = null,
    string Currency = "USDT");

public enum RiskCostCategory { AdversePriceLoss, Slippage, ResidualGap, TradingFees, Funding,
    LiquidationCost, MaintenanceMarginShortfall }
public sealed record RiskCostComponent(string Identity, RiskCostCategory Category, ExactRational Amount,
    string Currency, string SourceReference);
/// <summary>Each scenario aggregates exactly one component per cost category; funding remains signed.</summary>
public sealed record RiskScenarioInput(string ScenarioId, IReadOnlyList<RiskCostComponent> Components,
    string PathDigest);
public sealed record OpenRiskItem(string Identity, ExactRational WorstCaseLoss, string Currency = "USDT",
    string AccountScope = "acct-1", int ProfileRevision = 1);
public sealed record RiskEvaluation(RiskAdmissionStatus Status, ExactRational? WorstCaseLoss,
    IReadOnlyList<string> DominantScenarioIds, bool ProductionEligible, string? Reason,
    string? ProfileId = null, int? ProfileRevision = null, string? AccountScope = null,
    string? Environment = null, string? Instrument = null, string? Currency = null,
    string? ProfileDigest = null, string? ScenarioSetDigest = null,
    ExactRational? RemainingRiskAllowance = null, ExactRational? UsableBudget = null);
public sealed record RiskCapacityEvidence(string AccountScope, string Environment, int ProfileRevision,
    string SnapshotId, string SnapshotDigest, bool Complete, string Currency,
    ExactRational StressCashReserve, ExactRational AvailableMargin, ExactRational RequiredMargin);

public static class FiniteRiskEvaluator
{
    public static ExactRational ProtectedBudgetFloor(ExactRational managedBudget)
    {
        if (managedBudget <= ExactRational.Zero)
            throw new FinancialContractException("BUDGET_INVALID", "Managed budget must be positive.");
        return ExactRational.Parse("0.10") * managedBudget;
    }

    public static RiskEvaluation Evaluate(RiskProfile profile, ExactRational budget,
        IReadOnlyList<RiskScenarioInput> scenarios, IReadOnlyList<OpenRiskItem> openRisk)
    {
        ValidateProfile(profile);
        if (budget <= ExactRational.Zero || scenarios is null || openRisk is null)
            throw new FinancialContractException("RISK_INPUT_INVALID", "Budget must be positive and scenario inputs present.");
        if (!profile.OpenExposurePopulationComplete)
            throw new FinancialContractException("OPEN_RISK_INCOMPLETE", "Open exposure population is incomplete.");
        ValidateOpenRisk(profile, openRisk);
        var scenarioIds = new HashSet<string>(StringComparer.Ordinal);
        var totals = new List<(string Id, ExactRational Loss)>();
        foreach (var scenario in scenarios)
        {
            if (string.IsNullOrWhiteSpace(scenario.ScenarioId) || !scenarioIds.Add(scenario.ScenarioId))
                throw new FinancialContractException("SCENARIO_ID_CONFLICT", "Scenario identities must be nonempty and unique.");
            if (!FinancialValue.IsSha256(scenario.PathDigest) || scenario.Components is null ||
                scenario.Components.Count != Enum.GetValues<RiskCostCategory>().Length ||
                scenario.Components.Select(c => c.Category).Distinct().Count() != Enum.GetValues<RiskCostCategory>().Length ||
                scenario.Components.Any(c => !Enum.IsDefined(c.Category) || string.IsNullOrWhiteSpace(c.Identity) ||
                    string.IsNullOrWhiteSpace(c.SourceReference) || c.Currency != profile.Currency ||
                    (c.Category != RiskCostCategory.Funding && c.Amount < ExactRational.Zero)) ||
                scenario.Components.Select(c => c.Identity).Distinct(StringComparer.Ordinal).Count() != scenario.Components.Count)
                throw new FinancialContractException("RISK_COMPONENT_ID_CONFLICT", "Scenario requires one uniquely identified, scoped component per cost category and a valid path digest.");
            totals.Add((scenario.ScenarioId, scenario.Components.Aggregate(ExactRational.Zero,
                (sum, component) => sum + component.Amount)));
        }
        if (totals.Any(x => x.Loss < ExactRational.Zero))
            throw new FinancialContractException("RISK_NEGATIVE_TOTAL", "A modeled worst-case loss cannot be negative.");
        if (!scenarioIds.SetEquals(profile.RequiredScenarioIds))
            throw new FinancialContractException("RISK_SCENARIO_SET_MISMATCH", "Scenario inputs must exactly match the versioned profile scenario set.");
        var maximum = totals.Max(x => x.Loss);
        var dominant = totals.Where(x => x.Loss == maximum).Select(x => x.Id).Order(StringComparer.Ordinal).ToArray();
        var scenarioSetDigest = FinancialContractDigests.Digest(string.Join("\n", new[] { profile.ProfileId, profile.Revision.ToString(CultureInfo.InvariantCulture),
            profile.AccountScope, profile.Environment, profile.Instrument, profile.Currency, profile.ProfileDigest!, profile.InputDigest }
            .Concat(scenarios.OrderBy(s => s.ScenarioId, StringComparer.Ordinal).SelectMany(s => new[]
            {
                $"scenario|{s.ScenarioId}|{s.PathDigest.ToLowerInvariant()}",
                string.Join("\n", s.Components.OrderBy(c => c.Category).ThenBy(c => c.Identity, StringComparer.Ordinal)
                    .Select(c => string.Join("|", c.Category, c.Identity, c.Amount.Numerator.ToString(CultureInfo.InvariantCulture),
                        c.Amount.Denominator.ToString(CultureInfo.InvariantCulture), c.Currency, c.SourceReference)))
            }))));
        return new RiskEvaluation(RiskAdmissionStatus.SyntheticOnly, maximum, dominant, false,
            "SYNTHETIC_PROFILE_DISABLED_FOR_PRODUCTION", profile.ProfileId, profile.Revision, profile.AccountScope,
            profile.Environment, profile.Instrument, profile.Currency, profile.ProfileDigest, scenarioSetDigest);
    }

    public static RiskEvaluation Admit(RiskProfile profile, ExactRational managedBudget,
        ExactRational plannedQuoteNotional, string plannedQuoteNotionalCurrency,
        IReadOnlyList<RiskScenarioInput> candidateScenarios, IReadOnlyList<OpenRiskItem> openRisk,
        RiskCapacityEvidence? capacity = null)
    {
        ValidateProfile(profile);
        if (managedBudget <= ExactRational.Zero || plannedQuoteNotional < ExactRational.Zero ||
            candidateScenarios is null || openRisk is null)
            throw new FinancialContractException("RISK_INPUT_INVALID", "Risk values must be finite and nonnegative.");
        if (!string.Equals(profile.Currency, "USDT", StringComparison.Ordinal) ||
            !string.Equals(plannedQuoteNotionalCurrency, "USDT", StringComparison.OrdinalIgnoreCase))
            throw new FinancialContractException("RISK_CURRENCY_MISMATCH", "O-2 budget and the separate planned-notional cap are denominated in USDT.");
        if (plannedQuoteNotional > ExactRational.Parse("200"))
            return new RiskEvaluation(RiskAdmissionStatus.Rejected, null, [], false, "PLANNED_NOTIONAL_CAP_200_USDT");
        ValidateOpenRisk(profile, openRisk);
        var candidateRisk = Evaluate(profile, managedBudget, candidateScenarios, openRisk);
        if (candidateRisk.WorstCaseLoss is null || !FinancialValue.IsSha256(candidateRisk.ScenarioSetDigest))
            return new RiskEvaluation(RiskAdmissionStatus.Inconclusive, candidateRisk.WorstCaseLoss, [], false,
                "CANDIDATE_RISK_EVIDENCE_INCOMPLETE");
        var openTotal = openRisk.Aggregate(ExactRational.Zero, (sum, item) => sum + item.WorstCaseLoss);
        var allowance = ExactRational.Parse("0.05") * managedBudget - openTotal;
        if (candidateRisk.WorstCaseLoss.Value > allowance)
            return new RiskEvaluation(RiskAdmissionStatus.Rejected, candidateRisk.WorstCaseLoss, [], false, "O2_ALLOWANCE_EXCEEDED",
                RemainingRiskAllowance: allowance);
        if (capacity is null || !capacity.Complete)
            return new RiskEvaluation(RiskAdmissionStatus.Inconclusive, candidateRisk.WorstCaseLoss, [], false,
                "CAPACITY_EVIDENCE_INCOMPLETE", RemainingRiskAllowance: allowance);
        if (string.IsNullOrWhiteSpace(capacity.AccountScope) || capacity.AccountScope != profile.AccountScope ||
            capacity.Environment != profile.Environment || capacity.ProfileRevision != profile.Revision ||
            string.IsNullOrWhiteSpace(capacity.SnapshotId) || !FinancialValue.IsSha256(capacity.SnapshotDigest) ||
            capacity.Currency != "USDT" || capacity.StressCashReserve < ExactRational.Zero ||
            capacity.AvailableMargin < ExactRational.Zero || capacity.RequiredMargin < ExactRational.Zero)
            throw new FinancialContractException("RISK_CAPACITY_EVIDENCE_INVALID", "Capacity evidence must be complete, digest-bound, scoped, version-matched and nonnegative.");
        var usableBudget = managedBudget - ProtectedBudgetFloor(managedBudget) - capacity.StressCashReserve;
        var nonnegativeUsableBudget = usableBudget < ExactRational.Zero ? ExactRational.Zero : usableBudget;
        if (usableBudget < ExactRational.Zero)
            return new RiskEvaluation(RiskAdmissionStatus.Rejected, candidateRisk.WorstCaseLoss, [], false,
                "PROTECTED_BUDGET_OR_STRESS_RESERVE_EXCEEDED", RemainingRiskAllowance: allowance,
                UsableBudget: nonnegativeUsableBudget);
        if (capacity.AvailableMargin < capacity.RequiredMargin)
            return new RiskEvaluation(RiskAdmissionStatus.Rejected, candidateRisk.WorstCaseLoss, [], false,
                "AVAILABLE_MARGIN_BELOW_REQUIRED", RemainingRiskAllowance: allowance, UsableBudget: nonnegativeUsableBudget);
        // Passing this exact synthetic predicate is not a production authorization.
        return new RiskEvaluation(RiskAdmissionStatus.SyntheticOnly, candidateRisk.WorstCaseLoss, [], false,
            "SYNTHETIC_PROFILE_DISABLED_FOR_PRODUCTION", profile.ProfileId, profile.Revision, profile.AccountScope,
            profile.Environment, profile.Instrument, profile.Currency, profile.ProfileDigest,
            candidateRisk.ScenarioSetDigest, allowance, nonnegativeUsableBudget);
    }

    private static void ValidateProfile(RiskProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.ProfileId) || profile.Revision < 1 ||
            string.IsNullOrWhiteSpace(profile.AccountScope) || string.IsNullOrWhiteSpace(profile.Environment) ||
            string.IsNullOrWhiteSpace(profile.Instrument) || profile.RequiredScenarioIds is null || profile.RequiredScenarioIds.Count == 0 ||
            profile.RequiredScenarioIds.Any(string.IsNullOrWhiteSpace) || profile.RequiredScenarioIds.Distinct(StringComparer.Ordinal).Count() != profile.RequiredScenarioIds.Count ||
            profile.TerminalHorizonHours is null or <= 0 || !profile.InitialAndAveragingFillPrefixesDefined ||
            !profile.ExitAssumptionsDefined || !profile.DepthAndGapBoundsDefined || !profile.FeesFundingAndLiquidationDefined ||
            string.IsNullOrWhiteSpace(profile.CalibrationProvenance) || !FinancialValue.IsSha256(profile.InputDigest) ||
            profile.ProfileDigest is null || !FinancialValue.IsSha256(profile.ProfileDigest) ||
            !string.Equals(profile.Currency, "USDT", StringComparison.Ordinal) ||
            profile.MarginMode is not ("Cross" or "Isolated") ||
            profile.Leverage < 1 || profile.ExitDelayBoundSeconds <= 0 || profile.ReconciliationDelayBoundSeconds <= 0)
            throw new FinancialContractException("RISK_PROFILE_INCOMPLETE", "Risk profile is incomplete, ambiguous or unbounded.");
        if (!profile.SyntheticOnly)
            throw new FinancialContractException("RISK_PROFILE_NOT_AUTHORIZED", "Production calibration and activation require a separate release gate.");
    }

    private static void ValidateOpenRisk(RiskProfile profile, IReadOnlyList<OpenRiskItem> openRisk)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in openRisk)
        {
            if (string.IsNullOrWhiteSpace(item.Identity) || !ids.Add(item.Identity))
                throw new FinancialContractException("OPEN_RISK_ID_CONFLICT", "Open risk item identities must be nonempty and unique.");
            if (item.WorstCaseLoss < ExactRational.Zero)
                throw new FinancialContractException("OPEN_RISK_INVALID", "Open worst-case loss must be nonnegative.");
            if (item.Currency != profile.Currency || item.AccountScope != profile.AccountScope || item.ProfileRevision != profile.Revision)
                throw new FinancialContractException("OPEN_RISK_SCOPE_MISMATCH", "Open risk must use the same account, currency and calibration revision.");
        }
    }
}

public enum AccountSourceFamily { Balance, AccountConfiguration, Positions, Orders, ConditionalOrders, TrailingOrders,
    ManualExposure, ExternalExposure, CrossMargin, Fees, Funding }
public enum SnapshotCoherence { SyntheticCoherent, Inconclusive }

public sealed record AccountSourceObservation(AccountSourceFamily Family, string ResponseId, string SourceRevision,
    string PayloadDigest, string AccountScope, string Environment, DateTimeOffset ObservedAtUtc,
    long? Sequence, int ExposureCount, IReadOnlyList<string> PositionIds, IReadOnlyList<string> OrderIds,
    bool RecordsComplete = true, string? Instrument = null, IReadOnlyList<string>? ExposureIds = null);
public sealed record AccountSnapshotFixture(string AccountScope, string Environment, string CollateralCurrency,
    string Instrument, bool SyntheticOnly, IReadOnlyList<AccountSourceObservation> Sources, bool Reconnected = false,
    int LocalRevision = 1, IReadOnlyList<AccountSnapshotFact>? Facts = null);
public sealed record AccountSnapshotFact(AccountSourceFamily SourceFamily, string Identity,
    FinancialDimension Dimension, ExactRational Amount, string CurrencyOrAsset);
public sealed record LocalAccountSnapshot(string AccountScope, string Environment, string CollateralCurrency,
    string Instrument, DateTimeOffset CollectionStartedAtUtc, DateTimeOffset CollectionCompletedAtUtc,
    int LocalRevision, string CanonicalDigest, SnapshotCoherence Coherence, bool ProductionEligible,
    IReadOnlyList<AccountSourceObservation> Sources, IReadOnlyList<AccountSnapshotFact> Facts,
    ExactRational CrossMarginCommitment);

/// <summary>Assembles local observations; LocalRevision is not an issuer atomic snapshot watermark.</summary>
public static class LocalAccountSnapshotAssembler
{
    public static LocalAccountSnapshot Assemble(AccountSnapshotFixture fixture, DateTimeOffset nowUtc, TimeSpan maximumAge)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        if (nowUtc.Offset != TimeSpan.Zero || maximumAge <= TimeSpan.Zero || fixture.LocalRevision < 1 ||
            string.IsNullOrWhiteSpace(fixture.AccountScope) || string.IsNullOrWhiteSpace(fixture.Environment) ||
            string.IsNullOrWhiteSpace(fixture.CollateralCurrency) || string.IsNullOrWhiteSpace(fixture.Instrument) ||
            fixture.Sources is null || fixture.Reconnected || !fixture.SyntheticOnly)
            throw new FinancialContractException("SNAPSHOT_SCOPE_OR_STATE_INVALID", "Snapshot scope, UTC clock, revision and reconnect state must be valid.");
        var required = Enum.GetValues<AccountSourceFamily>();
        if (required.Any(f => fixture.Sources.All(s => s.Family != f)))
            throw new FinancialContractException("SNAPSHOT_SOURCE_MISSING", "A required account, order, exposure, cost or funding source is missing.");
        if (fixture.Sources.GroupBy(s => s.Family).Any(g => g.Count() != 1))
            throw new FinancialContractException("SNAPSHOT_SOURCE_CONFLICT", "Conflicting duplicate source-family responses are not accepted.");
        foreach (var source in fixture.Sources)
        {
            if (source.AccountScope != fixture.AccountScope || source.Environment != fixture.Environment)
                throw new FinancialContractException("SNAPSHOT_SCOPE_MISMATCH", "All endpoint evidence must match the requested account and environment.");
            if (!Enum.IsDefined(source.Family))
                throw new FinancialContractException("SNAPSHOT_SOURCE_UNKNOWN", "Unknown endpoint families are not accepted.");
            if ((source.Family is AccountSourceFamily.Positions or AccountSourceFamily.Orders or
                AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders) &&
                !string.Equals(source.Instrument, fixture.Instrument, StringComparison.OrdinalIgnoreCase))
                throw new FinancialContractException("SNAPSHOT_INSTRUMENT_MISMATCH", "Position and order records must match the requested instrument.");
            if (string.IsNullOrWhiteSpace(source.ResponseId) || string.IsNullOrWhiteSpace(source.SourceRevision) ||
                !FinancialValue.IsSha256(source.PayloadDigest) || source.ObservedAtUtc.Offset != TimeSpan.Zero ||
                source.ObservedAtUtc > nowUtc || nowUtc - source.ObservedAtUtc > maximumAge || source.ExposureCount < 0 ||
                !source.RecordsComplete || source.PositionIds is null || source.OrderIds is null || source.PositionIds.Any(string.IsNullOrWhiteSpace) ||
                source.OrderIds.Any(string.IsNullOrWhiteSpace))
                throw new FinancialContractException("SNAPSHOT_EVIDENCE_INVALID", "Source revision, digest, scope and fresh UTC timestamp are required.");
            if (source.Family is AccountSourceFamily.ManualExposure or AccountSourceFamily.ExternalExposure && source.ExposureCount < 0)
                throw new FinancialContractException("SNAPSHOT_EXPOSURE_INCOMPLETE", "Manual and External exposure counts must be present.");
        }
        var facts = fixture.Facts ?? [];
        var collateralCurrency = fixture.CollateralCurrency.Trim().ToUpperInvariant();
        if (facts.Any(f => !Enum.IsDefined(f.SourceFamily) || string.IsNullOrWhiteSpace(f.Identity) ||
                           !Enum.IsDefined(f.Dimension) || string.IsNullOrWhiteSpace(f.CurrencyOrAsset) ||
                           f.Amount < ExactRational.Zero && f.SourceFamily != AccountSourceFamily.Funding ||
                           !FactDimensionMatchesSource(f.SourceFamily, f.Dimension) ||
                           IsCollateralFact(f) && !string.Equals(f.CurrencyOrAsset.Trim(), collateralCurrency, StringComparison.OrdinalIgnoreCase)) ||
            facts.GroupBy(f => (f.SourceFamily, f.Identity)).Any(g => g.Count() > 1))
            throw new FinancialContractException("SNAPSHOT_FACT_INVALID", "Snapshot facts require unique identities, source-compatible dimensions, matching collateral currency where required, and exact nonnegative amounts.");
        if (!facts.Any(f => f.SourceFamily == AccountSourceFamily.Balance && f.Dimension == FinancialDimension.AccountBalance) ||
            !facts.Any(f => f.SourceFamily == AccountSourceFamily.Balance && f.Dimension == FinancialDimension.AvailableBalance) ||
            !facts.Any(f => f.SourceFamily == AccountSourceFamily.Balance && f.Dimension == FinancialDimension.ReservedCapital) ||
            !facts.Any(f => f.SourceFamily == AccountSourceFamily.CrossMargin && f.Dimension == FinancialDimension.CrossMarginCommitment) ||
            !facts.Any(f => f.SourceFamily == AccountSourceFamily.Fees) ||
            !facts.Any(f => f.SourceFamily == AccountSourceFamily.Funding))
            throw new FinancialContractException("SNAPSHOT_FACT_MISSING", "Balance, cross-margin, fee and funding amounts are mandatory.");
        foreach (var source in fixture.Sources)
        {
            if (source.Family == AccountSourceFamily.Positions && source.PositionIds.Any(id =>
                    !facts.Any(f => f.SourceFamily == AccountSourceFamily.Positions && f.Identity == id && f.Dimension == FinancialDimension.BaseQuantity)))
                throw new FinancialContractException("SNAPSHOT_POSITION_FACT_MISSING", "Each position requires a typed exact base quantity fact.");
            if ((source.Family is AccountSourceFamily.Orders or AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders) &&
                source.OrderIds.Any(id => !facts.Any(f => f.SourceFamily == source.Family && f.Identity == id &&
                    f.Dimension is FinancialDimension.QuoteNotional or FinancialDimension.PendingOrderCommitment)))
                throw new FinancialContractException("SNAPSHOT_ORDER_FACT_MISSING", "Each open order requires a typed exact commitment fact.");
            if ((source.Family is AccountSourceFamily.ManualExposure or AccountSourceFamily.ExternalExposure) &&
                (source.ExposureIds is null || source.ExposureIds.Count != source.ExposureCount || source.ExposureIds.Any(string.IsNullOrWhiteSpace) ||
                 source.ExposureIds.Any(id => !facts.Any(f => f.SourceFamily == source.Family && f.Identity == id))))
                throw new FinancialContractException("SNAPSHOT_EXPOSURE_INCOMPLETE", "Manual and External exposure populations require complete identities and typed facts.");
        }
        var ordered = fixture.Sources.OrderBy(s => s.Family).ThenBy(s => s.ResponseId, StringComparer.Ordinal).ToArray();
        if (ordered.Any(x => x.Family == AccountSourceFamily.Positions && x.PositionIds.Distinct(StringComparer.Ordinal).Count() != x.PositionIds.Count) ||
            ordered.Where(x => x.Family is AccountSourceFamily.Orders or AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders)
                .Any(x => x.OrderIds.Distinct(StringComparer.Ordinal).Count() != x.OrderIds.Count))
            throw new FinancialContractException("SNAPSHOT_RECORD_DUPLICATE", "Position and order records must be deduplicated before assembly.");
        var start = ordered.Min(s => s.ObservedAtUtc);
        var end = ordered.Max(s => s.ObservedAtUtc);
        var canonical = string.Join("\n", new[] { fixture.AccountScope, fixture.Environment,
            fixture.CollateralCurrency.Trim().ToUpperInvariant(), fixture.Instrument.Trim().ToUpperInvariant(),
            fixture.LocalRevision.ToString(CultureInfo.InvariantCulture) }.Concat(ordered.Select(s => string.Join("|",
                s.Family, s.ResponseId, s.SourceRevision, s.PayloadDigest.ToLowerInvariant(), s.AccountScope, s.Environment,
                s.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture), s.Sequence?.ToString(CultureInfo.InvariantCulture) ?? "-",
                s.ExposureCount.ToString(CultureInfo.InvariantCulture), s.ExposureIds is null ? "-" : string.Join(",", s.ExposureIds.Order(StringComparer.Ordinal)),
                string.Join(",", s.PositionIds.Order(StringComparer.Ordinal)),
                string.Join(",", s.OrderIds.Order(StringComparer.Ordinal)), s.Instrument ?? "-"))).Concat(facts.OrderBy(f => f.SourceFamily).ThenBy(f => f.Identity, StringComparer.Ordinal)
                    .Select(f => string.Join("|", f.SourceFamily, f.Identity, f.Dimension, f.Amount.ToCanonicalDecimal(), f.CurrencyOrAsset.Trim().ToUpperInvariant()))));
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return new LocalAccountSnapshot(fixture.AccountScope, fixture.Environment,
            fixture.CollateralCurrency.Trim().ToUpperInvariant(), fixture.Instrument.Trim().ToUpperInvariant(),
            start, end, fixture.LocalRevision, digest, SnapshotCoherence.SyntheticCoherent, false, ordered, facts.ToArray(),
            facts.Where(f => f.SourceFamily == AccountSourceFamily.CrossMargin && f.Dimension == FinancialDimension.CrossMarginCommitment)
                .Aggregate(ExactRational.Zero, (sum, fact) => sum + fact.Amount));
    }

    private static bool FactDimensionMatchesSource(AccountSourceFamily source, FinancialDimension dimension) => source switch
    {
        AccountSourceFamily.Balance => dimension is FinancialDimension.AccountBalance or FinancialDimension.AvailableBalance or FinancialDimension.ReservedCapital,
        AccountSourceFamily.Positions => dimension is FinancialDimension.BaseQuantity or FinancialDimension.UnrealizedPnl,
        AccountSourceFamily.Orders or AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders =>
            dimension is FinancialDimension.QuoteNotional or FinancialDimension.PendingOrderCommitment,
        AccountSourceFamily.ManualExposure or AccountSourceFamily.ExternalExposure =>
            dimension is FinancialDimension.BaseQuantity or FinancialDimension.QuoteNotional or FinancialDimension.PendingOrderCommitment or FinancialDimension.CrossMarginCommitment,
        AccountSourceFamily.CrossMargin => dimension == FinancialDimension.CrossMarginCommitment,
        AccountSourceFamily.Fees => dimension == FinancialDimension.TradingFee,
        AccountSourceFamily.Funding => dimension == FinancialDimension.Funding,
        _ => false
    };

    private static bool IsCollateralFact(AccountSnapshotFact fact) => fact.SourceFamily is AccountSourceFamily.Balance or
        AccountSourceFamily.CrossMargin || fact.SourceFamily is AccountSourceFamily.Orders or
        AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders &&
        fact.Dimension is FinancialDimension.QuoteNotional or FinancialDimension.PendingOrderCommitment;
}

public enum FinancialEventSource { Account, Orders, Fills, Position, Costs, History }
public enum FinancialEventCategory { Fill, TradingFee, Funding, RealizedPnl, Adjustment, SettlementCorrection }
public enum AttributionStatus { Resolved, Unresolved }
public enum LedgerAppendStatus { Added, ExactReplay, Conflict }
public enum SettlementReadiness { ReadySyntheticOnly, Blocked }
public enum FinancialRecoveryState { Prepared, Unknown, Reconciled, Conflicted }
public sealed record FinancialEvent(FinancialEventSource Source, string AccountScope, Guid DealId, string Environment,
    FinancialEventCategory Category, string EventIdentity, string SourceRevision, string SourceObservationId,
    string CanonicalPayload, string PayloadDigest, FinancialDimension Dimension, ExactRational Amount,
    string Currency, DateTimeOffset SourceObservedAtUtc, DateTimeOffset OccurredAtUtc, string? CorrectionOf,
    AttributionStatus Attribution, string ContractVersion);
public sealed record FinancialOperationRecovery(Guid IntentId, Guid OperationId, int ContractVersion,
    string RequestDigest, string AccountScope, string ExecutionScope, FinancialRecoveryState State,
    DateTimeOffset UpdatedAtUtc)
{
    public static FinancialOperationRecovery Create(Guid intentId, Guid operationId, int contractVersion,
        string requestDigest, string accountScope, string executionScope, FinancialRecoveryState state,
        DateTimeOffset updatedAtUtc)
    {
        if (intentId == Guid.Empty || operationId == Guid.Empty || contractVersion < 1 ||
            !FinancialValue.IsSha256(requestDigest) || string.IsNullOrWhiteSpace(accountScope) ||
            string.IsNullOrWhiteSpace(executionScope) || !Enum.IsDefined(state) || updatedAtUtc.Offset != TimeSpan.Zero)
            throw new FinancialContractException("FINANCIAL_RECOVERY_REFERENCE_INVALID", "Recovery reference requires stable IDs, contract version, request digest, scopes and UTC time.");
        return new FinancialOperationRecovery(intentId, operationId, contractVersion, requestDigest.ToLowerInvariant(),
            accountScope, executionScope, state, updatedAtUtc);
    }
}
public sealed record FinancialReceiptReference(Guid IntentId, Guid OperationId, string ReceiptId,
    int ContractVersion, string RequestDigest, string ReceiptDigest, string AccountScope, string ExecutionScope)
{
    public static FinancialReceiptReference Create(Guid intentId, Guid operationId, string receiptId,
        int contractVersion, string requestDigest, string receiptDigest, string accountScope, string executionScope)
    {
        if (intentId == Guid.Empty || operationId == Guid.Empty || string.IsNullOrWhiteSpace(receiptId) || contractVersion < 1 ||
            !FinancialValue.IsSha256(requestDigest) || !FinancialValue.IsSha256(receiptDigest) ||
            string.IsNullOrWhiteSpace(accountScope) || string.IsNullOrWhiteSpace(executionScope))
            throw new FinancialContractException("FINANCIAL_RECEIPT_REFERENCE_INVALID", "Receipt reference requires stable IDs, contract version, digests and scopes.");
        return new FinancialReceiptReference(intentId, operationId, receiptId, contractVersion,
            requestDigest.ToLowerInvariant(), receiptDigest.ToLowerInvariant(), accountScope, executionScope);
    }
}
public sealed record FinancialSettlementEvidence(string AccountScope, Guid DealId, int SettlementRevision,
    IReadOnlyList<string> EconomicEventIdentities, string LedgerDigest, ExactRational SettlementAmount,
    string Currency, FinancialReceiptReference? ReservationReceipt, FinancialRecoveryState RecoveryState,
    bool HistoryComplete, bool AttributionResolved, DateTimeOffset CreatedAtUtc)
{
    public static FinancialSettlementEvidence Create(string accountScope, Guid dealId, int settlementRevision,
        IReadOnlyList<string> economicEventIdentities, string ledgerDigest, ExactRational settlementAmount,
        string currency, FinancialReceiptReference? reservationReceipt, FinancialRecoveryState recoveryState,
        bool historyComplete, bool attributionResolved, DateTimeOffset createdAtUtc)
    {
        if (string.IsNullOrWhiteSpace(accountScope) || dealId == Guid.Empty || settlementRevision < 1 ||
            economicEventIdentities is null || economicEventIdentities.Count == 0 ||
            economicEventIdentities.Any(string.IsNullOrWhiteSpace) || economicEventIdentities.Distinct(StringComparer.Ordinal).Count() != economicEventIdentities.Count ||
            !FinancialValue.IsSha256(ledgerDigest) || string.IsNullOrWhiteSpace(currency) ||
            reservationReceipt is null || reservationReceipt.AccountScope != accountScope ||
            recoveryState != FinancialRecoveryState.Reconciled || !historyComplete || !attributionResolved ||
            createdAtUtc.Offset != TimeSpan.Zero)
            throw new FinancialContractException("FINANCIAL_SETTLEMENT_EVIDENCE_INCOMPLETE", "Settlement requires complete scoped history, unique event identities, a reconciled receipt and a versioned ledger digest.");
        return new FinancialSettlementEvidence(accountScope, dealId, settlementRevision,
            economicEventIdentities.Order(StringComparer.Ordinal).ToArray(), ledgerDigest.ToLowerInvariant(), settlementAmount,
            currency.Trim().ToUpperInvariant(), reservationReceipt, recoveryState, historyComplete, attributionResolved, createdAtUtc);
    }
}
public sealed record HistoryProof(bool Complete, bool Saturated, int ReturnedCount, int MaximumPageSize);
public sealed record PartialCloseResult(ExactRational ClosedQuantity, ExactRational RealizedPnl);

public static class ExactPartialCloseAccounting
{
    public static PartialCloseResult Calculate(ExactRational positionQuantity, ExactRational remainingQuantity,
        ExactRational averageEntryPrice, ExactRational closePrice, PositionSide side)
    {
        if (positionQuantity <= ExactRational.Zero || remainingQuantity < ExactRational.Zero ||
            remainingQuantity >= positionQuantity || averageEntryPrice <= ExactRational.Zero || closePrice <= ExactRational.Zero ||
            !Enum.IsDefined(side))
            throw new FinancialContractException("PARTIAL_CLOSE_INVALID", "Partial close requires positive price/quantity and a strict remaining-quantity reduction.");
        var closed = positionQuantity - remainingQuantity;
        var direction = side == PositionSide.Long ? ExactRational.FromInteger(1) : ExactRational.FromInteger(-1);
        return new PartialCloseResult(closed, closed * (closePrice - averageEntryPrice) * direction);
    }
}

/// <summary>Append-only in-memory framework for deterministic fixtures; persistence and V1 receipt remain outside this type.</summary>
public sealed class FinancialEventLedger
{
    private readonly Dictionary<(FinancialEventSource Source, string Account, Guid DealId, string Environment, string Identity), FinancialEvent> _events = [];
    private readonly List<FinancialEvent> _appendOrder = [];
    private readonly HashSet<(string Account, string Environment)> _conflictedScopes = [];
    public IReadOnlyList<FinancialEvent> Events => _appendOrder.AsReadOnly();

    public LedgerAppendStatus Append(FinancialEvent item)
    {
        Validate(item);
        var key = (item.Source, item.AccountScope, item.DealId, item.Environment, item.EventIdentity);
        if (_events.TryGetValue(key, out var existing))
        {
            if (existing == item) return LedgerAppendStatus.ExactReplay;
            _conflictedScopes.Add((item.AccountScope, item.Environment));
            return LedgerAppendStatus.Conflict;
        }
        if (item.CorrectionOf is not null)
        {
            var parent = _events.Values.SingleOrDefault(x => x.EventIdentity == item.CorrectionOf &&
                x.AccountScope == item.AccountScope && x.DealId == item.DealId && x.Environment == item.Environment);
            if (parent is null || parent.Source != item.Source || parent.Category != item.Category ||
                parent.Dimension != item.Dimension || parent.Currency != item.Currency)
            {
                _conflictedScopes.Add((item.AccountScope, item.Environment));
                return LedgerAppendStatus.Conflict;
            }
        }
        _events.Add(key, item);
        _appendOrder.Add(item);
        return LedgerAppendStatus.Added;
    }

    public SettlementReadiness Assess(string accountScope, Guid dealId, string environment, HistoryProof history,
        IReadOnlyList<FinancialEventSource> requiredSources)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(requiredSources);
        if (string.IsNullOrWhiteSpace(accountScope) || dealId == Guid.Empty || string.IsNullOrWhiteSpace(environment) || requiredSources.Count == 0 ||
            history.ReturnedCount < 0 || history.MaximumPageSize <= 0 || history.ReturnedCount >= history.MaximumPageSize ||
            history.Saturated || !history.Complete || _conflictedScopes.Contains((accountScope, environment)))
            return SettlementReadiness.Blocked;
        var scoped = _events.Values.Where(x => x.AccountScope == accountScope && x.DealId == dealId && x.Environment == environment).ToArray();
        if (requiredSources.Any(source => !scoped.Any(x => x.Source == source)) ||
            scoped.Any(x => requiredSources.Contains(x.Source) && x.Attribution != AttributionStatus.Resolved))
            return SettlementReadiness.Blocked;
        return SettlementReadiness.ReadySyntheticOnly;
    }

    private static void Validate(FinancialEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!Enum.IsDefined(item.Source) || !Enum.IsDefined(item.Category) || string.IsNullOrWhiteSpace(item.AccountScope) ||
            item.DealId == Guid.Empty || string.IsNullOrWhiteSpace(item.Environment) || string.IsNullOrWhiteSpace(item.EventIdentity) ||
            string.IsNullOrWhiteSpace(item.SourceRevision) || string.IsNullOrWhiteSpace(item.SourceObservationId) ||
            string.IsNullOrWhiteSpace(item.CanonicalPayload) || !FinancialValue.IsSha256(item.PayloadDigest) ||
            !string.Equals(item.PayloadDigest, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.CanonicalPayload))).ToLowerInvariant(), StringComparison.Ordinal) ||
            !Enum.IsDefined(item.Dimension) || string.IsNullOrWhiteSpace(item.Currency) || item.Currency != item.Currency.Trim().ToUpperInvariant() ||
            item.SourceObservedAtUtc.Offset != TimeSpan.Zero || item.OccurredAtUtc.Offset != TimeSpan.Zero ||
            (item.Source == FinancialEventSource.Fills && item.Category != FinancialEventCategory.Fill) ||
            !Enum.IsDefined(item.Attribution) || string.IsNullOrWhiteSpace(item.ContractVersion))
            throw new FinancialContractException("LEDGER_EVENT_INVALID", "Financial event identity, account/deal scope, source revision, canonical payload digest, dimension and UTC observation times are required.");
    }
}

public static class FinancialContractDigests
{
    public static string Digest(string canonicalPayload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload))).ToLowerInvariant();
}
