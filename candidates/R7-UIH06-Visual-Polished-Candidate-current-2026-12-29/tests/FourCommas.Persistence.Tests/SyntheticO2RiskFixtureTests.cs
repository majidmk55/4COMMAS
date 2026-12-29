using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;

namespace FourCommas.Persistence.Tests;

public sealed class SyntheticO2RiskFixtureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid AccountId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string Environment = "SYNTHETIC";

    [Fact]
    public void Full_plan_authorization_binds_each_order_and_covers_every_fill_prefix_and_exit_branch()
    {
        var plan = Plan("25", 2);
        var scope = MakeScope();
        var authority = Authority();
        var snapshot = SyntheticO2RiskFixture.CreateCommitmentSnapshot(
            AccountId.ToString("N"), Environment, 1, "0", []);

        var decisions = plan.Orders.Select(order => authority.AdmitPlan(
            scope, plan, order, snapshot, expectedRevision: 1)).ToArray();

        Assert.All(decisions, result => Assert.True(result.Admitted, result.Code));
        Assert.All(decisions, result => Assert.False(result.Evaluation!.ProductionEligible));
        Assert.All(decisions, result => Assert.Equal(plan.RequiredQuoteNotional * ExactRational.Parse("0.05"),
            result.Evaluation!.WorstCaseLoss));
        Assert.All(decisions, result => Assert.Equal(6, result.Evaluation!.DominantScenarioIds.Count));
        for (var index = 0; index < plan.Orders.Count; index++)
        {
            var result = decisions[index];
            var order = plan.Orders[index];
            Assert.Equal(order.QuoteNotional, ExactRational.Parse(result.RiskContract!
                .Values.Single(x => x.Dimension == DcaRiskDimension.PlannedQuoteNotional).ExactAmount));
            Assert.Equal(order.Price, ExactRational.Parse(result.RiskContract!
                .Values.Single(x => x.Dimension == DcaRiskDimension.ReferencePrice).ExactAmount));
            Assert.True(result.RiskContract!.MapsBaseQuantityExactly(result.BaseQuantity));
            Assert.Contains(result.Evaluation!.DominantScenarioIds,
                id => id.Contains($"fill-prefix-{index}", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Pending_and_unknown_commitments_remain_in_the_open_risk_total()
    {
        var plan = Plan("25", 2);
        var commitments = new[]
        {
            Commitment("order-reserved", Guid.NewGuid(), "40", SyntheticO2CommitmentState.Reserved),
            Commitment("order-pending", Guid.NewGuid(), "30", SyntheticO2CommitmentState.Pending),
            Commitment("order-unknown", Guid.NewGuid(), "20", SyntheticO2CommitmentState.Unknown)
        };
        var snapshot = Snapshot(commitments);

        var result = Authority().AdmitPlan(MakeScope(), plan, plan.Orders[0], snapshot, expectedRevision: 1);

        Assert.True(result.Admitted, result.Code);
        Assert.Equal(ExactRational.Parse("45.5"), result.Evaluation!.RemainingRiskAllowance);
    }

    [Fact]
    public void Duplicate_commitment_identity_is_rejected_before_authorization()
    {
        var identity = "same-order";
        var snapshot = Snapshot([
            Commitment(identity, Guid.NewGuid(), "40", SyntheticO2CommitmentState.Pending),
            Commitment(identity, Guid.NewGuid(), "20", SyntheticO2CommitmentState.Unknown)
        ]);
        var plan = Plan("25", 2);

        var result = Authority().AdmitPlan(MakeScope(), plan, plan.Orders[0], snapshot, expectedRevision: 1);

        Assert.False(result.Admitted);
        Assert.Equal("SYNTHETIC_O2_COMMITMENT_ID_CONFLICT", result.Code);
    }

    [Theory]
    [InlineData(false, "0", 2, "SYNTHETIC_O2_SNAPSHOT_STALE")]
    [InlineData(true, "0", 1, "SYNTHETIC_O2_SNAPSHOT_INCOMPLETE")]
    [InlineData(false, "1", 1, "SYNTHETIC_O2_DD_CONSUMED_UNSUPPORTED")]
    public void Stale_incomplete_or_nonfresh_account_snapshot_fails_closed(
        bool incomplete, string ddConsumed, int expectedRevision, string expectedCode)
    {
        var plan = Plan("25", 2);
        var snapshot = SyntheticO2RiskFixture.CreateCommitmentSnapshot(
            AccountId.ToString("N"), Environment, 1, ddConsumed, [], complete: !incomplete);

        var result = Authority().AdmitPlan(MakeScope(), plan, plan.Orders[0], snapshot, expectedRevision);

        Assert.False(result.Admitted);
        Assert.Equal(expectedCode, result.Code);
    }

    [Fact]
    public void O2_equality_is_admitted_and_the_next_exact_increment_is_rejected()
    {
        var plan = Plan("200", 0);
        var atLimit = Enumerable.Range(0, 5).Select(i => Commitment(
            $"limit-{i}", Guid.NewGuid(), "160", SyntheticO2CommitmentState.Filled)).ToArray();
        var overLimit = Enumerable.Range(0, 5).Select(i => Commitment(
            $"over-{i}", Guid.NewGuid(), "160.02", SyntheticO2CommitmentState.Unknown)).ToArray();
        var authority = Authority();

        var admitted = authority.AdmitPlan(MakeScope(), plan, plan.Orders[0], Snapshot(atLimit), 1);
        var rejected = authority.AdmitPlan(MakeScope(), plan, plan.Orders[0], Snapshot(overLimit), 1);

        Assert.True(admitted.Admitted, admitted.Code);
        Assert.Equal(ExactRational.Parse("10"), admitted.Evaluation!.RemainingRiskAllowance);
        Assert.False(rejected.Admitted);
        Assert.Equal("O2_ALLOWANCE_EXCEEDED", rejected.Code);
    }

    private static DcaPlan Plan(string baseQuote, int averagingOrders) => DcaPlanCalculator.Calculate(
        new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position, DcaSizingMethod.FixedCoin,
            baseQuote, averagingOrders == 0 ? null : "5", averagingOrders == 0 ? null : "1",
            averagingOrders, averagingOrders == 0 ? null : "1", "BTCUSDT"));

    private static SyntheticO2CommitmentSnapshot Snapshot(IReadOnlyList<SyntheticO2Commitment> commitments) =>
        SyntheticO2RiskFixture.CreateCommitmentSnapshot(AccountId.ToString("N"), Environment, 1, "0", commitments);

    private static SyntheticO2Commitment Commitment(string identity, Guid dealId, string quoteNotional,
        SyntheticO2CommitmentState state) => new(identity, dealId, quoteNotional, state);

    private static SyntheticExecutionAuthority Authority() => new(AccountId, AccountId.ToString("N"), Environment,
        new FixedClock(Now));

    private static DcaExecutionScope MakeScope() => DcaExecutionScope.Create(AccountId, Environment, "BTCUSDT",
        Guid.NewGuid(), Guid.NewGuid(), 1, StrategyVersion.Create(Guid.NewGuid(), 1, "{}", Now), PositionSide.Long);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
