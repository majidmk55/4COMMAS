using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class DcaRiskContractV2Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DcaExecutionScope Scope = DcaExecutionScope.Create(Guid.NewGuid(), "synthetic-offline", "BTCUSDT", Guid.NewGuid(), Guid.NewGuid(), 1, StrategyVersion.Create(Guid.NewGuid(), 1, "{}", Now), PositionSide.Long);
    private static DcaRiskContractV2 Fixture()
    {
        var values = Enum.GetValues<DcaRiskDimension>().Select(d => new DcaRiskValue(d, d switch
        {
            DcaRiskDimension.ManagedBudget => "1000", DcaRiskDimension.PlannedQuoteNotional => "100",
            DcaRiskDimension.CandidateModeledLoss => "10", DcaRiskDimension.RemainingO2LossCapacity => "50",
            DcaRiskDimension.RequiredMargin => "20", DcaRiskDimension.AvailableMargin => "100",
            DcaRiskDimension.ProtectedFloor => "100", DcaRiskDimension.ReferencePrice => "100", _ => "0"
        }, d == DcaRiskDimension.ReferencePrice ? "USDT_PER_BASE" : "USDT", "USDT")).ToArray();
        var result = new DcaRiskContractV2(2, "fixture", Scope.AccountId.ToString("N"), Scope.Environment,
            Scope.Key, "observation", 1, Now, Now.AddSeconds(30), "synthetic", values, "");
        return result with { Digest = DcaRiskContractV2.ComputeDigest(result) };
    }
    private static DcaRiskContractV2 Rehash(DcaRiskContractV2 c) => c with { Digest = DcaRiskContractV2.ComputeDigest(c) };
    [Fact] public void Scoped_exact_contract_is_accepted() => Assert.True(Fixture().IsValid(Scope, Now, TimeSpan.FromSeconds(30)));
    [Fact] public void Scope_staleness_and_digest_are_rejected()
    {
        var c = Fixture();
        Assert.False(Rehash(c with { ScopeKey = "other" }).IsValid(Scope, Now, TimeSpan.FromSeconds(30)));
        Assert.False(c.IsValid(Scope, Now.AddMinutes(1), TimeSpan.FromSeconds(30)));
        Assert.False((c with { Producer = "changed" }).IsValid(Scope, Now, TimeSpan.FromSeconds(30)));
    }
    [Theory]
    [InlineData(DcaRiskDimension.CandidateModeledLoss, "51")]
    [InlineData(DcaRiskDimension.PlannedQuoteNotional, "201")]
    [InlineData(DcaRiskDimension.RequiredMargin, "101")]
    [InlineData(DcaRiskDimension.ProtectedFloor, "0")]
    public void Limits_are_independent(DcaRiskDimension dimension, string amount)
    {
        var c = Fixture();
        var values = c.Values.Select(x => x.Dimension == dimension ? x with { ExactAmount = amount } : x).ToArray();
        Assert.False(Rehash(c with { Values = values }).IsValid(Scope, Now, TimeSpan.FromSeconds(30)));
    }
    [Fact] public void Wrong_currency_and_duplicate_dimension_reject()
    {
        var c = Fixture();
        var values = c.Values.ToArray(); values[0] = values[0] with { Currency = "BTC" };
        Assert.False(Rehash(c with { Values = values }).IsValid(Scope, Now, TimeSpan.FromSeconds(30)));
        values = c.Values.ToArray(); values[0] = values[1];
        Assert.False(Rehash(c with { Values = values }).IsValid(Scope, Now, TimeSpan.FromSeconds(30)));
    }
}
