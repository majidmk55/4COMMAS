namespace FourCommas.Persistence.Entities;

public sealed class FinancialSettlementReceiptEventRow
{
    public Guid ReceiptId { get; set; }
    public Guid FinancialEventId { get; set; }
    public string ContributionTreatment { get; set; } = string.Empty;
    public string ContributionNumerator { get; set; } = string.Empty;
    public string ContributionDenominator { get; set; } = "1";
}
