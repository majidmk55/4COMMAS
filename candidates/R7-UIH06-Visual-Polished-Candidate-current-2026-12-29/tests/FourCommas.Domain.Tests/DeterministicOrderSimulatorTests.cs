using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class DeterministicOrderSimulatorTests
{
    [Fact]
    public async Task Repeated_synthetic_intent_is_deterministic_and_does_not_duplicate_acceptance()
    {
        var simulator = new DeterministicOrderSimulator();
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var botId = Guid.NewGuid();
        var dealId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var firstIntent = OrderIntent.Create(botId, dealId, accountId, "BTCUSDT",
            OrderIntentKind.Entry, 100m, RequestedAmountUnit.QuoteNotional, now, "same-fixture-key");
        var replayIntent = OrderIntent.Create(botId, dealId, accountId, "BTCUSDT",
            OrderIntentKind.Entry, 100m, RequestedAmountUnit.QuoteNotional, now, "same-fixture-key");

        var first = await simulator.SubmitAsync(firstIntent);
        var replay = await simulator.SubmitAsync(replayIntent);

        Assert.Equal(first, replay);
        Assert.Equal(1, simulator.AcceptedCount);
        Assert.StartsWith("SIM-", first.VenueOrderId);
        Assert.Equal(OrderRecordStatus.Filled, first.Status);
    }

    [Fact]
    public async Task Reused_synthetic_key_with_changed_payload_is_rejected()
    {
        var simulator = new DeterministicOrderSimulator();
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var first = OrderIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BTCUSDT",
            OrderIntentKind.Entry, 100m, RequestedAmountUnit.QuoteNotional, now, "same-key");
        var conflicting = OrderIntent.Create(first.BotId, first.DealId, first.AccountId, "BTCUSDT",
            OrderIntentKind.Entry, 200m, RequestedAmountUnit.QuoteNotional, now, "same-key");

        _ = await simulator.SubmitAsync(first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => simulator.SubmitAsync(conflicting));
        Assert.Equal(1, simulator.AcceptedCount);
    }
}
