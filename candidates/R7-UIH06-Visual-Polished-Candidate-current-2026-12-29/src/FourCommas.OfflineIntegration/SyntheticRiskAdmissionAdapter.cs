using FourCommas.Domain.Trading;

namespace FourCommas.OfflineIntegration;

/// <summary>
/// Self-declared synthetic test fixture only, not a capacity authority. The caller supplies
/// the clock, required margin, stress reserve and scenario values; none is independently
/// verified. Do not use this result to authorize an order or reservation.
/// </summary>
public static class SyntheticRiskAdmissionAdapter
{
    public const string EnvironmentName = "synthetic-offline";

    // NowUtc is a synthetic test seam, not a trusted Host clock or production evidence.
    public sealed record Request(AccountSnapshotFixture Snapshot, RiskProfile Profile,
        DateTimeOffset NowUtc, TimeSpan MaximumAge, ExactRational ManagedBudget,
        ExactRational PlannedQuoteNotional, IReadOnlyList<RiskScenarioInput> Scenarios,
        IReadOnlyList<OpenRiskItem> OpenRisk, ExactRational StressCashReserve,
        ExactRational AvailableMargin, ExactRational RequiredMargin);

    public sealed record Result(bool AdmittedSynthetic, bool ProductionEligible, string Reason,
        LocalAccountSnapshot? Snapshot, RiskEvaluation? Evaluation);

    public static Result Admit(Request? request)
    {
        if (request?.Snapshot is null || request.Profile is null || request.Scenarios is null || request.OpenRisk is null)
            return new(false, false, "SYNTHETIC_INPUT_MISSING", null, null);
        if (request.MaximumAge <= TimeSpan.Zero || request.MaximumAge > TimeSpan.FromMinutes(5))
            return new(false, false, "SYNTHETIC_FRESHNESS_LIMIT_INVALID", null, null);
        try
        {
            var snapshot = LocalAccountSnapshotAssembler.Assemble(request.Snapshot, request.NowUtc, request.MaximumAge);
            var profile = request.Profile;
            if (!profile.SyntheticOnly || profile.Environment != EnvironmentName || snapshot.Environment != EnvironmentName ||
                snapshot.AccountScope != profile.AccountScope || snapshot.Instrument != profile.Instrument ||
                snapshot.CollateralCurrency != profile.Currency || snapshot.ProductionEligible ||
                snapshot.Coherence != SnapshotCoherence.SyntheticCoherent)
                return new(false, false, "SYNTHETIC_SCOPE_MISMATCH", snapshot, null);

            // The local snapshot contract does not establish how exposures map to loss.
            // Fail closed until an approved mapping binds every exposure and open-risk item.
            if (request.OpenRisk.Count != 0 || snapshot.Sources.Any(s => s.ExposureCount != 0 ||
                    s.PositionIds.Count != 0 || s.OrderIds.Count != 0 || (s.ExposureIds?.Count ?? 0) != 0) ||
                snapshot.Facts.Any(f => f.SourceFamily is AccountSourceFamily.Positions or AccountSourceFamily.Orders or
                    AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders or
                    AccountSourceFamily.ManualExposure or AccountSourceFamily.ExternalExposure) ||
                snapshot.CrossMarginCommitment != ExactRational.Zero)
                return new(false, false, "SYNTHETIC_EXPOSURE_MAPPING_UNAVAILABLE", snapshot, null);

            var balances = snapshot.Facts.Where(f => f.SourceFamily == AccountSourceFamily.Balance &&
                f.Dimension == FinancialDimension.AccountBalance).ToArray();
            var available = snapshot.Facts.Where(f => f.SourceFamily == AccountSourceFamily.Balance &&
                f.Dimension == FinancialDimension.AvailableBalance).ToArray();
            if (balances.Length != 1 || available.Length != 1 || available[0].Amount > balances[0].Amount ||
                request.ManagedBudget <= ExactRational.Zero || request.ManagedBudget > available[0].Amount ||
                request.AvailableMargin < ExactRational.Zero || request.AvailableMargin > available[0].Amount)
                return new(false, false, "SYNTHETIC_BALANCE_CAPACITY_MISMATCH", snapshot, null);

            var capacity = new RiskCapacityEvidence(snapshot.AccountScope, snapshot.Environment, profile.Revision,
                $"local-synthetic-{snapshot.LocalRevision}", snapshot.CanonicalDigest, true, snapshot.CollateralCurrency,
                request.StressCashReserve, request.AvailableMargin, request.RequiredMargin);
            var evaluation = FiniteRiskEvaluator.Admit(profile, request.ManagedBudget, request.PlannedQuoteNotional,
                snapshot.CollateralCurrency, request.Scenarios, request.OpenRisk, capacity);
            return new(evaluation.Status == RiskAdmissionStatus.SyntheticOnly && !evaluation.ProductionEligible,
                false, evaluation.Reason ?? evaluation.Status.ToString(), snapshot, evaluation);
        }
        catch (FinancialContractException ex)
        {
            return new(false, false, ex.Code, null, null);
        }
    }
}
