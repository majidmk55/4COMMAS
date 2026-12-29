namespace FourCommas.Persistence.Entities;

public sealed class FinancialHistoryCoverageRow
{
    public Guid CoverageId { get; set; }
    public string CoverageKeyDigest { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string SourceSystemId { get; set; } = string.Empty;
    public string AccountScope { get; set; } = string.Empty;
    public Guid DealId { get; set; }
    public string Environment { get; set; } = string.Empty;
    public string? DealScope { get; set; }
    public DateTimeOffset IntervalStartUtc { get; set; }
    public DateTimeOffset IntervalEndUtc { get; set; }
    public string SourceRevision { get; set; } = string.Empty;
    public string ResponseDigest { get; set; } = string.Empty;
    public int PageCount { get; set; }
    public int TotalReturnedCount { get; set; }
    public int FinalPageReturnedCount { get; set; }
    public int MaximumPageSize { get; set; }
    public bool Saturated { get; set; }
    public bool PaginationAmbiguous { get; set; }
    public bool ExhaustiveRetrievalVerified { get; set; }
    public string? ExhaustionContractReference { get; set; }
    public bool SequenceAuthorityDefined { get; set; }
    public long? FirstSequence { get; set; }
    public long? LastSequence { get; set; }
    public long SequenceGapCount { get; set; }
    public bool RecordsComplete { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
    public string ContractVersion { get; set; } = string.Empty;
    public string CanonicalEvidenceJson { get; set; } = "{}";
    public DateTimeOffset RecordedAtUtc { get; set; }
}
