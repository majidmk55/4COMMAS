namespace FourCommas.Host;

/// <summary>Explicit local fixture authority for a single immutable deal revision.</summary>
public sealed record SyntheticExitFixturePolicy(Guid DealId, int StrategyRevision,
    decimal? TakeProfit, decimal? StopLoss, TimeSpan MaxAge);
