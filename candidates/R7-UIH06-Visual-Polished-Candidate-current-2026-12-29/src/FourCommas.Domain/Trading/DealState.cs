namespace FourCommas.Domain.Trading;

public enum DealState
{
    WaitingForSignal,
    EntryPending,
    EntryUnknown,
    Open,
    ExitWorking,
    NeedsReconcile,
    Quarantined,
    Closed
}
