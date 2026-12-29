namespace FourCommas.Persistence.Entities;

public sealed class OrderIntentRow
{
    public Guid Id { get; set; }
    public Guid BotId { get; set; }
    public Guid DealId { get; set; }
    public Guid AccountId { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public decimal RequestedAmount { get; set; }
    public string AmountUnit { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
