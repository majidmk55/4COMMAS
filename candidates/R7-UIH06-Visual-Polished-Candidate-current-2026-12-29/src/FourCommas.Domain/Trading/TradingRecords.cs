namespace FourCommas.Domain.Trading;

public enum PositionSide { Long, Short }
public enum OrderRecordStatus { Unknown, Open, PartiallyFilled, Filled, Cancelled, Rejected }
public enum LedgerEntryKind { TradeFill, TradingFee, Funding, RealizedPnl, Adjustment }

/// <summary>Versioned immutable strategy snapshot; strategy behavior is supplied by later engine phases.</summary>
public sealed record StrategyVersion(Guid StrategyId, int Version, string ConfigurationJson, DateTimeOffset CreatedAtUtc)
{
    public static StrategyVersion Create(Guid strategyId, int version, string configurationJson, DateTimeOffset createdAtUtc)
    {
        if (strategyId == Guid.Empty || version < 1 || string.IsNullOrWhiteSpace(configurationJson) || createdAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Strategy identity, positive version, configuration and UTC creation time are required.");
        return new StrategyVersion(strategyId, version, configurationJson, createdAtUtc);
    }
}

/// <summary>Read-model observation only. It does not imply that a venue position was reconciled or owned.</summary>
public sealed record PositionSnapshot(Guid AccountId, string Symbol, PositionSide Side, decimal Quantity,
    RequestedAmountUnit QuantityUnit, decimal AverageEntryPrice, DateTimeOffset ObservedAtUtc)
{
    public static PositionSnapshot Create(Guid accountId, string symbol, PositionSide side, decimal quantity,
        RequestedAmountUnit quantityUnit, decimal averageEntryPrice, DateTimeOffset observedAtUtc)
    {
        if (accountId == Guid.Empty || string.IsNullOrWhiteSpace(symbol) || symbol.Any(char.IsWhiteSpace) ||
            !Enum.IsDefined(side) || !Enum.IsDefined(quantityUnit) || quantity <= 0 || averageEntryPrice <= 0 || observedAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Position snapshot identity, units, positive values and UTC observation time are required.");
        return new PositionSnapshot(accountId, symbol.Trim().ToUpperInvariant(), side, quantity, quantityUnit, averageEntryPrice, observedAtUtc);
    }
}

/// <summary>Normalized external-order observation; actual venue mapping belongs to a gated adapter.</summary>
public sealed record OrderRecord(Guid IntentId, string? VenueOrderId, OrderRecordStatus Status,
    decimal RequestedAmount, RequestedAmountUnit AmountUnit, DateTimeOffset ObservedAtUtc)
{
    public static OrderRecord Create(Guid intentId, string? venueOrderId, OrderRecordStatus status,
        decimal requestedAmount, RequestedAmountUnit amountUnit, DateTimeOffset observedAtUtc)
    {
        if (intentId == Guid.Empty || !Enum.IsDefined(status) || !Enum.IsDefined(amountUnit) ||
            requestedAmount <= 0 || observedAtUtc.Offset != TimeSpan.Zero ||
            (status is OrderRecordStatus.Open or OrderRecordStatus.PartiallyFilled or OrderRecordStatus.Filled) && string.IsNullOrWhiteSpace(venueOrderId))
            throw new ArgumentException("Order record identity, status, amount and UTC observation time are invalid.");
        return new OrderRecord(intentId, venueOrderId, status, requestedAmount, amountUnit, observedAtUtc);
    }
}

/// <summary>Exact decimal fill observation with identity scoped to its venue order.</summary>
public sealed record FillRecord(string VenueFillId, Guid IntentId, decimal Quantity, RequestedAmountUnit QuantityUnit,
    decimal Price, DateTimeOffset FilledAtUtc)
{
    public static FillRecord Create(string venueFillId, Guid intentId, decimal quantity, RequestedAmountUnit quantityUnit,
        decimal price, DateTimeOffset filledAtUtc)
    {
        if (string.IsNullOrWhiteSpace(venueFillId) || intentId == Guid.Empty || quantity <= 0 || price <= 0 ||
            !Enum.IsDefined(quantityUnit) || filledAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Fill identity, units, positive values and UTC time are required.");
        return new FillRecord(venueFillId, intentId, quantity, quantityUnit, price, filledAtUtc);
    }
}

/// <summary>Append-oriented financial journal fact. Sign/unit/currency interpretation is explicit; no net PnL is inferred here.</summary>
public sealed record LedgerEntry(Guid EntryId, Guid DealId, LedgerEntryKind Kind, decimal SignedAmount,
    string Currency, string SourceReference, DateTimeOffset OccurredAtUtc)
{
    public static LedgerEntry Create(Guid entryId, Guid dealId, LedgerEntryKind kind, decimal signedAmount,
        string currency, string sourceReference, DateTimeOffset occurredAtUtc)
    {
        if (entryId == Guid.Empty || dealId == Guid.Empty || !Enum.IsDefined(kind) ||
            string.IsNullOrWhiteSpace(currency) || currency.Length > 12 ||
            string.IsNullOrWhiteSpace(sourceReference) || occurredAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Ledger identity, kind, currency, source and UTC time are required.");
        return new LedgerEntry(entryId, dealId, kind, signedAmount, currency.Trim().ToUpperInvariant(), sourceReference, occurredAtUtc);
    }
}
