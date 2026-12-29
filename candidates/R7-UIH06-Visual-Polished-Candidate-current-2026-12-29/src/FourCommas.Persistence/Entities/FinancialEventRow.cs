namespace FourCommas.Persistence.Entities;

public sealed class FinancialEventRow
{
    public Guid Id { get; set; }
    public string Source { get; set; } = string.Empty;
    public string SourceSystemId { get; set; } = string.Empty;
    public string NativeSourceId { get; set; } = string.Empty;
    public string AccountScope { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public Guid DealId { get; set; }
    public string Category { get; set; } = string.Empty;
    public string SourceRevision { get; set; } = string.Empty;
    public string SourceObservationId { get; set; } = string.Empty;
    public DateTimeOffset SourceObservedAtUtc { get; set; }
    public string? DealScope { get; set; }
    public long? DealRevision { get; set; }
    public string EventIdentity { get; set; } = string.Empty;
    public string Dimension { get; set; } = string.Empty;
    public string AmountNumerator { get; set; } = string.Empty;
    public string AmountDenominator { get; set; } = "1";
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; set; }
    public string? CorrectionOf { get; set; }
    public Guid? CorrectionParentId { get; set; }
    public string? CorrectionParentSourceRevision { get; set; }
    public string CorrectionTreatment { get; set; } = string.Empty;
    public string? CorrectionAuthorizationReference { get; set; }
    public string Attribution { get; set; } = string.Empty;
    public string ContractVersion { get; set; } = string.Empty;
    public string PayloadDigest { get; set; } = string.Empty;
    public string CanonicalPayloadJson { get; set; } = "{}";
    public string EvidenceReferencesJson { get; set; } = "[]";
    public bool EvidenceComplete { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
}
