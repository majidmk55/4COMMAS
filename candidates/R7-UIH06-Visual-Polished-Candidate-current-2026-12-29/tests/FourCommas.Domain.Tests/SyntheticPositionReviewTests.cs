using FourCommas.Domain.Weex;
using Xunit;

namespace FourCommas.Domain.Tests;

public class SyntheticPositionReviewTests
{
    private static readonly ReconciliationScope S = new("account", "synthetic", "BTCUSDT", "LONG");
    private static readonly ReconciliationOrder O = new(S, "order", "0.3", "1", "PARTIALLY_FILLED");
    private static readonly ReconciliationFill[] F = [new(S, "order", "a", "0.1", "100"), new(S, "order", "b", "0.2", "101")];

    [Fact]
    public void Synthetic_increase_and_decrease_are_exact_and_held()
    {
        foreach (var p in new[] {
            new SyntheticPositionEvidence(S, "0.2", "0.5", "INCREASE", true),
            new SyntheticPositionEvidence(S, "0.3", "0", "DECREASE", true) })
        {
            var result = SyntheticPositionReview.Review(S, O, F, p);
            Assert.True(result.Matches);
            Assert.Equal("HELD", result.ReservationState);
        }
    }

    [Fact]
    public void Incomplete_cross_scope_malformed_and_inconsistent_evidence_is_held()
    {
        var p = new SyntheticPositionEvidence(S, "0.3", "0", "DECREASE", true);
        foreach (var bad in new[] { p with { PagesComplete = false },
            p with { Scope = S with { Account = "other" } }, p with { Before = "0.2" },
            p with { After = "0.1" }, p with { Effect = "UNKNOWN" }, p with { Before = "1/2" } })
        {
            var result = SyntheticPositionReview.Review(S, O, F, bad);
            Assert.False(result.Matches);
            Assert.Equal("HELD", result.ReservationState);
        }
    }
}
