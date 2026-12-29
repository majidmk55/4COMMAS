namespace FourCommas.Host;

public sealed record SyntheticRecoveryItem(Guid DealId, string Classification, string DealState,
    string OperatorAction, Guid? IntentId = null, Guid? OperationId = null, string? Detail = null,
    bool AutomaticallyResumed = false);

public sealed record SyntheticRecoveryStatus(string State, DateTimeOffset ReconciledAtUtc,
    int RecoveredCount, int CompletedCount, int HeldCount, int OperatorReviewCount,
    int UnknownCount, int QuarantinedCount, IReadOnlyList<SyntheticRecoveryItem> Items)
{
    public bool MutationsAllowed => State == "reconciled" && HeldCount == 0 && OperatorReviewCount == 0;
}

/// <summary>Shared, Host-authoritative recovery gate and status snapshot for the synthetic lifecycle.</summary>
public sealed class SyntheticStartupReconciliation
{
    private SyntheticRecoveryStatus _status = new("not-started", DateTimeOffset.UtcNow,
        0, 0, 0, 0, 0, 0, []);

    internal SemaphoreSlim Gate { get; } = new(1, 1);
    public SyntheticRecoveryStatus Snapshot => Volatile.Read(ref _status);

    internal void Publish(SyntheticRecoveryStatus status) => Volatile.Write(ref _status, status);

    internal void MarkNeedsReconciliation(Guid dealId, string dealState, string detail)
    {
        var current = Snapshot;
        var items = current.Items.Where(x => x.DealId != dealId).Append(new SyntheticRecoveryItem(
            dealId, "RECONCILIATION_REQUIRED", dealState,
            "Refresh recovery status. Do not retry an unresolved order or release its reservation.",
            Detail: detail)).ToArray();
        Publish(new SyntheticRecoveryStatus("reconciliation-required", DateTimeOffset.UtcNow,
            current.RecoveredCount, current.CompletedCount, items.Length, items.Length,
            items.Count(x => x.Classification == "UNKNOWN_HELD"),
            items.Count(x => x.Classification == "INCONSISTENT_QUARANTINED"), items));
    }

    internal void RecordCompleted(SyntheticExecutionView result)
    {
        var current = Snapshot;
        var items = current.Items.Where(x => x.DealId != result.DealId).Append(new SyntheticRecoveryItem(
            result.DealId, "COMPLETED", "SyntheticOpen",
            "The Host verified the exact coordinator, W5, C, B06 and settlement records.",
            result.IntentId, result.OperationId, AutomaticallyResumed: false)).ToArray();
        Publish(new SyntheticRecoveryStatus("reconciled", DateTimeOffset.UtcNow,
            current.RecoveredCount, items.Length, 0, 0, 0, 0, items));
    }
}
