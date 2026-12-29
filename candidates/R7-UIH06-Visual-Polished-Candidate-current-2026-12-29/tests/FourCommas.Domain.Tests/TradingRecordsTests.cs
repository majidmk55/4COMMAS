using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class TradingRecordsTests
{
    private static readonly DateTimeOffset Utc = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Typed_snapshots_preserve_explicit_units_and_decimal_amounts()
    {
        var position = PositionSnapshot.Create(Guid.NewGuid(), "btcusdt", PositionSide.Long, 0.125m,
            RequestedAmountUnit.VerifiedBaseQuantity, 80_000.25m, Utc);
        var fill = FillRecord.Create("synthetic-fill-1", Guid.NewGuid(), 0.125m,
            RequestedAmountUnit.VerifiedBaseQuantity, 80_000.25m, Utc);
        var ledger = LedgerEntry.Create(Guid.NewGuid(), Guid.NewGuid(), LedgerEntryKind.TradingFee, -1.25m,
            "usdt", "fixture:fee-1", Utc);

        Assert.Equal("BTCUSDT", position.Symbol);
        Assert.Equal(RequestedAmountUnit.VerifiedBaseQuantity, position.QuantityUnit);
        Assert.Equal(0.125m, fill.Quantity);
        Assert.Equal(-1.25m, ledger.SignedAmount);
        Assert.Equal("USDT", ledger.Currency);
    }

    [Fact]
    public void External_order_active_state_requires_venue_identity_and_all_times_are_utc()
    {
        var intent = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => OrderRecord.Create(intent, null, OrderRecordStatus.Open, 10m,
            RequestedAmountUnit.QuoteNotional, Utc));
        Assert.Throws<ArgumentException>(() => PositionSnapshot.Create(Guid.NewGuid(), "BTCUSDT", PositionSide.Long,
            1m, RequestedAmountUnit.VerifiedBaseQuantity, 100m, Utc.ToOffset(TimeSpan.FromHours(3))));
        var order = OrderRecord.Create(intent, "synthetic-order-1", OrderRecordStatus.Open, 10m,
            RequestedAmountUnit.QuoteNotional, Utc);
        Assert.Equal("synthetic-order-1", order.VenueOrderId);
    }
}
