using FourCommas.Domain.Weex;
using Xunit;

namespace FourCommas.Domain.Tests;

public class WeexV3SyntheticReconciliationTests
{
    private static readonly ReconciliationScope Scope = new("account", "synthetic", "BTCUSDT", "LONG");
    private static readonly ReconciliationOrder Order = new(Scope, "order", "0.3", "1", "PARTIALLY_FILLED");
    private static readonly ReconciliationFill A = new(Scope, "order", "trade-a", "0.1", "100");
    private static readonly ReconciliationFill B = new(Scope, "order", "trade-b", "0.2", "101");

    [Fact]
    public void Exact_totals_and_identical_replays_match_without_release()
    {
        var result = WeexV3SyntheticReconciliation.Review(Scope, Order, new[] { A, B, A });
        Assert.True(result.Matches);
        Assert.Equal("HELD", result.ReservationState);
    }

    [Fact]
    public void Conflicts_scope_totals_status_and_invalid_numbers_are_held()
    {
        var cases = new (ReconciliationOrder Order, ReconciliationFill[] Fills)[]
        {
            (Order, new[] { A, B, A with { Price = "102" } }),
            (Order, new[] { A, B with { Scope = Scope with { Account = "other" } } }),
            (Order, new[] { A, B with { OrderId = "other" } }),
            (Order with { Filled = "0.4" }, new[] { A, B }),
            (Order with { Status = "FILLED" }, new[] { A, B }),
            (Order with { Requested = "0.3" }, new[] { A, B }),
            (Order with { Status = "UNKNOWN" }, new[] { A, B }),
            (Order, new[] { A, B with { Quantity = "1/5" } }),
            (Order, new[] { A, B with { Quantity = "0" } }),
            (Order, Array.Empty<ReconciliationFill>())
        };
        foreach (var item in cases)
        {
            var result = WeexV3SyntheticReconciliation.Review(Scope, item.Order, item.Fills);
            Assert.False(result.Matches);
            Assert.Equal("HELD", result.ReservationState);
        }
    }
}
