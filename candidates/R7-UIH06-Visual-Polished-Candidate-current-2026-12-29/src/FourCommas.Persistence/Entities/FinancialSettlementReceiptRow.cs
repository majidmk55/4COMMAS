namespace FourCommas.Persistence.Entities;

public sealed class FinancialSettlementReceiptRow
{
    public Guid Id { get; set; }
    public string SettlementIdentity { get; set; } = string.Empty;
    public int Revision { get; set; }
    public string AccountScope { get; set; } = string.Empty;
    public Guid DealId { get; set; }
    public string Environment { get; set; } = string.Empty;
    public string? DealScope { get; set; }
    public DateTimeOffset HistoryStartUtc { get; set; }
    public DateTimeOffset HistoryEndUtc { get; set; }
    public string SourceContractRevision { get; set; } = string.Empty;
    public string RequestDigest { get; set; } = string.Empty;
    public string InputEventDigest { get; set; } = string.Empty;
    public string CoverageDigest { get; set; } = string.Empty;
    public string TotalsJson { get; set; } = "{}";
    public string CanonicalReceiptJson { get; set; } = "{}";
    public string ReceiptDigest { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
