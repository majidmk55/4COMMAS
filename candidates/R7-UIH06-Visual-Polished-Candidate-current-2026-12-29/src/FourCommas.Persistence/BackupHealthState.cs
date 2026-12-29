namespace FourCommas.Persistence;

public sealed class BackupHealthState
{
    private readonly object sync = new();
    private DateTimeOffset? lastSuccessUtc;
    private int consecutiveFailures;
    private string? lastFailureCode;

    public void RecordSuccess(DateTimeOffset atUtc)
    {
        lock (sync)
        {
            lastSuccessUtc = atUtc;
            consecutiveFailures = 0;
            lastFailureCode = null;
        }
    }

    public void RecordFailure(string safeCode)
    {
        lock (sync)
        {
            consecutiveFailures++;
            lastFailureCode = safeCode;
        }
    }

    public BackupHealthSnapshot Snapshot(DateTimeOffset nowUtc)
    {
        lock (sync)
        {
            var recent = lastSuccessUtc is { } last && nowUtc >= last && nowUtc - last <= TimeSpan.FromMinutes(10);
            return new BackupHealthSnapshot(lastSuccessUtc, consecutiveFailures, lastFailureCode,
                CanIncreaseRisk: recent && consecutiveFailures < 2);
        }
    }
}

public sealed record BackupHealthSnapshot(
    DateTimeOffset? LastSuccessUtc,
    int ConsecutiveFailures,
    string? LastFailureCode,
    bool CanIncreaseRisk);
