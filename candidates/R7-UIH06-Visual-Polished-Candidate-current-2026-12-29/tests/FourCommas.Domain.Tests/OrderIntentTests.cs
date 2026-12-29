using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class OrderIntentTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_normalizes_symbol_and_starts_unsubmitted()
    {
        var intent = Create(symbol: "btcusdt");

        Assert.Equal("BTCUSDT", intent.Symbol);
        Assert.Equal(OrderIntentState.Created, intent.State);
        Assert.Equal(RequestedAmountUnit.QuoteNotional, intent.AmountUnit);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Create_rejects_non_positive_amount(decimal amount)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(amount: amount));
    }

    [Fact]
    public void Intent_cannot_submit_before_durable_commit()
    {
        var intent = Create();

        Assert.Throws<InvalidOperationException>(() => intent.TransitionTo(OrderIntentState.Submitting));
    }

    [Fact]
    public void Intent_cannot_claim_reservation_bound_without_a_valid_receipt()
    {
        var durable = Create().TransitionTo(OrderIntentState.Durable);

        Assert.Throws<InvalidOperationException>(() => durable.TransitionTo(OrderIntentState.ReservationBound));
    }

    [Fact]
    public void Reservation_binding_requires_matching_exact_amount_and_scope()
    {
        var durable = Create().TransitionTo(OrderIntentState.Durable);
        var receipt = CreateReceipt(durable);

        Assert.Equal(OrderIntentState.ReservationBound, durable.BindReservationReceipt(receipt).State);
        Assert.Throws<InvalidOperationException>(() => durable.BindReservationReceipt(
            receipt with { AmountNumerator = "101", ReceiptDigest = new string('0', 64) }));
        Assert.Throws<InvalidOperationException>(() => durable.BindReservationReceipt(CreateReceipt(durable, "101")));
    }

    [Fact]
    public void Unknown_intent_cannot_be_resubmitted_without_reconciliation()
    {
        var durable = Create().TransitionTo(OrderIntentState.Durable);
        var intent = durable
            .BindReservationReceipt(CreateReceipt(durable))
            .TransitionTo(OrderIntentState.Submitting)
            .TransitionTo(OrderIntentState.Unknown);

        Assert.Throws<InvalidOperationException>(() => intent.TransitionTo(OrderIntentState.Submitting));
    }

    [Fact]
    public void Unknown_intent_can_only_leave_unknown_through_reconciliation()
    {
        var durable = Create().TransitionTo(OrderIntentState.Durable);
        var intent = durable
            .BindReservationReceipt(CreateReceipt(durable))
            .TransitionTo(OrderIntentState.Submitting)
            .TransitionTo(OrderIntentState.Unknown);

        Assert.Equal(OrderIntentState.Reconciled, intent.TransitionTo(OrderIntentState.Reconciled).State);
    }

    private static OrderIntent Create(string symbol = "BTCUSDT", decimal amount = 100m) =>
        OrderIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), symbol,
            OrderIntentKind.Entry, amount, RequestedAmountUnit.QuoteNotional, Now, "test-idempotency-key");

    private static BcReservationReceiptV1 CreateReceipt(OrderIntent intent, string amountNumerator = "100")
    {
        var request = new BcReservationReceiptRequestV1(
            new BcReservationReceiptScopeV1(intent.AccountId, "SYNTHETIC", intent.DealId, 1, 1, intent.Id, intent.IdempotencyKey),
            Guid.NewGuid(), amountNumerator, "1", 1, "snapshot-1", new string('a', 64), 1, 1, new string('b', 64));
        return BcReservationReceiptCodec.Create(request, Guid.NewGuid(), Guid.NewGuid(), 2);
    }
}
