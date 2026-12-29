namespace FourCommas.Domain.Trading;

public enum SyntheticExitTriggerStatus
{
    None, TakeProfit, StopLoss, InvalidQuote, InvalidLevels, AmbiguousOrder
}

public readonly record struct SyntheticExitTriggerDecision(SyntheticExitTriggerStatus Status);

/// <summary>Fixed LONG synthetic quote evaluation. No dispatch or persistence effects.</summary>
public static class SyntheticLongExitTrigger
{
    public static SyntheticExitTriggerDecision Evaluate(decimal? bid, decimal? ask,
        DateTimeOffset? observedAtUtc, long sequence, long previousSequence,
        DateTimeOffset nowUtc, TimeSpan maxAge, decimal? takeProfit, decimal? stopLoss)
    {
        if ((!takeProfit.HasValue && !stopLoss.HasValue) ||
            (takeProfit.HasValue && takeProfit.Value <= 0m) ||
            (stopLoss.HasValue && stopLoss.Value <= 0m))
            return new(SyntheticExitTriggerStatus.InvalidLevels);

        if (!bid.HasValue || !ask.HasValue || bid.Value <= 0m || ask.Value <= 0m ||
            bid.Value > ask.Value || !observedAtUtc.HasValue ||
            observedAtUtc.Value.Offset != TimeSpan.Zero || nowUtc.Offset != TimeSpan.Zero ||
            maxAge < TimeSpan.Zero || observedAtUtc.Value > nowUtc ||
            nowUtc - observedAtUtc.Value > maxAge || sequence <= 0 || previousSequence < 0)
            return new(SyntheticExitTriggerStatus.InvalidQuote);

        if (sequence <= previousSequence)
            return new(SyntheticExitTriggerStatus.AmbiguousOrder);

        // A single valid observation may satisfy both levels. The owner selects SL first.
        if (stopLoss.HasValue && ask.Value <= stopLoss.Value)
            return new(SyntheticExitTriggerStatus.StopLoss);
        if (takeProfit.HasValue && bid.Value >= takeProfit.Value)
            return new(SyntheticExitTriggerStatus.TakeProfit);
        return new(SyntheticExitTriggerStatus.None);
    }
}
