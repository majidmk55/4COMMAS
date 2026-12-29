using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Trading;

public enum DcaCoordinatorDecision { Accepted, Duplicate, Blocked, Rejected, Quarantined }
public enum DcaCoordinatedOrderState { Durable, Unknown, Acknowledged, PartiallyFilled, Filled, Cancelled, Rejected }
public enum DcaObservationSource { RestSnapshot, WebSocketHint, LocalSynthetic }

/// <summary>Full identity boundary for one LONG deal generation. Environment names are caller-defined labels, not venue claims.</summary>
public sealed record DcaExecutionScope(Guid AccountId, string Environment, string Symbol, Guid BotId, Guid DealId,
    int Generation, StrategyVersion Strategy, PositionSide Side)
{
    public string Key => string.Join("|", AccountId.ToString("N"), Environment, Symbol, BotId.ToString("N"),
        DealId.ToString("N"), Generation, Strategy.StrategyId.ToString("N"), Strategy.Version);

    public bool IsValid => AccountId != Guid.Empty && BotId != Guid.Empty && DealId != Guid.Empty &&
        Generation > 0 && Strategy is not null && Strategy.StrategyId != Guid.Empty && Strategy.Version > 0 &&
        !string.IsNullOrWhiteSpace(Environment) && !Environment.Any(char.IsWhiteSpace) &&
        !string.IsNullOrWhiteSpace(Symbol) && !Symbol.Any(char.IsWhiteSpace) && Side == PositionSide.Long;

    public static DcaExecutionScope Create(Guid accountId, string environment, string symbol, Guid botId, Guid dealId,
        int generation, StrategyVersion strategy, PositionSide side)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        var scope = new DcaExecutionScope(accountId, environment.Trim(), symbol.Trim().ToUpperInvariant(), botId,
            dealId, generation, strategy, side);
        if (!scope.IsValid) throw new ArgumentException("DCA scope must be complete, versioned and LONG-only.");
        return scope;
    }
}

/// <summary>Candidate collaborator result. It carries no authority until produced by the separately approved collaborator.</summary>
public sealed record DcaNumericEvidence(bool Known, bool Representable, decimal? ExactAmount,
    DateTimeOffset ObservedAtUtc, string EvidenceId);
public sealed record DcaRiskEvidence(bool Approved, bool Fresh, decimal? ExactAllowance,
    DateTimeOffset ObservedAtUtc, string EvidenceId, string ScopeKey);

public sealed record DcaOrderCommand(DcaExecutionScope Scope, long ExpectedVersion, long Sequence, Guid EventId,
    OrderIntentKind Kind, int LadderIndex, int? ApprovedAveragingOrderLimit, decimal Amount,
    RequestedAmountUnit AmountUnit, string ClientOrderId, DcaNumericEvidence Numeric,
    DcaRiskEvidence? Risk = null, decimal? RequiredRiskNotional = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DcaRiskContractV2? RiskV2 = null);

/// <summary>Wraps the accepted OrderIntent with generation and role metadata without changing shared P8-B types.</summary>
public sealed record DcaScopedIntent(DcaExecutionScope Scope, OrderIntent Intent, int LadderIndex,
    int? ApprovedAveragingOrderLimit, long Sequence, long AggregateVersion, Guid CreationEventId,
    DcaCoordinatedOrderState State, string CommandFingerprint, DcaDispatchBinding? DispatchBinding = null)
{
    public decimal ExecutedQuantity { get; init; }
    public decimal RemainingQuantity => Math.Max(0m, Intent.RequestedAmount - ExecutedQuantity);
}

public sealed record DcaDispatchBinding(DcaExecutionScope Scope, decimal Amount, RequestedAmountUnit AmountUnit,
    DcaNumericEvidence Numeric, DcaRiskEvidence? Risk, decimal? RequiredRiskNotional,
    int? ApprovedAveragingOrderLimit, int LadderIndex,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DcaRiskContractV2? RiskV2 = null);

public sealed record DcaRecoverySnapshot(string ScopeKey, bool Complete, long Version, long Sequence,
    IReadOnlyList<DcaScopedIntent> Intents, IReadOnlyDictionary<Guid, string> EventFingerprints,
    IReadOnlyList<DcaFillObservation> Fills, decimal ExposureQuantity, bool ExposureKnown, bool BotStopped,
    bool Quarantined, string? QuarantineReason, bool LadderExhausted, int? ApprovedAveragingOrderLimit,
    IReadOnlyList<DcaAcknowledgementObservation>? Acknowledgements = null);

public sealed record DcaJournalResult(bool Written, string ReceiptId);
public interface IDcaIntentJournal
{
    DcaJournalResult PersistIntent(DcaScopedIntent intent);
    DcaJournalResult MarkUnknownBeforeEffect(Guid intentId, string scopeKey, long expectedAggregateVersion);
    DcaJournalResult PersistObservation(DcaRecoverySnapshot snapshot, Guid eventId, string fingerprint,
        long expectedAggregateVersion);
    IReadOnlyList<DcaScopedIntent> LoadScope(string scopeKey);
    IReadOnlyDictionary<Guid, string> LoadEventFingerprints(string scopeKey);
    DcaRecoverySnapshot? LoadRecovery(string scopeKey) => null;
    DcaJournalResult PersistRecovery(DcaRecoverySnapshot snapshot, long expectedAggregateVersion) => new(false, "");
}

/// <summary>This seam is for a synthetic sink in this candidate. It is not a venue adapter.</summary>
public interface IDcaSyntheticOrderSink { void Dispatch(DcaScopedIntent intent); }
public interface IDcaSettlementReceiptValidator { bool IsValid(DcaExecutionScope scope, DcaSettlementReceipt receipt); }

public sealed record DcaCoordinatorResult(DcaCoordinatorDecision Decision, string Code, long Version,
    Guid? IntentId = null, decimal ExposureQuantity = 0, DcaClosureRequest? ClosureRequest = null)
{
    public bool ExposureKnown { get; init; }
}
public sealed record DcaFillObservation(DcaExecutionScope Scope, DcaObservationSource Source, string EvidenceId,
    DateTimeOffset ObservedAtUtc, Guid EventId, long Sequence, long ExpectedVersion,
    Guid IntentId, string VenueFillId, decimal Quantity, RequestedAmountUnit QuantityUnit, decimal Price,
    DateTimeOffset FilledAtUtc, bool OrderTerminalAfterFill);
public sealed record DcaAcknowledgementObservation(DcaExecutionScope Scope, DcaObservationSource Source,
    DateTimeOffset ObservedAtUtc, Guid EventId, long Sequence, long ExpectedVersion, Guid IntentId, string EvidenceId);
public sealed record DcaTerminalOrderObservation(DcaExecutionScope Scope, DcaObservationSource Source,
    string EvidenceId, DateTimeOffset ObservedAtUtc, Guid EventId, long Sequence,
    long ExpectedVersion, Guid IntentId, OrderRecordStatus Status);
public sealed record DcaReconciliationEvidence(DcaExecutionScope Scope, DcaObservationSource Source,
    string EvidenceId, DateTimeOffset ObservedAtUtc, bool CoverageComplete, bool Consistent,
    decimal PositionQuantity, IReadOnlySet<string> AttributedFillIds, bool LiquidationConfirmed = false);
public sealed record DcaLadderExhaustionEvidence(DcaExecutionScope Scope, DcaObservationSource Source,
    string EvidenceId, DateTimeOffset ObservedAtUtc, int DeepestAveragingIndex,
    IReadOnlySet<int> FilledAveragingIndices, bool PriceBeyondDeepest);
public sealed record DcaSettlementReceipt(string ReceiptId, string ScopeKey, string SettlementReference,
    DateTimeOffset SettledAtUtc);
public sealed record DcaClosureEvidence(DcaReconciliationEvidence FlatPosition,
    IReadOnlySet<Guid> TerminalOrderIds, IReadOnlySet<string> ReconciledFillIds,
    DcaSettlementReceipt SettlementReceipt);
public sealed record DcaClosureRequest(string ScopeKey, IReadOnlyList<Guid> OrderIds,
    IReadOnlyList<string> FillIds, string SettlementReceiptId, string EvidenceId);

/// <summary>
/// Isolated, fake-backed coordination candidate. It owns no persistence implementation, risk formula,
/// Numeric Core, adapter, reducer, or release operation.
/// </summary>
public sealed class DcaOrderCoordinator
{
    private readonly DcaExecutionScope _scope;
    private readonly IDcaIntentJournal _journal;
    private readonly IDcaSyntheticOrderSink _sink;
    private readonly IDcaSettlementReceiptValidator _settlementValidator;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _evidenceMaxAge;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DcaScopedIntent> _intents = [];
    private readonly Dictionary<Guid, string> _eventFingerprints = [];
    private readonly Dictionary<string, DcaFillObservation> _fills = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, DcaAcknowledgementObservation> _acknowledgements = [];
    private decimal _exposureQuantity;
    private bool _exposureKnown;
    private long _version;
    private long _sequence;
    private bool _botStopped;
    private bool _quarantined;
    private bool _ladderExhausted;
    private bool _recoveryBlocked;
    private string? _quarantineReason;
    private int? _approvedMaxAveragingOrders;

    public DcaOrderCoordinator(DcaExecutionScope scope, IDcaIntentJournal journal, IDcaSyntheticOrderSink sink,
        IDcaSettlementReceiptValidator settlementValidator, Func<DateTimeOffset>? utcNow = null,
        TimeSpan? evidenceMaxAge = null)
    {
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        if (!scope.IsValid) throw new ArgumentException("Invalid or non-LONG DCA scope.", nameof(scope));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _settlementValidator = settlementValidator ?? throw new ArgumentNullException(nameof(settlementValidator));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _evidenceMaxAge = evidenceMaxAge ?? TimeSpan.FromSeconds(30);
        if (_evidenceMaxAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(evidenceMaxAge));
        var recovery = _journal.LoadRecovery(scope.Key);
        if (recovery is null || !recovery.Complete || recovery.ScopeKey != scope.Key)
        {
            _recoveryBlocked = true;
            _quarantined = true;
            _quarantineReason = "RECOVERY_EVIDENCE_INCOMPLETE";
            return;
        }
        try
        {
            var journalIntents = _journal.LoadScope(scope.Key);
            var journalEvents = _journal.LoadEventFingerprints(scope.Key);
            if (!JournalIntentsMatch(journalIntents, recovery.Intents) ||
                journalEvents.Count != recovery.EventFingerprints.Count ||
                recovery.EventFingerprints.Any(x => !journalEvents.TryGetValue(x.Key, out var value) || value != x.Value))
                throw new InvalidDataException("Intent/event journal and recovery snapshot disagree.");
            Restore(recovery);
        }
        catch (Exception)
        {
            _recoveryBlocked = true;
            _quarantined = true;
            _quarantineReason = "RECOVERY_EVIDENCE_CONTRADICTORY";
            _exposureKnown = false;
        }
    }

    public long Version { get { lock (_gate) return _version; } }
    public decimal ExposureQuantity { get { lock (_gate) return _exposureQuantity; } }
    public bool ExposureKnown { get { lock (_gate) return _exposureKnown; } }
    public bool IsQuarantined { get { lock (_gate) return _quarantined; } }
    public bool IsRecoveryBlocked { get { lock (_gate) return _recoveryBlocked; } }
    public string? QuarantineReason { get { lock (_gate) return _quarantineReason; } }
    public bool IsBotStopped { get { lock (_gate) return _botStopped; } }
    public bool IsLadderExhausted { get { lock (_gate) return _ladderExhausted; } }
    public IReadOnlyCollection<DcaScopedIntent> Intents { get { lock (_gate) return new ReadOnlyCollection<DcaScopedIntent>(_intents.Values.ToList()); } }

    public DcaCoordinatorResult StopBot(long expectedVersion)
    { lock (_gate) return StopBotLocked(expectedVersion); }

    private DcaCoordinatorResult StopBotLocked(long expectedVersion)
    {
        if (!CheckVersion(expectedVersion)) return Result(DcaCoordinatorDecision.Rejected, "STALE_VERSION");
        if (_quarantined) return Result(DcaCoordinatorDecision.Quarantined, "SCOPE_QUARANTINED");
        _botStopped = true;
        return Bump(DcaCoordinatorDecision.Accepted, "BOT_STOPPED_NEW_DEALS_BLOCKED");
    }

    public DcaCoordinatorResult CheckNewDeal(DcaExecutionScope proposedScope)
    { lock (_gate) return CheckNewDealLocked(proposedScope); }

    private DcaCoordinatorResult CheckNewDealLocked(DcaExecutionScope proposedScope)
    {
        if (proposedScope is null || !proposedScope.IsValid || proposedScope.AccountId != _scope.AccountId ||
            proposedScope.Environment != _scope.Environment || proposedScope.BotId != _scope.BotId)
            return Result(DcaCoordinatorDecision.Rejected, "SCOPE_MISMATCH");
        if (_quarantined) return Result(DcaCoordinatorDecision.Quarantined, "SCOPE_QUARANTINED");
        if (_intents.Values.Any(x => x.State == DcaCoordinatedOrderState.Unknown))
            return Result(DcaCoordinatorDecision.Blocked, "UNKNOWN_DISPATCH_BLOCKS_NEW_EXPOSURE");
        return _botStopped ? Result(DcaCoordinatorDecision.Blocked, "BOT_STOPPED_NEW_DEALS_BLOCKED") :
            Result(DcaCoordinatorDecision.Accepted, "NEW_DEAL_ADMISSION_OPEN");
    }

    public DcaCoordinatorResult CreateIntent(DcaOrderCommand command)
    { lock (_gate) return CreateIntentLocked(command); }

    private DcaCoordinatorResult CreateIntentLocked(DcaOrderCommand command)
    {
        if (command is null) return Result(DcaCoordinatorDecision.Rejected, "INVALID_COMMAND");
        var fingerprint = Fingerprint(command);
        if (_eventFingerprints.TryGetValue(command.EventId, out var seen))
            return seen == fingerprint ? Result(DcaCoordinatorDecision.Duplicate, "DUPLICATE_COMMAND") : Quarantine("CONFLICTING_EVENT_ID");
        if (_quarantined) return Result(DcaCoordinatorDecision.Quarantined, "SCOPE_QUARANTINED");
        if (!CheckVersion(command.ExpectedVersion)) return Result(DcaCoordinatorDecision.Rejected, "STALE_VERSION");
        if (command.Scope is null) return Result(DcaCoordinatorDecision.Rejected, "SCOPE_MISMATCH");
        if ((command.Scope with { Strategy = _scope.Strategy }) != _scope)
            return Result(DcaCoordinatorDecision.Rejected, "SCOPE_MISMATCH");
        if (command.Scope.Strategy != _scope.Strategy)
            return Result(DcaCoordinatorDecision.Rejected, "STALE_STRATEGY_REVISION");
        if (command.EventId == Guid.Empty || command.Sequence != _sequence + 1 || command.Amount <= 0 ||
            string.IsNullOrWhiteSpace(command.ClientOrderId) || !Enum.IsDefined(command.Kind) || !Enum.IsDefined(command.AmountUnit))
            return Result(DcaCoordinatorDecision.Rejected, "INVALID_SEQUENCE_OR_IDENTITY");
        if (_intents.Values.Any(x => x.Intent.IdempotencyKey == command.ClientOrderId))
            return Result(DcaCoordinatorDecision.Rejected, "CLIENT_ORDER_ID_REUSE_BLOCKED");
        if (_botStopped && command.Kind == OrderIntentKind.Entry)
            return Result(DcaCoordinatorDecision.Blocked, "BOT_STOPPED_NEW_DEALS_BLOCKED");
        if (_botStopped && command.Kind == OrderIntentKind.Averaging)
            return Result(DcaCoordinatorDecision.Blocked, "STOP_AO_POLICY_UNAPPROVED");
        if (command.Kind == OrderIntentKind.Averaging &&
            (command.ApprovedAveragingOrderLimit is null || command.LadderIndex < 1 ||
             command.LadderIndex > command.ApprovedAveragingOrderLimit.Value))
            return Result(DcaCoordinatorDecision.Blocked, "AO_BOUND_UNKNOWN_OR_EXCEEDED");
        if (command.Kind == OrderIntentKind.Averaging)
        {
            var existingAoIndices = _intents.Values.Where(x => x.Intent.Kind == OrderIntentKind.Averaging)
                .Select(x => x.LadderIndex).ToHashSet();
            if (existingAoIndices.Contains(command.LadderIndex))
                return Result(DcaCoordinatorDecision.Rejected, "AO_INDEX_ALREADY_INTENTED");
            if (command.LadderIndex != existingAoIndices.Count + 1)
                return Result(DcaCoordinatorDecision.Blocked, "AO_SEQUENCE_GAP");
        }
        if (command.Kind == OrderIntentKind.Averaging && _approvedMaxAveragingOrders is not null &&
            _approvedMaxAveragingOrders != command.ApprovedAveragingOrderLimit)
            return Result(DcaCoordinatorDecision.Blocked, "AO_BOUND_REVISION_MISMATCH");
        if (command.Kind != OrderIntentKind.Averaging && command.Kind != OrderIntentKind.Entry && command.LadderIndex != 0)
            return Result(DcaCoordinatorDecision.Rejected, "INVALID_ORDER_ROLE_INDEX");
        if (!ValidNumeric(command.Numeric, command.Amount)) return Result(DcaCoordinatorDecision.Blocked, "NUMERIC_RESULT_UNKNOWN_OR_STALE");
        if (command.Kind is (OrderIntentKind.Entry or OrderIntentKind.Averaging) && (command.Risk is not null || command.RequiredRiskNotional is not null || command.RiskV2 is null || !command.RiskV2.IsValid(_scope, _utcNow(), _evidenceMaxAge) || !command.RiskV2.MapsBaseQuantityExactly(command.Amount)))
            return Result(DcaCoordinatorDecision.Blocked, "RISK_V2_INVALID_OR_LEGACY_UNSUPPORTED");
        if (command.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity)
            return Result(DcaCoordinatorDecision.Blocked, "AMOUNT_UNIT_NOT_VERIFIED_FOR_DISPATCH");
        if (command.Kind == OrderIntentKind.Averaging && _exposureQuantity <= 0)
            return Result(DcaCoordinatorDecision.Blocked, "AVERAGING_WITHOUT_ATTRIBUTED_EXPOSURE");
        if (command.Kind is (OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) && _exposureQuantity <= 0)
            return Result(DcaCoordinatorDecision.Blocked, "EXIT_WITHOUT_ATTRIBUTED_EXPOSURE");
        if (command.Kind is (OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) && command.Amount > _exposureQuantity)
            return Result(DcaCoordinatorDecision.Blocked, "EXIT_QUANTITY_EXCEEDS_ESTABLISHED_EXPOSURE");
        if (command.Kind is (OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) &&
            _intents.Values.Any(x => x.Intent.Kind is (OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) && !IsTerminal(x.State)))
            return Result(DcaCoordinatorDecision.Blocked, "PRIOR_EXIT_NOT_TERMINAL");
        if (_intents.Values.Any(x => x.State == DcaCoordinatedOrderState.Unknown))
            return Result(DcaCoordinatorDecision.Blocked, "UNKNOWN_DISPATCH_BLOCKS_NEW_EXPOSURE");
        if (command.Kind == OrderIntentKind.Entry && _intents.Count > 0)
            return Result(DcaCoordinatorDecision.Blocked, "DEAL_ENTRY_ALREADY_EXISTS");
        var order = OrderIntent.Create(_scope.BotId, _scope.DealId, _scope.AccountId, _scope.Symbol,
            command.Kind, command.Amount, command.AmountUnit, _utcNow(), command.ClientOrderId);
        var scoped = new DcaScopedIntent(_scope, order.TransitionTo(OrderIntentState.Durable), command.LadderIndex,
            command.ApprovedAveragingOrderLimit, command.Sequence, _version + 1, command.EventId,
            DcaCoordinatedOrderState.Durable, fingerprint, new DcaDispatchBinding(command.Scope, command.Amount,
                command.AmountUnit, command.Numeric, command.Risk, command.RequiredRiskNotional,
                command.ApprovedAveragingOrderLimit, command.LadderIndex, command.RiskV2));
        var receipt = _journal.PersistIntent(scoped);
        if (!receipt.Written || string.IsNullOrWhiteSpace(receipt.ReceiptId))
            return Result(DcaCoordinatorDecision.Blocked, "DURABLE_INTENT_NOT_CONFIRMED");
        _intents.Add(order.Id, scoped);
        if (command.Kind == OrderIntentKind.Averaging) _approvedMaxAveragingOrders ??= command.ApprovedAveragingOrderLimit;
        _eventFingerprints.Add(command.EventId, fingerprint);
        _sequence = command.Sequence;
        return Bump(DcaCoordinatorDecision.Accepted, "INTENT_DURABLE", order.Id);
    }

    public DcaCoordinatorResult ClaimDispatch(Guid intentId, long expectedVersion)
    { lock (_gate) return ClaimDispatchLocked(intentId, expectedVersion); }

    private DcaCoordinatorResult ClaimDispatchLocked(Guid intentId, long expectedVersion)
    {
        if (_quarantined) return Result(DcaCoordinatorDecision.Quarantined, "UNKNOWN_OR_CONFLICT_BLOCKS_DISPATCH");
        if (!CheckVersion(expectedVersion)) return Result(DcaCoordinatorDecision.Rejected, "STALE_VERSION");
        if (!_intents.TryGetValue(intentId, out var intent) || intent.Scope != _scope)
            return Result(DcaCoordinatorDecision.Rejected, "INTENT_SCOPE_MISMATCH");
        if (intent.State != DcaCoordinatedOrderState.Durable)
            return Result(DcaCoordinatorDecision.Blocked, "MUTATION_RETRY_PROHIBITED", intentId);
        if (_botStopped && intent.Intent.Kind == OrderIntentKind.Entry)
            return Result(DcaCoordinatorDecision.Blocked, "BOT_STOPPED_NEW_DEALS_BLOCKED");
        if (_botStopped && intent.Intent.Kind == OrderIntentKind.Averaging)
            return Result(DcaCoordinatorDecision.Blocked, "STOP_AO_POLICY_UNAPPROVED");
        if (!DispatchBindingValid(intent)) return Result(DcaCoordinatorDecision.Blocked, "DISPATCH_EVIDENCE_STALE_OR_MISMATCHED");
        if (_intents.Values.Any(x => x.State == DcaCoordinatedOrderState.Unknown))
            return Result(DcaCoordinatorDecision.Blocked, "UNKNOWN_DISPATCH_BLOCKS_NEW_EXPOSURE");
        var receipt = _journal.MarkUnknownBeforeEffect(intentId, _scope.Key, expectedVersion);
        if (!receipt.Written || string.IsNullOrWhiteSpace(receipt.ReceiptId))
            return Result(DcaCoordinatorDecision.Blocked, "UNKNOWN_STATE_NOT_DURABLE");
        _intents[intentId] = intent with { State = DcaCoordinatedOrderState.Unknown, AggregateVersion = _version + 1 };
        _version++;
        if (!PersistRecovery(journalAlreadyAdvanced: true)) return Result(DcaCoordinatorDecision.Blocked, "RECOVERY_STATE_NOT_DURABLE", intentId);
        try { _sink.Dispatch(_intents[intentId]); }
        catch { return Result(DcaCoordinatorDecision.Blocked, "DISPATCH_RESULT_UNKNOWN_NO_RETRY", intentId); }
        return Result(DcaCoordinatorDecision.Accepted, "UNKNOWN_BEFORE_SYNTHETIC_EFFECT", intentId);
    }

    public DcaCoordinatorResult ObserveAcknowledgement(DcaExecutionScope scope, DcaObservationSource source,
        DateTimeOffset observedAtUtc, Guid eventId, long sequence,
        long expectedVersion, Guid intentId, string evidenceId)
    { lock (_gate) return ObserveAcknowledgementLocked(scope, source, observedAtUtc, eventId, sequence, expectedVersion, intentId, evidenceId); }

    private DcaCoordinatorResult ObserveAcknowledgementLocked(DcaExecutionScope scope, DcaObservationSource source,
        DateTimeOffset observedAtUtc, Guid eventId, long sequence,
        long expectedVersion, Guid intentId, string evidenceId)
    {
        var commandFingerprint = StableFingerprint("ACK", new { Scope = scope?.Key, IntentId = intentId,
            Source = source, ObservedAtUtc = observedAtUtc, EventId = eventId, Sequence = sequence,
            ExpectedVersion = expectedVersion, EvidenceId = evidenceId });
        var dedup = Deduplicate(eventId, commandFingerprint);
        if (dedup is not null) return dedup;
        if (!CheckVersion(expectedVersion)) return Result(DcaCoordinatorDecision.Rejected, "STALE_VERSION");
        if (scope != _scope || source == DcaObservationSource.WebSocketHint || !Enum.IsDefined(source) ||
            !Fresh(observedAtUtc) || sequence != _sequence + 1 || string.IsNullOrWhiteSpace(evidenceId) ||
            !_intents.TryGetValue(intentId, out var intent) || intent.State != DcaCoordinatedOrderState.Unknown)
            return Result(DcaCoordinatorDecision.Rejected, "ACK_SCOPE_SEQUENCE_OR_STATE_INVALID");
        var updated = intent with { State = DcaCoordinatedOrderState.Acknowledged, Sequence = sequence, AggregateVersion = _version + 1 };
        var acknowledgementObservation = new DcaAcknowledgementObservation(scope, source, observedAtUtc,
            eventId, sequence, expectedVersion, intentId, evidenceId);
        var candidate = BuildObservationSnapshot(updated, eventId, commandFingerprint, sequence,
            acknowledgement: acknowledgementObservation);
        if (!PersistObservation(candidate, eventId, commandFingerprint))
            return Result(DcaCoordinatorDecision.Blocked, "ACK_EVIDENCE_NOT_DURABLE", intentId);
        _intents[intentId] = updated;
        _acknowledgements.Add(eventId, acknowledgementObservation);
        return Bump(DcaCoordinatorDecision.Accepted, "ACK_IS_NOT_FILL", intentId);
    }

    public DcaCoordinatorResult ApplyFill(DcaFillObservation fill)
    { lock (_gate) return ApplyFillLocked(fill); }

    private DcaCoordinatorResult ApplyFillLocked(DcaFillObservation fill)
    {
        if (fill is null) return Result(DcaCoordinatorDecision.Rejected, "INVALID_FILL");
        var fingerprint = Fingerprint(fill);
        var dedup = Deduplicate(fill.EventId, fingerprint);
        if (dedup is not null) return dedup;
        if (_quarantined) return Result(DcaCoordinatorDecision.Quarantined, "SCOPE_QUARANTINED");
        if (!CheckVersion(fill.ExpectedVersion)) return Result(DcaCoordinatorDecision.Rejected, "STALE_VERSION");
        if (fill.Scope != _scope || fill.Source == DcaObservationSource.WebSocketHint || !Enum.IsDefined(fill.Source) ||
            !Fresh(fill.ObservedAtUtc) || string.IsNullOrWhiteSpace(fill.EvidenceId) ||
            fill.Sequence != _sequence + 1 || fill.EventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(fill.VenueFillId) || fill.Quantity <= 0 || fill.Price <= 0 ||
            fill.FilledAtUtc.Offset != TimeSpan.Zero || fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity)
            return Result(DcaCoordinatorDecision.Blocked, "FILL_SCOPE_SEQUENCE_OR_UNIT_UNKNOWN");
        if (!_intents.TryGetValue(fill.IntentId, out var intent) || intent.State is not
            (DcaCoordinatedOrderState.Unknown or DcaCoordinatedOrderState.Acknowledged or DcaCoordinatedOrderState.PartiallyFilled or
             DcaCoordinatedOrderState.Filled or DcaCoordinatedOrderState.Cancelled or DcaCoordinatedOrderState.Rejected))
            return Result(DcaCoordinatorDecision.Rejected, "FILL_WITHOUT_CLAIMED_INTENT");
        if (_fills.TryGetValue(fill.VenueFillId, out var existing))
            return existing == fill ? Result(DcaCoordinatorDecision.Duplicate, "DUPLICATE_FILL") : Quarantine("CONFLICTING_FILL_ID");
        var isExit = intent.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss;
        try { _ = checked(fill.Quantity * fill.Price); }
        catch (OverflowException) { return Quarantine("FILL_ARITHMETIC_OVERFLOW"); }
        decimal priorOrderQty = 0;
        var arithmeticOverflow = false;
        try { foreach (var prior in _fills.Values.Where(x => x.IntentId == fill.IntentId)) priorOrderQty = checked(priorOrderQty + prior.Quantity); }
        catch (OverflowException) { arithmeticOverflow = true; priorOrderQty = intent.ExecutedQuantity; }
        decimal newExecuted = intent.ExecutedQuantity;
        try { newExecuted = checked(priorOrderQty + fill.Quantity); }
        catch (OverflowException) { arithmeticOverflow = true; }
        var exceedsOrder = arithmeticOverflow || priorOrderQty > intent.Intent.RequestedAmount - fill.Quantity;
        var nextExposure = _exposureQuantity;
        try { nextExposure = checked(_exposureQuantity + (isExit ? -fill.Quantity : fill.Quantity)); }
        catch (OverflowException) { arithmeticOverflow = true; }
        var lateAfterTerminal = IsTerminal(intent.State);
        var updated = intent with { State = lateAfterTerminal ? intent.State :
                fill.OrderTerminalAfterFill ? DcaCoordinatedOrderState.Filled : DcaCoordinatedOrderState.PartiallyFilled,
            Sequence = fill.Sequence, AggregateVersion = _version + 1, ExecutedQuantity = newExecuted };
        var quarantineReason = arithmeticOverflow ? "FILL_ARITHMETIC_OVERFLOW_RECORDED_RECOVERY_REQUIRED" :
            lateAfterTerminal ? "FILL_AFTER_TERMINAL_ORDER_RECORDED_RECONCILIATION_REQUIRED" :
            exceedsOrder ? "CUMULATIVE_ORDER_OVERFILL_RECORDED_RECOVERY_REQUIRED" :
            isExit && nextExposure < 0 ? "EXIT_FILL_EXCEEDS_ATTRIBUTED_EXPOSURE_RECORDED" :
            fill.OrderTerminalAfterFill && updated.ExecutedQuantity != updated.Intent.RequestedAmount
                ? "FILLED_TERMINAL_QUANTITY_MISMATCH_RECORDED" : null;
        var candidate = BuildObservationSnapshot(updated, fill.EventId, fingerprint, fill.Sequence,
            fill, arithmeticOverflow ? _exposureQuantity : nextExposure, !arithmeticOverflow && _exposureKnown,
            quarantineReason is not null, quarantineReason);
        if (!PersistObservation(candidate, fill.EventId, fingerprint))
            return Result(DcaCoordinatorDecision.Blocked, "FILL_EVIDENCE_NOT_DURABLE", fill.IntentId);
        _fills.Add(fill.VenueFillId, fill);
        _sequence = fill.Sequence;
        if (arithmeticOverflow) _exposureKnown = false;
        else _exposureQuantity = nextExposure;
        _intents[fill.IntentId] = updated;
        if (quarantineReason is not null) return Quarantine(quarantineReason);
        return Bump(DcaCoordinatorDecision.Accepted, fill.OrderTerminalAfterFill ? "FILL_TERMINAL" : "PARTIAL_FILL_EXPOSURE_RETAINED", fill.IntentId);
    }

    public DcaCoordinatorResult ObserveTerminalOrder(DcaTerminalOrderObservation observation)
    { lock (_gate) return ObserveTerminalOrderLocked(observation); }

    private DcaCoordinatorResult ObserveTerminalOrderLocked(DcaTerminalOrderObservation observation)
    {
        if (observation is null) return Result(DcaCoordinatorDecision.Rejected, "INVALID_TERMINAL_OBSERVATION");
        var fingerprint = StableFingerprint("TERM", observation);
        var dedup = Deduplicate(observation.EventId, fingerprint);
        if (dedup is not null) return dedup;
        if (!CheckVersion(observation.ExpectedVersion)) return Result(DcaCoordinatorDecision.Rejected, "STALE_VERSION");
        if (observation.Scope != _scope || observation.Source == DcaObservationSource.WebSocketHint ||
            !Enum.IsDefined(observation.Source) || !Fresh(observation.ObservedAtUtc) ||
            observation.Sequence != _sequence + 1 || string.IsNullOrWhiteSpace(observation.EvidenceId) ||
            observation.Status is not (OrderRecordStatus.Filled or OrderRecordStatus.Cancelled or OrderRecordStatus.Rejected) ||
            !_intents.TryGetValue(observation.IntentId, out var intent))
            return Result(DcaCoordinatorDecision.Rejected, "TERMINAL_ORDER_EVIDENCE_INVALID");
        var state = observation.Status switch
        {
            OrderRecordStatus.Filled => DcaCoordinatedOrderState.Filled,
            OrderRecordStatus.Cancelled => DcaCoordinatedOrderState.Cancelled,
            _ => DcaCoordinatedOrderState.Rejected
        };
        var updated = intent with { State = state, Sequence = observation.Sequence, AggregateVersion = _version + 1 };
        var quarantineReason = observation.Status == OrderRecordStatus.Filled &&
            updated.ExecutedQuantity != updated.Intent.RequestedAmount
                ? "FILLED_TERMINAL_QUANTITY_MISMATCH" : null;
        var candidate = BuildObservationSnapshot(updated, observation.EventId, fingerprint,
            observation.Sequence, quarantined: quarantineReason is not null, quarantineReason: quarantineReason);
        if (!PersistObservation(candidate, observation.EventId, fingerprint))
            return Result(DcaCoordinatorDecision.Blocked, "TERMINAL_EVIDENCE_NOT_DURABLE", observation.IntentId);
        _intents[observation.IntentId] = updated;
        _sequence = observation.Sequence;
        if (observation.Status == OrderRecordStatus.Filled && updated.ExecutedQuantity != updated.Intent.RequestedAmount)
            return Quarantine("FILLED_TERMINAL_QUANTITY_MISMATCH");
        return Bump(DcaCoordinatorDecision.Accepted, "ORDER_TERMINAL_EXPOSURE_RETAINED", observation.IntentId);
    }

    public DcaCoordinatorResult MarkLadderExhausted(DcaLadderExhaustionEvidence evidence)
    { lock (_gate) return MarkLadderExhaustedLocked(evidence); }

    private DcaCoordinatorResult MarkLadderExhaustedLocked(DcaLadderExhaustionEvidence evidence)
    {
        if (evidence is null || evidence.Scope != _scope || evidence.Source != DcaObservationSource.RestSnapshot ||
            string.IsNullOrWhiteSpace(evidence.EvidenceId) || !Fresh(evidence.ObservedAtUtc) || !evidence.PriceBeyondDeepest ||
            _approvedMaxAveragingOrders is null || evidence.DeepestAveragingIndex != _approvedMaxAveragingOrders.Value ||
            evidence.FilledAveragingIndices is null ||
            !evidence.FilledAveragingIndices.SetEquals(Enumerable.Range(1, _approvedMaxAveragingOrders.Value)))
            return Result(DcaCoordinatorDecision.Blocked, "LADDER_EXHAUSTION_EVIDENCE_INCOMPLETE");
        var filledOrders = _intents.Values.Where(x => x.Intent.Kind == OrderIntentKind.Averaging &&
            x.State == DcaCoordinatedOrderState.Filled).Select(x => x.LadderIndex).ToHashSet();
        if (!filledOrders.SetEquals(evidence.FilledAveragingIndices))
            return Result(DcaCoordinatorDecision.Blocked, "LADDER_FILLS_NOT_ATTRIBUTED");
        _ladderExhausted = true;
        return Bump(DcaCoordinatorDecision.Accepted, "LADDER_EXHAUSTED_DEAL_REMAINS_OPEN");
    }

    public DcaCoordinatorResult Reconcile(DcaReconciliationEvidence evidence)
    { lock (_gate) return ReconcileLocked(evidence); }

    private DcaCoordinatorResult ReconcileLocked(DcaReconciliationEvidence evidence)
    {
        if (evidence is null || evidence.Scope != _scope) return Result(DcaCoordinatorDecision.Rejected, "RECONCILIATION_SCOPE_MISMATCH");
        if (evidence.Source == DcaObservationSource.WebSocketHint)
            return Result(DcaCoordinatorDecision.Blocked, "WEBSOCKET_HINT_CANNOT_AUTHORIZE_ACTION");
        if (evidence.Source != DcaObservationSource.RestSnapshot || !Fresh(evidence.ObservedAtUtc) ||
            !evidence.CoverageComplete || !evidence.Consistent || string.IsNullOrWhiteSpace(evidence.EvidenceId) || evidence.AttributedFillIds is null)
            return Result(DcaCoordinatorDecision.Blocked, "RECONCILIATION_COVERAGE_OR_FRESHNESS_UNKNOWN");
        if (evidence.LiquidationConfirmed) return Quarantine("LIQUIDATION_QUARANTINE");
        if (evidence.PositionQuantity < 0 || evidence.PositionQuantity != _exposureQuantity ||
            !_fills.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(evidence.AttributedFillIds))
            return Quarantine("EXTERNAL_POSITION_OR_FILL_MISMATCH");
        return Result(DcaCoordinatorDecision.Accepted, "RECONCILIATION_MATCHED_NO_REOPEN", exposure: _exposureQuantity);
    }

    public DcaCoordinatorResult RequestClosure(DcaClosureEvidence evidence)
    { lock (_gate) return RequestClosureLocked(evidence); }

    private DcaCoordinatorResult RequestClosureLocked(DcaClosureEvidence evidence)
    {
        if (evidence is null || evidence.FlatPosition is null || evidence.SettlementReceipt is null ||
            evidence.TerminalOrderIds is null || evidence.ReconciledFillIds is null)
            return Result(DcaCoordinatorDecision.Rejected, "CLOSURE_EVIDENCE_MISSING");
        var position = evidence.FlatPosition;
        if (position.Scope != _scope || position.Source != DcaObservationSource.RestSnapshot || !Fresh(position.ObservedAtUtc) ||
            !position.CoverageComplete || !position.Consistent || position.PositionQuantity != 0 ||
            string.IsNullOrWhiteSpace(position.EvidenceId))
            return Result(DcaCoordinatorDecision.Blocked, "INDEPENDENT_FLAT_EVIDENCE_REQUIRED");
        var terminalIds = _intents.Values.Where(x => IsTerminal(x.State)).Select(x => x.Intent.Id).ToHashSet();
        if (_intents.Values.Any(x => !IsTerminal(x.State)) || !terminalIds.SetEquals(evidence.TerminalOrderIds))
            return Result(DcaCoordinatorDecision.Blocked, "RELATED_ORDERS_NOT_ALL_TERMINAL");
        if (_quarantined || _intents.Values.Any(x => x.State == DcaCoordinatedOrderState.Unknown))
            return Result(DcaCoordinatorDecision.Blocked, "UNKNOWN_OR_QUARANTINED_DISPATCH");
        if (!evidence.ReconciledFillIds.SetEquals(_fills.Keys))
            return Result(DcaCoordinatorDecision.Blocked, "FILLS_NOT_RECONCILED");
        if (!position.AttributedFillIds.SetEquals(_fills.Keys))
            return Result(DcaCoordinatorDecision.Blocked, "INDEPENDENT_FILL_ATTRIBUTION_INCOMPLETE");
        if (_exposureQuantity != 0)
            return Quarantine("FLAT_OBSERVATION_CONTRADICTS_ATTRIBUTED_EXPOSURE");
        if (!_settlementValidator.IsValid(_scope, evidence.SettlementReceipt))
            return Result(DcaCoordinatorDecision.Blocked, "SETTLEMENT_RECEIPT_INVALID");
        var request = new DcaClosureRequest(_scope.Key, terminalIds.Order().ToArray(), _fills.Keys.Order(StringComparer.Ordinal).ToArray(),
            evidence.SettlementReceipt.ReceiptId, position.EvidenceId);
        return Result(DcaCoordinatorDecision.Accepted, "CANDIDATE_CLOSURE_REQUEST_ONLY", closure: request);
    }

    private bool ValidNumeric(DcaNumericEvidence evidence, decimal requested) => evidence is not null && evidence.Known &&
        evidence.Representable && evidence.ExactAmount == requested && requested > 0 && Fresh(evidence.ObservedAtUtc) &&
        !string.IsNullOrWhiteSpace(evidence.EvidenceId);
    private bool ValidRisk(DcaRiskEvidence? evidence) => evidence is not null && evidence.Approved && evidence.Fresh &&
        evidence.ExactAllowance is > 0 && Fresh(evidence.ObservedAtUtc) && evidence.ScopeKey == _scope.Key &&
        !string.IsNullOrWhiteSpace(evidence.EvidenceId);
    private bool Fresh(DateTimeOffset observed) => observed.Offset == TimeSpan.Zero && observed <= _utcNow() && _utcNow() - observed <= _evidenceMaxAge;
    private bool CheckVersion(long expected) => expected == _version && expected >= 0;
    private static bool IsTerminal(DcaCoordinatedOrderState state) => state is DcaCoordinatedOrderState.Filled or DcaCoordinatedOrderState.Cancelled or DcaCoordinatedOrderState.Rejected;
    private DcaCoordinatorResult? Deduplicate(Guid id, string fingerprint)
    {
        if (id == Guid.Empty) return Result(DcaCoordinatorDecision.Rejected, "INVALID_EVENT_ID");
        if (!_eventFingerprints.TryGetValue(id, out var prior)) return null;
        return prior == fingerprint ? Result(DcaCoordinatorDecision.Duplicate, "DUPLICATE_EVENT") : Quarantine("CONFLICTING_EVENT_ID");
    }
    private static string Fingerprint(DcaOrderCommand c) => StableFingerprint("ORDER", c);
    private static string Fingerprint(DcaFillObservation fill) => StableFingerprint("FILL", fill);
    private static string Fingerprint(DcaAcknowledgementObservation acknowledgement) => StableFingerprint("ACK", new
    {
        Scope = acknowledgement.Scope?.Key, acknowledgement.IntentId, acknowledgement.Source,
        acknowledgement.ObservedAtUtc, acknowledgement.EventId, acknowledgement.Sequence,
        acknowledgement.ExpectedVersion, acknowledgement.EvidenceId
    });
    private static string StableFingerprint<T>(string kind, T value) => kind + "|" + Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static bool JournalIntentsMatch(IReadOnlyList<DcaScopedIntent> left,
        IReadOnlyList<DcaScopedIntent> right)
    {
        if (left.Count != right.Count) return false;
        var sortedLeft = left.OrderBy(x => x.Intent.Id).ToArray();
        var sortedRight = right.OrderBy(x => x.Intent.Id).ToArray();
        for (var index = 0; index < sortedLeft.Length; index++)
            if (!JsonSerializer.Serialize(sortedLeft[index]).Equals(
                    JsonSerializer.Serialize(sortedRight[index]), StringComparison.Ordinal)) return false;
        return true;
    }
    private DcaRecoverySnapshot BuildObservationSnapshot(DcaScopedIntent updated, Guid eventId, string fingerprint,
        long sequence, DcaFillObservation? fill = null, decimal? exposureQuantity = null,
        bool? exposureKnown = null, bool? quarantined = null, string? quarantineReason = null,
        DcaAcknowledgementObservation? acknowledgement = null)
    {
        var events = new Dictionary<Guid, string>(_eventFingerprints) { [eventId] = fingerprint };
        var intents = _intents.Values.Select(x => x.Intent.Id == updated.Intent.Id ? updated : x)
            .OrderBy(x => x.Intent.Id).ToArray();
        var fills = fill is null ? _fills.Values.OrderBy(x => x.Sequence).ToArray() :
            _fills.Values.Append(fill).OrderBy(x => x.Sequence).ToArray();
        var acknowledgements = acknowledgement is null ? _acknowledgements.Values.OrderBy(x => x.Sequence).ToArray() :
            _acknowledgements.Values.Append(acknowledgement).OrderBy(x => x.Sequence).ToArray();
        return new DcaRecoverySnapshot(_scope.Key, true, _version + 1, sequence, intents, events, fills,
            exposureQuantity ?? _exposureQuantity, exposureKnown ?? _exposureKnown, _botStopped,
            quarantined ?? _quarantined, quarantineReason ?? _quarantineReason,
            _ladderExhausted, _approvedMaxAveragingOrders, acknowledgements);
    }

    private bool PersistObservation(DcaRecoverySnapshot snapshot, Guid eventId, string fingerprint)
    {
        var receipt = _journal.PersistObservation(snapshot, eventId, fingerprint, _version);
        if (!receipt.Written || string.IsNullOrWhiteSpace(receipt.ReceiptId)) return false;
        _eventFingerprints[eventId] = fingerprint;
        _sequence = snapshot.Sequence;
        return true;
    }
    private DcaCoordinatorResult Bump(DcaCoordinatorDecision decision, string code, Guid? id = null)
    {
        _version++;
        if (!PersistRecovery()) return Result(DcaCoordinatorDecision.Blocked, "RECOVERY_STATE_NOT_DURABLE", id);
        return Result(decision, code, id);
    }
    private DcaCoordinatorResult Quarantine(string code)
    { _quarantined = true; _quarantineReason = code; _version++; _ = PersistRecovery(); return Result(DcaCoordinatorDecision.Quarantined, code); }

    private bool DispatchBindingValid(DcaScopedIntent intent)
    {
        var b = intent.DispatchBinding;
        if (b is null || b.Scope != _scope || b.Amount != intent.Intent.RequestedAmount ||
            b.AmountUnit != intent.Intent.AmountUnit || b.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
            b.LadderIndex != intent.LadderIndex || b.ApprovedAveragingOrderLimit != intent.ApprovedAveragingOrderLimit ||
            !ValidNumeric(b.Numeric, b.Amount)) return false;
        return intent.Intent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging) ||
            (b.Risk is null && b.RequiredRiskNotional is null && b.RiskV2 is not null &&
             b.RiskV2.IsValid(_scope, _utcNow(), _evidenceMaxAge) && b.RiskV2.MapsBaseQuantityExactly(b.Amount));
    }

    private bool PersistRecovery(bool journalAlreadyAdvanced = false)
    {
        var snapshot = new DcaRecoverySnapshot(_scope.Key, true, _version, _sequence,
            _intents.Values.OrderBy(x => x.Intent.Id).ToArray(), new Dictionary<Guid, string>(_eventFingerprints),
            _fills.Values.OrderBy(x => x.Sequence).ToArray(), _exposureQuantity, _exposureKnown,
            _botStopped, _quarantined, _quarantineReason, _ladderExhausted, _approvedMaxAveragingOrders,
            _acknowledgements.Values.OrderBy(x => x.Sequence).ToArray());
        var result = _journal.PersistRecovery(snapshot, journalAlreadyAdvanced ? _version : Math.Max(0, _version - 1));
        if (result.Written && !string.IsNullOrWhiteSpace(result.ReceiptId)) return true;
        _recoveryBlocked = true; _quarantined = true; _quarantineReason ??= "RECOVERY_STATE_NOT_DURABLE";
        return false;
    }

    private void Restore(DcaRecoverySnapshot snapshot)
    {
        if (snapshot.Version < 0 || snapshot.Sequence < 0 || !snapshot.ExposureKnown || snapshot.Intents is null ||
            snapshot.EventFingerprints is null || snapshot.Fills is null ||
            (snapshot.ExposureQuantity < 0 && !snapshot.Quarantined))
            throw new InvalidDataException("Invalid recovery snapshot.");
        _version = snapshot.Version; _sequence = snapshot.Sequence;
        _botStopped = snapshot.BotStopped; _quarantined = snapshot.Quarantined;
        _quarantineReason = snapshot.QuarantineReason; _ladderExhausted = snapshot.LadderExhausted;
        _approvedMaxAveragingOrders = snapshot.ApprovedAveragingOrderLimit;
        foreach (var intent in snapshot.Intents)
        {
            if (intent.DispatchBinding?.RiskV2 is { } v2 && !v2.IsValid(_scope, v2.ObservedAtUtc, _evidenceMaxAge))
                throw new InvalidDataException("Invalid versioned risk evidence in recovery.");
            if (intent.Scope != _scope || intent.Intent.Id == Guid.Empty || intent.AggregateVersion > _version ||
                !_intents.TryAdd(intent.Intent.Id, intent)) throw new InvalidDataException("Contradictory intent recovery.");
        }
        foreach (var pair in snapshot.EventFingerprints)
        {
            if (pair.Key == Guid.Empty || string.IsNullOrWhiteSpace(pair.Value) || !_eventFingerprints.TryAdd(pair.Key, pair.Value))
                throw new InvalidDataException("Contradictory event recovery.");
        }
        foreach (var acknowledgement in snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>())
        {
            if (acknowledgement.Scope != _scope || acknowledgement.Source == DcaObservationSource.WebSocketHint ||
                acknowledgement.EventId == Guid.Empty || acknowledgement.Sequence < 1 || acknowledgement.Sequence > _sequence ||
                acknowledgement.ExpectedVersion < 0 || acknowledgement.ExpectedVersion >= _version ||
                string.IsNullOrWhiteSpace(acknowledgement.EvidenceId) ||
                !_intents.TryGetValue(acknowledgement.IntentId, out var intent) ||
                intent.State is not (DcaCoordinatedOrderState.Acknowledged or DcaCoordinatedOrderState.PartiallyFilled or DcaCoordinatedOrderState.Filled) ||
                !_eventFingerprints.TryGetValue(acknowledgement.EventId, out var fingerprint) ||
                fingerprint != Fingerprint(acknowledgement) || !_acknowledgements.TryAdd(acknowledgement.EventId, acknowledgement))
                throw new InvalidDataException("Contradictory acknowledgement recovery.");
        }
        foreach (var intent in _intents.Values)
            if (!_eventFingerprints.TryGetValue(intent.CreationEventId, out var creationFingerprint) ||
                creationFingerprint != intent.CommandFingerprint || intent.Sequence > _sequence)
                throw new InvalidDataException("Missing or contradictory creation fingerprint.");
        var averagingIntents = _intents.Values.Where(x => x.Intent.Kind == OrderIntentKind.Averaging).ToArray();
        var persistedBounds = averagingIntents.Select(x => x.ApprovedAveragingOrderLimit).Distinct().ToArray();
        if (persistedBounds.Length > 1 || (persistedBounds.Length == 1 && persistedBounds[0] != _approvedMaxAveragingOrders) ||
            averagingIntents.Select(x => x.LadderIndex).Distinct().Count() != averagingIntents.Length ||
            averagingIntents.Select(x => x.LadderIndex).Order().Where((index, i) => index != i + 1).Any())
            throw new InvalidDataException("Contradictory averaging-order recovery.");
        decimal reconstructed = 0;
        foreach (var fill in snapshot.Fills.OrderBy(x => x.Sequence))
        {
            if (fill.Scope != _scope || !_intents.TryGetValue(fill.IntentId, out var intent) ||
                string.IsNullOrWhiteSpace(fill.VenueFillId) || fill.Quantity <= 0 || fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                fill.Sequence > _sequence || !_eventFingerprints.TryGetValue(fill.EventId, out var fillFingerprint) ||
                fillFingerprint != Fingerprint(fill) ||
                !_fills.TryAdd(fill.VenueFillId, fill)) throw new InvalidDataException("Contradictory fill recovery.");
            reconstructed += intent.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss ? -fill.Quantity : fill.Quantity;
        }
        _exposureQuantity = reconstructed;
        if (reconstructed != snapshot.ExposureQuantity) throw new InvalidDataException("Exposure does not match fills.");
        foreach (var intent in _intents.Values)
        {
            var executed = _fills.Values.Where(x => x.IntentId == intent.Intent.Id).Sum(x => x.Quantity);
            if (intent.ExecutedQuantity != executed || executed > intent.Intent.RequestedAmount)
            { _quarantined = true; _quarantineReason ??= "RECOVERED_ORDER_FILL_CONFLICT"; }
        }
        if (_quarantined && string.IsNullOrWhiteSpace(_quarantineReason)) _quarantineReason = "RECOVERED_QUARANTINE";
        if (_exposureQuantity < 0) { _quarantined = true; _quarantineReason ??= "RECOVERED_NEGATIVE_EXPOSURE"; }
        _exposureKnown = true;
        if (_recoveryBlocked) throw new InvalidDataException("Recovery blocked.");
    }
    private DcaCoordinatorResult Result(DcaCoordinatorDecision decision, string code, Guid? id = null,
        decimal? exposure = null, DcaClosureRequest? closure = null) =>
        new(decision, code, _version, id, exposure ?? _exposureQuantity, closure) { ExposureKnown = _exposureKnown };
}
