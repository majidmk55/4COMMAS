using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public class SyntheticTerminalReviewTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T00:00:00Z");
    private static readonly TerminalScope Scope = new("a", "synthetic", "d", "BTCUSDT", "long", "r");
    private static TerminalEvidence Fixture()
    {
        var p = new TerminalPosition(Scope, "untrusted-label", Now, 2, "0");
        var o = new TerminalOrders(Scope, "untrusted-label", Now, 2, true, [], []);
        var r = new TerminalReceipt(Scope, "receipt");
        var v = new TerminalReservation(Scope, "r");
        return new(p, o, 2, r, v, new(Scope, SyntheticTerminalReview.Digest(p),
            SyntheticTerminalReview.Digest(o), SyntheticTerminalReview.Digest(r), SyntheticTerminalReview.Digest(v)));
    }

    [Fact]
    public void StructuralEligibilityNeverReleases()
    {
        var result = SyntheticTerminalReview.Validate(Fixture(), Scope, Now);
        Assert.True(result.StructurallyEligible);
        Assert.Equal("HELD", result.ReservationState);
    }

    [Fact]
    public void RejectsMissingScopeStaleOutstandingAndUnboundEvidence()
    {
        var e = Fixture();
        var cases = new TerminalEvidence[] {
            e with { Position = null },
            e with { JournalWatermark = 3 },
            e with { Position = e.Position! with { Scope = Scope with { Account = "other" } } },
            e with { Position = e.Position! with { ObservedAt = Now.AddSeconds(-31) } },
            e with { Position = e.Position! with { ObservedAt = Now.AddSeconds(1) } },
            e with { Position = e.Position! with { Quantity = "0.001" } },
            e with { Orders = e.Orders! with { Complete = false } },
            e with { Orders = e.Orders! with { Outstanding = ["open"] } },
            e with { Orders = e.Orders! with { Unknown = ["unknown"] } },
            e with { Receipt = e.Receipt! with { Identity = "changed" } },
            e with { Reservation = e.Reservation! with { Identity = "other" } },
            e with { Binding = e.Binding! with { OrdersDigest = "bad" } }
        };
        foreach (var item in cases)
        {
            var result = SyntheticTerminalReview.Validate(item, Scope, Now);
            Assert.False(result.StructurallyEligible);
            Assert.Equal("HELD", result.ReservationState);
        }
        Assert.False(SyntheticTerminalReview.Validate(e, Scope with { Environment = "live" }, Now).StructurallyEligible);
    }
}
