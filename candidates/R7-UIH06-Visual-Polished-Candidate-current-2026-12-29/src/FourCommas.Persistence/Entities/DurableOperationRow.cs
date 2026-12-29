namespace FourCommas.Persistence.Entities;

public sealed class DurableOperationRow
{
    public Guid IntentId { get; set; }
    public Guid OperationId { get; set; }
    public int ContractVersion { get; set; }
    public string RequestDigest { get; set; } = string.Empty;
    public string AccountScope { get; set; } = string.Empty;
    public string ExecutionScope { get; set; } = string.Empty;
    public string RequestPayloadJson { get; set; } = "{}";
    public string State { get; set; } = "Prepared";
    public long IntentVersion { get; set; }
    public DateTimeOffset PreparedAtUtc { get; set; }
}
