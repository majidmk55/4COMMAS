namespace FourCommas.Persistence.Entities;

public sealed class IntentReceiptBindingRow
{
    public Guid IntentId { get; set; }
    public Guid OperationId { get; set; }
    public int ContractVersion { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
    public string RequestDigest { get; set; } = string.Empty;
    public string ReceiptDigest { get; set; } = string.Empty;
    public string AccountScope { get; set; } = string.Empty;
    public string ExecutionScope { get; set; } = string.Empty;
    public long BoundIntentVersion { get; set; }
    public string RecoveryState { get; set; } = string.Empty;
    public string BindingState { get; set; } = "Validated";
    public string EvidenceReferencesJson { get; set; } = "[]";
    public string ReceiptPayloadJson { get; set; } = "{}";
    public DateTimeOffset BoundAtUtc { get; set; }
}
