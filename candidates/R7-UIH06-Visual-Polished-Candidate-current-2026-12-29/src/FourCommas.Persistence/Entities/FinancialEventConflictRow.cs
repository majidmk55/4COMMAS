namespace FourCommas.Persistence.Entities;

public sealed class FinancialEventConflictRow
{
    public Guid Id { get; set; }
    public Guid? OriginalEventId { get; set; }
    public string AccountScope { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string EventIdentity { get; set; } = string.Empty;
    public string AttemptedPayloadDigest { get; set; } = string.Empty;
    public string AttemptedCanonicalPayloadJson { get; set; } = "{}";
    public string AttemptedEventJson { get; set; } = "{}";
    public string ConflictCode { get; set; } = string.Empty;
    public DateTimeOffset ObservedAtUtc { get; set; }
}
