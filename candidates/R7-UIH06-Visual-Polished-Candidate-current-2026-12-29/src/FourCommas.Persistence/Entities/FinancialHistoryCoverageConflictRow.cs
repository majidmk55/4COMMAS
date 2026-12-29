namespace FourCommas.Persistence.Entities;

public sealed class FinancialHistoryCoverageConflictRow
{
    public Guid Id { get; set; }
    public Guid OriginalCoverageId { get; set; }
    public string AttemptedCoverageDigest { get; set; } = string.Empty;
    public string AttemptedEvidenceJson { get; set; } = "{}";
    public string ConflictCode { get; set; } = string.Empty;
    public DateTimeOffset ObservedAtUtc { get; set; }
}
