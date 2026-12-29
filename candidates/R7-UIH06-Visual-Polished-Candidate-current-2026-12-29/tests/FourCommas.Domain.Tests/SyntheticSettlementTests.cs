using FourCommas.Domain.Trading;
using Xunit;

namespace FourCommas.Domain.Tests;

public sealed class SyntheticSettlementTests
{
    [Fact]
    public void Allocates_exact_cost_fees_and_funding_across_exit_fills()
    {
        SyntheticSettlementEvent[] events =
        [
            Fill("entry", false, 2, 100, 2),
            Fill("ao", false, 1, 80, 1),
            new SyntheticSettlementFunding(Number(3)),
            new SyntheticSettlementFunding(Number(-1)),
            Fill("exit", true, 1, 110, 1),
            Fill("exit", true, 2, 90, 2)
        ];

        var partial = SyntheticSettlement.CalculateVerifiedEvents(events[..^1], true);
        Assert.Equal(Number(2), partial.RemainingQuantity);
        Assert.Equal(Number(560) / Number(3), partial.RemainingCost);
        Assert.Equal(Number(2), partial.RemainingEntryFees);
        Assert.Equal(Number(4) / Number(3), partial.RemainingFunding);

        var result = SyntheticSettlement.CalculateVerifiedEvents(events, true);
        Assert.Collection(result.Closes,
            close =>
            {
                Assert.Equal(Number(50) / Number(3), close.RealizedGross);
                Assert.Equal(Number(2), close.Fees);
                Assert.Equal(Number(2) / Number(3), close.Funding);
                Assert.Equal(Number(14), close.RealizedNet);
            },
            close =>
            {
                Assert.Equal(Number(-20) / Number(3), close.RealizedGross);
                Assert.Equal(Number(4), close.Fees);
                Assert.Equal(Number(4) / Number(3), close.Funding);
                Assert.Equal(Number(-12), close.RealizedNet);
            });
        Assert.Equal(ExactRational.Zero, result.RemainingQuantity);
        Assert.Equal(ExactRational.Zero, result.RemainingCost);
    }

    [Fact]
    public void Missing_cost_evidence_leaves_net_inconclusive()
    {
        var result = SyntheticSettlement.CalculateVerifiedEvents(
            [Fill("entry", false, 1, 100, null), Fill("exit", true, 1, 110, 0)], false);
        var close = Assert.Single(result.Closes);
        Assert.Equal(Number(10), close.RealizedGross);
        Assert.Null(close.Fees);
        Assert.Null(close.Funding);
        Assert.Null(close.RealizedNet);
    }

    [Fact]
    public void Rejects_over_exits_and_opening_fills_after_an_exit()
    {
        var entry = Fill("entry", false, 2, 100, 0);
        var partialExit = Fill("exit", true, 1, 110, 0);
        Assert.Throws<ArgumentException>(() => SyntheticSettlement.CalculateVerifiedEvents(
            [entry, Fill("exit", true, 3, 110, 0)], true));
        Assert.Throws<ArgumentException>(() => SyntheticSettlement.CalculateVerifiedEvents(
            [entry, partialExit, Fill("later-ao", false, 1, 100, 0)], true));
        Assert.Throws<ArgumentException>(() => SyntheticSettlement.CalculateVerifiedEvents(
            [entry, partialExit, Fill("sibling", true, 1, 110, 0)], true));
    }

    private static SyntheticSettlementFill Fill(string id, bool exit, int quantity, int price, int? fee) =>
        new(id, exit, Number(quantity), Number(price), fee is { } amount ? Number(amount) : null);

    private static ExactRational Number(int value) => ExactRational.FromInteger(value);
}
