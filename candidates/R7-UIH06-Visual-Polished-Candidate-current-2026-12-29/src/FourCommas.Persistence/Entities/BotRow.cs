namespace FourCommas.Persistence.Entities;

public sealed class BotRow
{
    public Guid Id { get; set; }
    public Guid? AccountId { get; set; }
    public string? Environment { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ConfigurationJson { get; set; } = "{}";
    public int ConfigurationVersion { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
