using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;

namespace FourCommas.Persistence.Tests;

public sealed class SyntheticExecutionAuthorityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid AccountId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string Environment = "synthetic-offline";

    [Fact]
    public void Controlled_authority_runs_finite_risk_and_exact_numeric_adapter()
    {
        var scope = MakeScope();
        var authority = new SyntheticExecutionAuthority(AccountId, AccountId.ToString("N"), Environment, new FixedClock(Now));

        var result = authority.AdmitEntry(scope, "100");

        Assert.True(result.Admitted, result.Code);
        Assert.Equal("SYNTHETIC_ONLY", result.Code);
        Assert.False(result.Evaluation!.ProductionEligible);
        Assert.Equal(RiskAdmissionStatus.SyntheticOnly, result.Evaluation.Status);
        Assert.Equal(1m, result.BaseQuantity);
        Assert.Equal(100m, result.PlannedQuoteNotional);
        Assert.True(result.RiskContract!.IsValid(scope, Now, TimeSpan.FromSeconds(30)));
        Assert.Equal("100", Assert.Single(result.RiskContract.Values, x => x.Dimension == DcaRiskDimension.PlannedQuoteNotional).ExactAmount);
        Assert.Equal("5", Assert.Single(result.RiskContract.Values, x => x.Dimension == DcaRiskDimension.CandidateModeledLoss).ExactAmount);
        Assert.Equal("50", Assert.Single(result.RiskContract.Values, x => x.Dimension == DcaRiskDimension.RemainingO2LossCapacity).ExactAmount);
    }

    [Fact]
    public void Controlled_authority_rejects_wrong_scope_and_invalid_exact_numeric_input()
    {
        var authority = new SyntheticExecutionAuthority(AccountId, AccountId.ToString("N"), Environment, new FixedClock(Now));
        var wrongAccount = authority.AdmitEntry(MakeScope(Guid.NewGuid()), "100");
        var unrepresentable = authority.AdmitEntry(MakeScope(), "0.00000000000000000001");
        var aboveCap = authority.AdmitEntry(MakeScope(), "200.01");

        Assert.False(wrongAccount.Admitted);
        Assert.Equal("SYNTHETIC_AUTHORITY_SCOPE_MISMATCH", wrongAccount.Code);
        Assert.False(unrepresentable.Admitted);
        Assert.Equal("SYNTHETIC_NUMERIC_NOT_EXACT_OR_REPRESENTABLE", unrepresentable.Code);
        Assert.False(aboveCap.Admitted);
        Assert.Equal("PLANNED_NOTIONAL_CAP_200_USDT", aboveCap.Code);
    }

    [Fact]
    public void Risk_evidence_expires_after_controlled_freshness_window()
    {
        var scope = MakeScope();
        var result = new SyntheticExecutionAuthority(AccountId, AccountId.ToString("N"), Environment,
            new FixedClock(Now)).AdmitEntry(scope, "100");

        Assert.True(result.Admitted, result.Code);
        Assert.False(result.RiskContract!.IsValid(scope, Now.AddSeconds(31), TimeSpan.FromSeconds(30)));
    }

    private static DcaExecutionScope MakeScope(Guid? accountId = null) => DcaExecutionScope.Create(
        accountId ?? AccountId, Environment, "BTCUSDT", Guid.NewGuid(), Guid.NewGuid(), 1,
        StrategyVersion.Create(Guid.NewGuid(), 1, "{}", Now), PositionSide.Long);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
