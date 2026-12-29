using FourCommas.Domain.Trading;

namespace FourCommas.Persistence.Tests;

public sealed class ReservationReceiptBindingTests
{
    [Fact]
    public void Durable_intent_cannot_submit_until_the_exact_receipt_is_bound()
    {
        var intent = NewIntent();
        var durable = intent.TransitionTo(OrderIntentState.Durable);

        Assert.Throws<InvalidOperationException>(() => durable.TransitionTo(OrderIntentState.Submitting));
        Assert.Throws<InvalidOperationException>(() => intent.BindReservationReceipt(CreateReceipt(intent)));
    }

    [Fact]
    public void Valid_receipt_moves_only_the_matching_quote_intent_to_reservation_bound()
    {
        var intent = NewIntent();
        var durable = intent.TransitionTo(OrderIntentState.Durable);
        var receipt = CreateReceipt(intent);

        var bound = durable.BindReservationReceipt(receipt);

        Assert.Equal(OrderIntentState.Durable, durable.State);
        Assert.Equal(OrderIntentState.ReservationBound, bound.State);
        Assert.Throws<InvalidOperationException>(() => intent.BindReservationReceipt(receipt));
    }

    [Fact]
    public void Receipt_for_a_different_intent_is_rejected()
    {
        var intent = NewIntent();
        var durable = intent.TransitionTo(OrderIntentState.Durable);
        var otherIntent = NewIntent();

        Assert.Throws<InvalidOperationException>(() => durable.BindReservationReceipt(CreateReceipt(otherIntent)));
    }

    private static OrderIntent NewIntent() => OrderIntent.Create(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BTCUSDT", OrderIntentKind.Entry, 100m,
        RequestedAmountUnit.QuoteNotional, new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero), Guid.NewGuid().ToString("N"));

    private static BcReservationReceiptV1 CreateReceipt(OrderIntent intent)
    {
        var request = new BcReservationReceiptRequestV1(
            new BcReservationReceiptScopeV1(intent.AccountId, "SYNTHETIC", intent.DealId, 1, 1,
                intent.Id, intent.IdempotencyKey),
            Guid.NewGuid(), "100", "1", 1, "snapshot-1", new string('a', 64), 1, 1, new string('b', 64));
        return BcReservationReceiptCodec.Create(request, Guid.NewGuid(), Guid.NewGuid(), 2);
    }
}
