namespace FourCommas.Persistence.Entities;

public sealed class DealRow
{
    public Guid Id { get; set; }
    public Guid BotId { get; set; }
    public Guid AccountId { get; set; }
    public string? Environment { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string State { get; set; } = "WaitingForSignal";
    public string ConfigurationSnapshotJson { get; set; } = "{}";
    public int ConfigurationVersion { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
