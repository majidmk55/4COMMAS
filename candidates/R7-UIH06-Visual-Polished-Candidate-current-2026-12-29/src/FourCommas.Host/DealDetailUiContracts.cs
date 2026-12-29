namespace FourCommas.Host;

/// <summary>Optional backend-owned sections for the deal detail page. Null means no verified contract is available.</summary>
public sealed record DealDetailOptionalSections(
    IReadOnlyList<OrderHistoryItem>? Orders,
    IReadOnlyList<FillHistoryItem>? Fills,
    TakeProfitStopLossView? TakeProfitStopLoss,
    FinancialSummaryView? FinancialSummary,
    DateTimeOffset? ObservedAtUtc);

public sealed record OrderHistoryItem(string OrderId, string Role, string Status, string? Quantity,
    string? FilledQuantity, DateTimeOffset? UpdatedAtUtc, string ReconciliationStatus);

public sealed record FillHistoryItem(string FillId, string OrderId, string Quantity,
    string ExecutionPrice, DateTimeOffset ExecutedAtUtc, string ReconciliationStatus);

public sealed record TakeProfitStopLossView(string? TakeProfitConfiguration, string? StopLossConfiguration,
    string? TakeProfitStatus, string? StopLossStatus, DateTimeOffset? ObservedAtUtc);

public sealed record FinancialSummaryView(string? InvestedAmount, string? RealizedPnl,
    string? UnrealizedPnl, string? Fees, string? Funding, string? SettlementStatus,
    DateTimeOffset? ObservedAtUtc, string Source);
