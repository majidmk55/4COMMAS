using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;

namespace FourCommas.Persistence.Tests;

public sealed class SyntheticRiskAdmissionAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private const string Env = SyntheticRiskAdmissionAdapter.EnvironmentName;
    private static readonly string Hash = new('a', 64);
    private static ExactRational Q(string value) => ExactRational.Parse(value);

    [Fact]
    public void Complete_scoped_fixture_admits_synthetic_only()
    {
        var result = SyntheticRiskAdmissionAdapter.Admit(Fixture());
        Assert.True(result.AdmittedSynthetic);
        Assert.False(result.ProductionEligible);
        Assert.False(result.Evaluation!.ProductionEligible);
        Assert.Equal(Q("40"), result.Evaluation.RemainingRiskAllowance);
        Assert.Equal(Q("1"), result.Evaluation.WorstCaseLoss);
    }

    [Fact]
    public void Missing_source_rejects()
    {
        var request = Fixture();
        var result = SyntheticRiskAdmissionAdapter.Admit(request with
        { Snapshot = request.Snapshot with { Sources = request.Snapshot.Sources.Skip(1).ToArray() } });
        Assert.False(result.AdmittedSynthetic);
        Assert.False(result.ProductionEligible);
        Assert.Equal("SNAPSHOT_SOURCE_MISSING", result.Reason);
    }

    [Fact]
    public void Stale_source_rejects()
    {
        var request = Fixture();
        var sources = request.Snapshot.Sources.ToArray();
        sources[0] = sources[0] with { ObservedAtUtc = Now.AddMinutes(-6) };
        var result = SyntheticRiskAdmissionAdapter.Admit(request with { Snapshot = request.Snapshot with { Sources = sources } });
        Assert.False(result.AdmittedSynthetic);
        Assert.Equal("SNAPSHOT_EVIDENCE_INVALID", result.Reason);
    }

    [Fact]
    public void Caller_cannot_extend_freshness_past_five_minutes()
    {
        var result = SyntheticRiskAdmissionAdapter.Admit(Fixture() with { MaximumAge = TimeSpan.FromMinutes(6) });
        Assert.False(result.AdmittedSynthetic);
        Assert.Equal("SYNTHETIC_FRESHNESS_LIMIT_INVALID", result.Reason);
    }

    [Fact]
    public void Mismatched_account_rejects()
    {
        var request = Fixture();
        var result = SyntheticRiskAdmissionAdapter.Admit(request with { Profile = request.Profile with { AccountScope = "other" } });
        Assert.False(result.AdmittedSynthetic);
        Assert.False(result.ProductionEligible);
        Assert.Equal("SYNTHETIC_SCOPE_MISMATCH", result.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Inflated_budget_or_margin_is_rejected(bool inflateBudget)
    {
        var request = Fixture();
        var result = SyntheticRiskAdmissionAdapter.Admit(inflateBudget
            ? request with { ManagedBudget = Q("901") }
            : request with { AvailableMargin = Q("901") });
        Assert.False(result.AdmittedSynthetic);
        Assert.False(result.ProductionEligible);
        Assert.Equal("SYNTHETIC_BALANCE_CAPACITY_MISMATCH", result.Reason);
    }

    [Fact]
    public void Omitted_open_risk_does_not_hide_snapshot_position()
    {
        var request = Fixture();
        var sources = request.Snapshot.Sources.Select(s => s.Family == AccountSourceFamily.Positions
            ? s with { PositionIds = ["position-1"] } : s).ToArray();
        var facts = request.Snapshot.Facts!.Append(new AccountSnapshotFact(AccountSourceFamily.Positions,
            "position-1", FinancialDimension.BaseQuantity, Q("1"), "BTC")).ToArray();
        var result = SyntheticRiskAdmissionAdapter.Admit(request with
        { Snapshot = request.Snapshot with { Sources = sources, Facts = facts }, OpenRisk = [] });
        Assert.False(result.AdmittedSynthetic);
        Assert.False(result.ProductionEligible);
        Assert.Equal("SYNTHETIC_EXPOSURE_MAPPING_UNAVAILABLE", result.Reason);
    }

    private static SyntheticRiskAdmissionAdapter.Request Fixture()
    {
        var sources = Enum.GetValues<AccountSourceFamily>().Select((family, index) =>
            new AccountSourceObservation(family, $"response-{index}", $"revision-{index}", Hash, "acct", Env,
                Now.AddSeconds(-index), 0, 0, [], [], Instrument: family is AccountSourceFamily.Positions or
                AccountSourceFamily.Orders or AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders
                    ? "BTCUSDT" : null, ExposureIds: [])).ToArray();
        var facts = new[]
        {
            new AccountSnapshotFact(AccountSourceFamily.Balance, "total", FinancialDimension.AccountBalance, Q("1000"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Balance, "available", FinancialDimension.AvailableBalance, Q("900"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Balance, "reserved", FinancialDimension.ReservedCapital, Q("0"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.CrossMargin, "cross", FinancialDimension.CrossMarginCommitment, Q("0"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Fees, "fees", FinancialDimension.TradingFee, Q("0"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Funding, "funding", FinancialDimension.Funding, Q("0"), "USDT")
        };
        var snapshot = new AccountSnapshotFixture("acct", Env, "USDT", "BTCUSDT", true, sources, Facts: facts);
        var profile = new RiskProfile("fixture", 1, "acct", Env, "BTCUSDT", ["scenario"], 24,
            true, true, true, true, "synthetic-test", Hash, true, ExitDelayBoundSeconds: 30,
            ReconciliationDelayBoundSeconds: 30, ProfileDigest: Hash);
        var components = Enum.GetValues<RiskCostCategory>().Select(c => new RiskCostComponent(c.ToString(), c,
            Q(c == RiskCostCategory.AdversePriceLoss ? "1" : "0"), "USDT", "synthetic-test")).ToArray();
        return new(snapshot, profile, Now, TimeSpan.FromMinutes(5), Q("800"), Q("100"),
            [new RiskScenarioInput("scenario", components, Hash)], [], Q("0"), Q("100"), Q("10"));
    }
}
