using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;

namespace FourCommas.OfflineIntegration;

public sealed record OfflineBcdFinancialIntegrationResult(
    BcReservationReceiptV1 ReservationReceipt,
    string AcknowledgementEventIdentity,
    string FillEventIdentity,
    IReadOnlyList<string> FinancialEventIdentities,
    IReadOnlyList<Guid> CoverageIds,
    FinancialSettlementResult SettlementResult,
    FinancialSettlementReceipt SettlementReceipt,
    SyntheticCReservationDispositionSnapshotV1? ReservationDisposition = null,
    SyntheticCDispositionReceiptV1? DispositionReceipt = null);

public sealed record SyntheticCoordinatorVenueEvidenceV1(Guid IntentId, DcaExecutionScope Scope,
    string AcknowledgementEventIdentity, string AcknowledgementEvidenceId,
    string FillEventIdentity, string FillEvidenceId, string VenueFillId,
    decimal BaseQuantity, decimal FillPrice, DateTimeOffset AcknowledgedAtUtc,
    DateTimeOffset FilledAtUtc, bool FillTerminal);

public sealed record SyntheticOrderFillEvidenceV1(DcaAcknowledgementObservation Acknowledgement,
    IReadOnlyList<DcaFillObservation> Fills, ExactRational QuoteNotional)
{
    public ExactRational FilledQuantity { get; init; } = ExactRational.Zero;
    public bool IsOrderTerminal { get; init; }
}

/// <summary>
/// Runs the bounded synthetic B/C/D path and posts coordinator-bound synthetic evidence to B06.
/// C release requires a separately configured Host-controlled synthetic evidence authority.
/// </summary>
public sealed partial class OfflineBcdFinancialIntegrationService(
    IDurableIntentStore durableIntentStore,
    SqliteSyntheticCReservationStore cReservationStore,
    OfflineBcdWorkflowService bcdWorkflow,
    IFinancialEventStore financialEventStore,
    ISyntheticCDispositionEvidenceAuthority? dispositionEvidenceAuthority = null)
{
    /// <summary>Reads attributable entry-side fill evidence without issuing a deal settlement or C disposition.</summary>
    public static SyntheticOrderFillEvidenceV1 ReadValidatedSyntheticOrderFills(IDcaIntentJournal journal,
        DcaExecutionScope scope, OrderIntent durableIntent, BcReservationReceiptRequestV1 request)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(durableIntent);
        ArgumentNullException.ThrowIfNull(request);
        if (!scope.IsValid) throw new InvalidDataException("A valid Coordinator scope is required.");
        var snapshot = journal is SqliteDcaIntentJournal sqlite
            ? sqlite.FindExistingRecovery(scope.Key)
            : journal.LoadRecovery(scope.Key);
        return ValidateSyntheticOrderFills(snapshot, scope, durableIntent, request);
    }

    private static SyntheticOrderFillEvidenceV1 ValidateSyntheticOrderFills(DcaRecoverySnapshot? snapshot,
        DcaExecutionScope scope, OrderIntent durableIntent, BcReservationReceiptRequestV1 request)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(durableIntent);
        ArgumentNullException.ThrowIfNull(request);
        ValidateIntentAndRequest(durableIntent.Id, durableIntent, request);
        if (!scope.IsValid || scope.AccountId != durableIntent.AccountId || scope.BotId != durableIntent.BotId ||
            scope.DealId != durableIntent.DealId || scope.Symbol != durableIntent.Symbol ||
            scope.Environment != request.Scope.Environment || scope.Generation != request.Scope.DealGeneration ||
            scope.Strategy.Version != request.Scope.StrategyRevision ||
            durableIntent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging))
            throw new InvalidDataException("Synthetic order execution scope does not match the reserved order.");

        if (snapshot is not { Complete: true, ExposureKnown: true, Quarantined: false } ||
            snapshot.ScopeKey != scope.Key)
            throw new InvalidDataException("The durable Coordinator scope is incomplete or quarantined.");
        var orders = snapshot.Intents.Where(x => x.Intent.Id == durableIntent.Id).ToArray();
        if (orders.Length != 1 || orders[0].State is not (DcaCoordinatedOrderState.PartiallyFilled or DcaCoordinatedOrderState.Filled) ||
            orders[0].Scope != scope || orders[0].Intent.Kind != durableIntent.Kind ||
            orders[0].Intent.IdempotencyKey != durableIntent.IdempotencyKey ||
            orders[0].Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity)
            throw new InvalidDataException("The Coordinator has no matching terminal order.");

        var acknowledgements = (snapshot.Acknowledgements ?? []).Where(x => x.IntentId == durableIntent.Id).ToArray();
        if (acknowledgements.Length != 1)
            throw new InvalidDataException("Expected exactly one durable acknowledgement.");
        var acknowledgement = acknowledgements[0];
        if (acknowledgement.Scope != scope || acknowledgement.Source != DcaObservationSource.LocalSynthetic ||
            acknowledgement.EventId == Guid.Empty || !snapshot.EventFingerprints.ContainsKey(acknowledgement.EventId) ||
            string.IsNullOrWhiteSpace(acknowledgement.EvidenceId) || acknowledgement.ObservedAtUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("The durable acknowledgement does not bind to the synthetic order.");

        var fills = snapshot.Fills.Where(x => x.IntentId == durableIntent.Id).OrderBy(x => x.Sequence).ToArray();
        var events = new HashSet<Guid> { acknowledgement.EventId };
        var evidence = new HashSet<string>(StringComparer.Ordinal) { acknowledgement.EvidenceId };
        var venueFills = new HashSet<string>(StringComparer.Ordinal);
        var quantity = ExactRational.Zero;
        var notional = ExactRational.Zero;
        var sequence = acknowledgement.Sequence;
        var filledAt = acknowledgement.ObservedAtUtc;
        var terminalCount = 0;
        for (var index = 0; index < fills.Length; index++)
        {
            var fill = fills[index];
            if (fill.Scope != scope || fill.Source != DcaObservationSource.LocalSynthetic ||
                fill.EventId == Guid.Empty || !events.Add(fill.EventId) ||
                !snapshot.EventFingerprints.ContainsKey(fill.EventId) ||
                string.IsNullOrWhiteSpace(fill.EvidenceId) || !evidence.Add(fill.EvidenceId) ||
                string.IsNullOrWhiteSpace(fill.VenueFillId) || !venueFills.Add(fill.VenueFillId) ||
                fill.Sequence <= sequence || fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                fill.Quantity <= 0m || fill.Price <= 0m || fill.FilledAtUtc.Offset != TimeSpan.Zero ||
                fill.FilledAtUtc < filledAt ||
                (fill.OrderTerminalAfterFill && index != fills.Length - 1) ||
                (fill.OrderTerminalAfterFill && ++terminalCount > 1))
                throw new InvalidDataException("The durable fills do not establish an ordered, attributable execution prefix.");
            var fillQuantity = ExactRational.Parse(fill.Quantity.ToString(CultureInfo.InvariantCulture));
            quantity += fillQuantity;
            notional += fillQuantity * ExactRational.Parse(fill.Price.ToString(CultureInfo.InvariantCulture));
            sequence = fill.Sequence;
            filledAt = fill.FilledAtUtc;
        }

        var order = orders[0];
        var executed = ExactRational.Parse(order.ExecutedQuantity.ToString(CultureInfo.InvariantCulture));
        var requested = ExactRational.Parse(order.Intent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
        var reserved = ExactRational.Parse(durableIntent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
        if (fills.Length == 0 || quantity != executed || quantity > requested ||
            (order.State == DcaCoordinatedOrderState.Filled && (quantity != requested || terminalCount != 1)) ||
            (order.State == DcaCoordinatedOrderState.PartiallyFilled && (quantity >= requested || terminalCount != 0)) ||
            notional > reserved)
            throw new InvalidDataException("Durable fill prefix does not reconcile to executed quantity and the held quote reservation.");
        return new SyntheticOrderFillEvidenceV1(acknowledgement, Array.AsReadOnly(fills), notional);
    }

    /// <summary>
    /// Reads the currently durable synthetic fill prefix for one order. Partial prefixes are financial facts and
    /// may be posted independently; this method never marks an order or deal terminal.
    /// </summary>
    public static SyntheticOrderFillEvidenceV1 ReadValidatedSyntheticOrderProgress(IDcaIntentJournal journal,
        DcaExecutionScope scope, OrderIntent durableIntent, BcReservationReceiptRequestV1 request)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(durableIntent);
        ArgumentNullException.ThrowIfNull(request);
        if (!scope.IsValid) throw new InvalidDataException("A valid Coordinator scope is required.");
        var snapshot = journal is SqliteDcaIntentJournal sqlite
            ? sqlite.FindExistingRecovery(scope.Key)
            : journal.LoadRecovery(scope.Key);
        return ValidateSyntheticOrderProgress(snapshot, scope, durableIntent, request);
    }

    private static SyntheticOrderFillEvidenceV1 ValidateSyntheticOrderProgress(DcaRecoverySnapshot? snapshot,
        DcaExecutionScope scope, OrderIntent durableIntent, BcReservationReceiptRequestV1 request,
        bool exitAgainstPosition = false)
    {
        if (!exitAgainstPosition)
            ValidateIntentAndRequest(durableIntent.Id, durableIntent, request);
        else if (durableIntent.Kind is not (OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) ||
                 durableIntent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity)
            throw new InvalidDataException("A verified base-quantity exit is required.");
        if (!scope.IsValid || scope.AccountId != durableIntent.AccountId || scope.BotId != durableIntent.BotId ||
            scope.DealId != durableIntent.DealId || scope.Symbol != durableIntent.Symbol ||
            scope.Environment != request.Scope.Environment || scope.Generation != request.Scope.DealGeneration ||
            scope.Strategy.Version != request.Scope.StrategyRevision ||
            !Enum.IsDefined(durableIntent.Kind))
            throw new InvalidDataException("Synthetic order execution scope does not match the reserved order.");

        if (snapshot is not { Complete: true, ExposureKnown: true, Quarantined: false } ||
            snapshot.ScopeKey != scope.Key || snapshot.ExposureQuantity < 0m)
            throw new InvalidDataException("The durable Coordinator scope is incomplete, unknown, or quarantined.");

        var scopedOrders = snapshot.Intents.Where(x => x.Scope == scope).ToArray();
        if (scopedOrders.Length != snapshot.Intents.Count ||
            scopedOrders.Select(x => x.Intent.Id).Distinct().Count() != scopedOrders.Length)
            throw new InvalidDataException("Coordinator order identities are duplicated or cross-scope.");
        var targetOrders = scopedOrders.Where(x => x.Intent.Id == durableIntent.Id).ToArray();
        if (targetOrders.Length != 1 || targetOrders[0].Intent.Kind != durableIntent.Kind ||
            targetOrders[0].Intent.IdempotencyKey != durableIntent.IdempotencyKey ||
            targetOrders[0].Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity)
            throw new InvalidDataException("The Coordinator has no matching order identity and role.");
        var target = targetOrders[0];
        if (target.State is DcaCoordinatedOrderState.Unknown or DcaCoordinatedOrderState.Durable or
            DcaCoordinatedOrderState.Acknowledged)
            throw new InvalidDataException("Coordinator execution is unresolved or has no durable fill progress.");
        if (target.State is not (DcaCoordinatedOrderState.PartiallyFilled or DcaCoordinatedOrderState.Filled or
            DcaCoordinatedOrderState.Cancelled or DcaCoordinatedOrderState.Rejected))
            throw new InvalidDataException("Coordinator order state is not eligible for financial fill posting.");

        var acknowledgementsByIntent = (snapshot.Acknowledgements ?? []).GroupBy(x => x.IntentId)
            .ToDictionary(x => x.Key, x => x.OrderBy(y => y.Sequence).ToArray());
        foreach (var group in snapshot.Fills.GroupBy(x => x.IntentId))
        {
            if (!acknowledgementsByIntent.TryGetValue(group.Key, out var acks) || acks.Length != 1)
                throw new InvalidDataException("Every order with fills requires one durable acknowledgement.");
            var ack = acks[0];
            if (ack.Scope != scope || ack.Source != DcaObservationSource.LocalSynthetic || ack.EventId == Guid.Empty ||
                !snapshot.EventFingerprints.ContainsKey(ack.EventId) || string.IsNullOrWhiteSpace(ack.EvidenceId) ||
                ack.ObservedAtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException("A durable acknowledgement does not bind to its synthetic order.");
        }

        var orderById = scopedOrders.ToDictionary(x => x.Intent.Id);
        var events = new HashSet<Guid>();
        var venueFills = new HashSet<string>(StringComparer.Ordinal);
        var evidenceIds = new HashSet<string>(StringComparer.Ordinal);
        var quantities = new Dictionary<Guid, ExactRational>();
        var orderedFills = snapshot.Fills.OrderBy(x => x.Sequence).ToArray();
        var priorSequence = 0L;
        var priorFilledAt = DateTimeOffset.MinValue;
        var exposure = ExactRational.Zero;
        foreach (var fill in orderedFills)
        {
            if (!orderById.TryGetValue(fill.IntentId, out var order) || fill.Scope != scope ||
                fill.Source != DcaObservationSource.LocalSynthetic || fill.EventId == Guid.Empty ||
                !events.Add(fill.EventId) || !snapshot.EventFingerprints.ContainsKey(fill.EventId) ||
                string.IsNullOrWhiteSpace(fill.EvidenceId) || !evidenceIds.Add(fill.EvidenceId) ||
                string.IsNullOrWhiteSpace(fill.VenueFillId) || !venueFills.Add(fill.VenueFillId) ||
                fill.Sequence <= priorSequence || fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                fill.Quantity <= 0m || fill.Price <= 0m || fill.FilledAtUtc.Offset != TimeSpan.Zero ||
                fill.FilledAtUtc < priorFilledAt)
                throw new InvalidDataException("Coordinator fills do not establish unique, ordered, attributable synthetic evidence.");

            var quantity = ExactRational.Parse(fill.Quantity.ToString(CultureInfo.InvariantCulture));
            var requestedQuantity = ExactRational.Parse(order.Intent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
            var orderQuantity = quantities.GetValueOrDefault(fill.IntentId, ExactRational.Zero) + quantity;
            if (orderQuantity > requestedQuantity)
                throw new InvalidDataException("Coordinator order fills exceed the durable base quantity.");
            quantities[fill.IntentId] = orderQuantity;

            if (order.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss)
            {
                if (exposure < quantity)
                    throw new InvalidDataException("Exit fill exceeds the position independently reconstructed at the financial boundary.");
                exposure -= quantity;
            }
            else if (order.Intent.Kind is OrderIntentKind.Entry or OrderIntentKind.Averaging)
            {
                exposure += quantity;
            }
            else
            {
                throw new InvalidDataException("Coordinator order role is unsupported for financial fill reconciliation.");
            }
            priorSequence = fill.Sequence;
            priorFilledAt = fill.FilledAtUtc;
        }

        foreach (var order in scopedOrders)
        {
            var executed = quantities.GetValueOrDefault(order.Intent.Id, ExactRational.Zero);
            if (executed != ExactRational.Parse(order.ExecutedQuantity.ToString(CultureInfo.InvariantCulture)))
                throw new InvalidDataException("Coordinator executed quantity does not equal its durable fill set.");
            var requested = ExactRational.Parse(order.Intent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
            if (executed > requested || order.ExecutedQuantity < 0m)
                throw new InvalidDataException("Coordinator order quantity exceeds its durable request.");
            var ownFills = orderedFills.Where(x => x.IntentId == order.Intent.Id).ToArray();
            if (order.State == DcaCoordinatedOrderState.Filled &&
                (executed != requested || ownFills.Length == 0 || !ownFills[^1].OrderTerminalAfterFill ||
                 ownFills.Take(ownFills.Length - 1).Any(x => x.OrderTerminalAfterFill)))
                throw new InvalidDataException("Filled order terminal marker and quantity do not reconcile.");
            if (order.State != DcaCoordinatedOrderState.Filled && ownFills.Any(x => x.OrderTerminalAfterFill))
                throw new InvalidDataException("A non-filled order contains a premature terminal fill marker.");
        }
        if (exposure != ExactRational.Parse(snapshot.ExposureQuantity.ToString(CultureInfo.InvariantCulture)))
            throw new InvalidDataException("Coordinator exposure does not equal the exact reconstructed order fill history.");

        var targetAcks = (snapshot.Acknowledgements ?? []).Where(x => x.IntentId == durableIntent.Id).ToArray();
        if (targetAcks.Length != 1 || !snapshot.EventFingerprints.ContainsKey(targetAcks[0].EventId))
            throw new InvalidDataException("Expected exactly one durable acknowledgement for the target order.");
        var fills = orderedFills.Where(x => x.IntentId == durableIntent.Id).ToArray();
        if (fills.Length == 0 || fills[0].Sequence <= targetAcks[0].Sequence)
            throw new InvalidDataException("No attributable fill progress follows the target order acknowledgement.");
        var filledQuantity = quantities[durableIntent.Id];
        var quoteNotional = ExactRational.Zero;
        foreach (var fill in fills)
            quoteNotional += ExactRational.Parse(fill.Quantity.ToString(CultureInfo.InvariantCulture)) *
                ExactRational.Parse(fill.Price.ToString(CultureInfo.InvariantCulture));
        var reservedNotional = ExactRational.Parse(durableIntent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
        if (!exitAgainstPosition && (quoteNotional > reservedNotional ||
            target.State == DcaCoordinatedOrderState.Filled && quoteNotional != reservedNotional))
            throw new InvalidDataException("Executed quote value exceeds or fails to reconcile with the exact reservation.");

        return new SyntheticOrderFillEvidenceV1(targetAcks[0], Array.AsReadOnly(fills), quoteNotional)
        {
            FilledQuantity = filledQuantity,
            IsOrderTerminal = target.State is DcaCoordinatedOrderState.Filled or DcaCoordinatedOrderState.Cancelled or
                DcaCoordinatedOrderState.Rejected
        };
    }

    /// <summary>Posts attributed averaging fills against a bound reservation without a terminal deal decision.</summary>
    public async Task<IReadOnlyList<FinancialEventAppendResult>> PostSyntheticAveragingFillsAsync(
        SqliteDcaIntentJournal journal, DcaExecutionScope scope, Guid intentId,
        BcReservationReceiptRequestV1 request, CancellationToken cancellationToken = default,
        Action<string>? syntheticCommitObserver = null)
    {
        var events = await PrepareAveragingFillsAsync(journal, scope, intentId, request, cancellationToken);
        await ValidateAveragingReplayEventsAsync(events, cancellationToken);
        return await AppendAveragingFillsAsync(events, cancellationToken, syntheticCommitObserver);
    }

    private async Task<FinancialEventEvidenceV1[]> PrepareAveragingFillsAsync(
        SqliteDcaIntentJournal journal, DcaExecutionScope scope, Guid intentId,
        BcReservationReceiptRequestV1 request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var intent = await durableIntentStore.FindByIdempotencyKeyAsync(request.Scope.ClientOrderId, cancellationToken)
            ?? throw new InvalidDataException("Synthetic averaging requires a durable B intent.");
        if (intent.Id != intentId || intent.Kind != OrderIntentKind.Averaging)
            throw new InvalidDataException("Per-fill posting is restricted to synthetic averaging.");
        var execution = ReadValidatedSyntheticOrderFills(journal, scope, intent, request);
        var operation = await durableIntentStore.FindOperationAsync(intentId, cancellationToken)
            ?? throw new InvalidDataException("The averaging W5 operation is missing.");
        var binding = await durableIntentStore.FindReceiptBindingAsync(intentId, cancellationToken)
            ?? throw new InvalidDataException("The averaging W5 receipt binding is missing.");
        var reservation = await cReservationStore.FindCommittedReceiptAsync(request.OperationId,
            operation.RequestDigest, cancellationToken)
            ?? throw new InvalidDataException("A committed averaging reservation is required.");
        ValidateReceiptBinding(intentId, intent, request, operation, binding, reservation, reservation);
        var disposition = await cReservationStore.ReadDispositionSnapshotAsync(request.OperationId, cancellationToken);
        if (disposition is null || disposition.CurrentStatus != "HELD" || disposition.ReservationReceipt != reservation)
            throw new InvalidDataException("Averaging fill posting requires the current held C reservation.");

        return execution.Fills.Select(fill =>
            SyntheticAckFillEvidenceAdapter.CreateAveragingFill(intent, request, reservation, fill)).ToArray();
    }

    private async Task<IReadOnlyList<FinancialEventAppendResult>> AppendAveragingFillsAsync(
        IReadOnlyList<FinancialEventEvidenceV1> events, CancellationToken cancellationToken,
        Action<string>? syntheticCommitObserver = null)
    {
        var results = new List<FinancialEventAppendResult>(events.Count);
        var observedCommittedBatch = false;
        foreach (var orderEvents in events.GroupBy(x => x.DealScope, StringComparer.Ordinal))
        {
            var batch = await financialEventStore.AppendFillBatchAtomicallyAsync(orderEvents.ToArray(), cancellationToken);
            var conflict = batch.FirstOrDefault(x => x.Disposition == FinancialEventAppendDisposition.Conflict);
            if (conflict is not null)
                throw new InvalidDataException($"B06 rejected averaging fill batch: {conflict.ConflictCode}.");
            results.AddRange(batch);
            if (!observedCommittedBatch && batch.Count > 0)
            {
                observedCommittedBatch = true;
                syntheticCommitObserver?.Invoke("after-averaging-first-b06-event-persisted");
            }
        }
        return results.AsReadOnly();
    }

    /// <summary>Validates all orders and fills in a deal before applying any replayed B06 fill.</summary>
    public async Task<IReadOnlyList<FinancialEventAppendResult>> ReplayFilledAveragingOrdersAsync(
        SqliteDcaIntentJournal journal, DcaExecutionScope scope, IReadOnlyList<DcaScopedIntent> orders,
        CancellationToken cancellationToken = default)
    {
        var events = await PrepareAveragingReplayEventsAsync(journal, scope, orders, cancellationToken);
        await ValidateAveragingReplayEventsAsync(events, cancellationToken);
        return await AppendAveragingFillsAsync(events, cancellationToken);
    }

    /// <summary>Validates an entire deal's planned averaging fill replay before any repair writes.</summary>
    public async Task PreflightFilledAveragingOrdersAsync(SqliteDcaIntentJournal journal,
        DcaExecutionScope scope, IReadOnlyList<DcaScopedIntent> orders, CancellationToken cancellationToken = default)
    {
        var events = await PrepareAveragingReplayEventsAsync(journal, scope, orders, cancellationToken);
        await ValidateAveragingReplayEventsAsync(events, cancellationToken);
    }

    private async Task<FinancialEventEvidenceV1[]> PrepareAveragingReplayEventsAsync(
        SqliteDcaIntentJournal journal, DcaExecutionScope scope, IReadOnlyList<DcaScopedIntent> orders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(orders);
        if (orders.Count == 0) return [];
        var events = new List<FinancialEventEvidenceV1>();
        foreach (var order in orders)
            events.AddRange(await PrepareAveragingReplayAsync(journal, scope, order, cancellationToken));
        return events.ToArray();
    }

    private async Task ValidateAveragingReplayEventsAsync(IReadOnlyList<FinancialEventEvidenceV1> events,
        CancellationToken cancellationToken, IReadOnlySet<Guid>? verifiedHostReceiptIds = null)
    {
        if (events.Count == 0) return;
        if (financialEventStore is not FinancialEventStore ledger)
            throw new InvalidDataException("A read-only B06 ledger preflight is required for averaging recovery.");
        await ledger.ValidateFillReplayAsync(events, cancellationToken, verifiedHostReceiptIds);
    }

    private async Task<FinancialEventEvidenceV1[]> PrepareAveragingReplayAsync(
        SqliteDcaIntentJournal journal, DcaExecutionScope scope, DcaScopedIntent order,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(order);
        if (!scope.IsValid || scope.Environment != "SYNTHETIC" || order.Scope != scope ||
            order.State is not (DcaCoordinatedOrderState.PartiallyFilled or DcaCoordinatedOrderState.Filled) ||
            order.Intent.Kind != OrderIntentKind.Averaging)
            throw new InvalidDataException("A partial or filled synthetic averaging order is required for B06 replay.");

        var operation = await durableIntentStore.FindOperationAsync(order.Intent.Id, cancellationToken)
            ?? throw new InvalidDataException("The averaging W5 operation is missing during replay.");
        if (operation.State != "Reconciled" || operation.AccountScope != scope.AccountId.ToString("D"))
            throw new InvalidDataException("The averaging W5 operation is outside the reconciled execution scope.");
        var reservation = await cReservationStore.FindCommittedReceiptAsync(operation.OperationId,
            operation.RequestDigest, cancellationToken)
            ?? throw new InvalidDataException("The committed C reservation is missing during averaging replay.");
        if (!BcReservationReceiptCodec.IsValid(reservation) ||
            reservation.Scope != new BcReservationReceiptScopeV1(scope.AccountId, scope.Environment,
                scope.DealId, scope.Generation, scope.Strategy.Version, order.Intent.Id, order.Intent.IdempotencyKey))
            throw new InvalidDataException("The committed C reservation does not match the filled averaging order.");

        var request = new BcReservationReceiptRequestV1(reservation.Scope, reservation.OperationId,
            reservation.AmountNumerator, reservation.AmountDenominator, reservation.CapacityVersionBefore,
            reservation.SnapshotId, reservation.SnapshotDigest, reservation.PolicyRevision,
            reservation.ConfigurationRevision, reservation.DecisionDigest);
        return await PrepareAveragingFillsAsync(journal, scope, order.Intent.Id, request, cancellationToken);
    }

    /// <summary>
    /// Applies every currently verified synthetic fill for an entry, averaging, or serial exit order. Each fill
    /// commits independently under its Coordinator identity; calling this again reconciles prior rows by replay.
    /// It does not settle a deal or release a reservation.
    /// </summary>
    public async Task<IReadOnlyList<FinancialEventAppendResult>> PostSyntheticOrderFillProgressAsync(
        IDcaIntentJournal journal, DcaExecutionScope scope, Guid intentId,
        BcReservationReceiptRequestV1 request, CancellationToken cancellationToken = default,
        Action<string>? syntheticCommitObserver = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        var intent = await durableIntentStore.FindByIdempotencyKeyAsync(request.Scope.ClientOrderId, cancellationToken)
            ?? throw new InvalidDataException("Synthetic financial posting requires a durable B intent.");
        if (intent.Id != intentId || !Enum.IsDefined(intent.Kind))
            throw new InvalidDataException("Synthetic financial posting order identity or role is invalid.");

        var execution = ReadValidatedSyntheticOrderProgress(journal, scope, intent, request);
        var operation = await durableIntentStore.FindOperationAsync(intentId, cancellationToken)
            ?? throw new InvalidDataException("The order W5 operation is missing.");
        var binding = await durableIntentStore.FindReceiptBindingAsync(intentId, cancellationToken)
            ?? throw new InvalidDataException("The order W5 receipt binding is missing.");
        var reservation = await cReservationStore.FindCommittedReceiptAsync(request.OperationId,
            operation.RequestDigest, cancellationToken)
            ?? throw new InvalidDataException("A committed C reservation is required.");
        ValidateReceiptBinding(intentId, intent, request, operation, binding, reservation, reservation);
        var disposition = await cReservationStore.ReadDispositionSnapshotAsync(request.OperationId, cancellationToken);
        if (disposition is null || disposition.CurrentStatus != "HELD" || disposition.ReservationReceipt != reservation)
            throw new InvalidDataException("Financial fill posting requires the current held C reservation.");

        var events = execution.Fills.Select(fill =>
            SyntheticAckFillEvidenceAdapter.CreateOrderFill(intent, request, reservation, fill)).ToArray();
        if (intent.Kind == OrderIntentKind.Averaging)
        {
            await ValidateAveragingReplayEventsAsync(events, cancellationToken);
            return await AppendAveragingFillsAsync(events, cancellationToken, syntheticCommitObserver);
        }
        var results = new List<FinancialEventAppendResult>(events.Length);
        foreach (var evidence in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await financialEventStore.AppendEventAsync(evidence, cancellationToken);
            if (result.Disposition == FinancialEventAppendDisposition.Conflict)
                throw new InvalidDataException($"B06 rejected order fill {evidence.Event.EventIdentity}: {result.ConflictCode}.");
            results.Add(result);
        }
        return results.AsReadOnly();
    }

    /// <summary>
    /// Posts gross exit fills against the original held position reservation. The exit has no
    /// new capacity reservation. The caller must persist the Coordinator claim and W5 projection.
    /// This method never settles or releases capital.
    /// </summary>
    public async Task<IReadOnlyList<FinancialEventAppendResult>> PostSyntheticExitGrossFillsAsync(
        IDcaIntentJournal journal, DcaExecutionScope scope, Guid exitIntentId,
        BcReservationReceiptRequestV1 positionReservationRequest, CancellationToken cancellationToken = default, IReadOnlySet<Guid>? verifiedHostReceiptIds = null)
    {
        var events = await PrepareSyntheticExitGrossFillsAsync(journal, scope, exitIntentId,
            positionReservationRequest, cancellationToken);
        await ValidateAveragingReplayEventsAsync(events, cancellationToken, verifiedHostReceiptIds);
        var results = new List<FinancialEventAppendResult>();
        foreach (var evidence in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await financialEventStore.AppendEventAsync(evidence, cancellationToken);
            if (result.Disposition == FinancialEventAppendDisposition.Conflict)
                throw new InvalidDataException($"B06 rejected exit fill {evidence.Event.EventIdentity}: {result.ConflictCode}.");
            results.Add(result);
        }
        return results.AsReadOnly();
    }

    /// <summary>Read-only validation for the Host's global recovery preflight.</summary>
    public async Task PreflightSyntheticExitGrossFillsAsync(IDcaIntentJournal journal, DcaExecutionScope scope,
        Guid exitIntentId, BcReservationReceiptRequestV1 positionReservationRequest,
        CancellationToken cancellationToken = default, IReadOnlySet<Guid>? verifiedHostReceiptIds = null)
    {
        var events = await PrepareSyntheticExitGrossFillsAsync(journal, scope, exitIntentId,
            positionReservationRequest, cancellationToken);
        await ValidateAveragingReplayEventsAsync(events, cancellationToken, verifiedHostReceiptIds);
    }

    private async Task<FinancialEventEvidenceV1[]> PrepareSyntheticExitGrossFillsAsync(IDcaIntentJournal journal,
        DcaExecutionScope scope, Guid exitIntentId, BcReservationReceiptRequestV1 positionReservationRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(positionReservationRequest);
        var request = positionReservationRequest;
        var snapshot = journal is SqliteDcaIntentJournal sqlite
            ? sqlite.FindExistingRecovery(scope.Key) : journal.LoadRecovery(scope.Key);
        var target = snapshot?.Intents.SingleOrDefault(x => x.Intent.Id == exitIntentId)
            ?? throw new InvalidDataException("Durable exit Coordinator intent is missing.");
        var exit = await durableIntentStore.FindByIdempotencyKeyAsync(target.Intent.IdempotencyKey, cancellationToken)
            ?? throw new InvalidDataException("Exit W5 projection is missing.");
        if (exit.Id != exitIntentId || exit.AccountId != target.Intent.AccountId ||
            exit.BotId != target.Intent.BotId || exit.DealId != target.Intent.DealId ||
            exit.Symbol != target.Intent.Symbol || exit.Kind != target.Intent.Kind ||
            exit.RequestedAmount != target.Intent.RequestedAmount || exit.AmountUnit != target.Intent.AmountUnit ||
            exit.State != OrderIntentState.Durable || target.DispatchBinding is not { } dispatch ||
            dispatch.Scope != scope || dispatch.Amount != exit.RequestedAmount ||
            dispatch.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
            target.State is not (DcaCoordinatedOrderState.PartiallyFilled or DcaCoordinatedOrderState.Filled))
            throw new InvalidDataException("Exit W5 projection and claimed Coordinator evidence conflict.");

        var position = await durableIntentStore.FindByIdempotencyKeyAsync(request.Scope.ClientOrderId, cancellationToken)
            ?? throw new InvalidDataException("Original position intent is missing.");
        if (position.Kind != OrderIntentKind.Entry || position.Id != request.Scope.BIntentId ||
            position.AccountId != exit.AccountId || position.BotId != exit.BotId || position.DealId != exit.DealId ||
            position.Symbol != exit.Symbol || request.Scope.Environment != scope.Environment ||
            request.Scope.DealGeneration != scope.Generation || request.Scope.StrategyRevision != scope.Strategy.Version ||
            snapshot!.Intents.Count(x => x.Intent.Id == position.Id && x.Scope == scope &&
                x.Intent.Kind == OrderIntentKind.Entry && x.State == DcaCoordinatedOrderState.Filled) != 1)
            throw new InvalidDataException("Original position reservation does not bind this exit scope.");

        var operation = await durableIntentStore.FindOperationAsync(position.Id, cancellationToken)
            ?? throw new InvalidDataException("Original position W5 operation is missing.");
        var binding = await durableIntentStore.FindReceiptBindingAsync(position.Id, cancellationToken)
            ?? throw new InvalidDataException("Original position W5 binding is missing.");
        var receipt = await cReservationStore.FindCommittedReceiptAsync(request.OperationId, operation.RequestDigest, cancellationToken)
            ?? throw new InvalidDataException("Original position C receipt is missing.");
        ValidateReceiptBinding(position.Id, position, request, operation, binding, receipt, receipt);
        var disposition = await cReservationStore.ReadDispositionSnapshotAsync(request.OperationId, cancellationToken);
        if (disposition?.CurrentStatus != "HELD" || disposition.ReservationReceipt != receipt)
            throw new InvalidDataException("Original position reservation must remain held.");

        // Every contributing opening order must retain its own validated W5/C binding.
        foreach (var opening in snapshot!.Intents.Where(x => x.Intent.Kind is OrderIntentKind.Entry or OrderIntentKind.Averaging))
        {
            if (opening.Scope != scope || opening.State != DcaCoordinatedOrderState.Filled)
                throw new InvalidDataException("Opening order is not fully reconciled for exit.");
            var stored = await durableIntentStore.FindByIdempotencyKeyAsync(opening.Intent.IdempotencyKey, cancellationToken)
                ?? throw new InvalidDataException("Opening W5 intent is missing.");
            if (stored.Id != opening.Intent.Id || stored.AccountId != scope.AccountId ||
                stored.DealId != scope.DealId || stored.BotId != scope.BotId || stored.Symbol != scope.Symbol ||
                stored.Kind != opening.Intent.Kind)
                throw new InvalidDataException("Opening W5 identity conflicts with the Coordinator.");
            var openingOperation = await durableIntentStore.FindOperationAsync(stored.Id, cancellationToken)
                ?? throw new InvalidDataException("Opening W5 operation is missing.");
            var openingBinding = await durableIntentStore.FindReceiptBindingAsync(stored.Id, cancellationToken)
                ?? throw new InvalidDataException("Opening W5 receipt binding is missing.");
            var openingReceipt = await cReservationStore.FindCommittedReceiptAsync(openingOperation.OperationId,
                openingOperation.RequestDigest, cancellationToken)
                ?? throw new InvalidDataException("Opening C receipt is missing.");
            var openingRequest = new BcReservationReceiptRequestV1(openingReceipt.Scope, openingReceipt.OperationId,
                openingReceipt.AmountNumerator, openingReceipt.AmountDenominator, openingReceipt.CapacityVersionBefore,
                openingReceipt.SnapshotId, openingReceipt.SnapshotDigest, openingReceipt.PolicyRevision,
                openingReceipt.ConfigurationRevision, openingReceipt.DecisionDigest);
            if (openingReceipt.Scope.DealGeneration != scope.Generation ||
                openingReceipt.Scope.StrategyRevision != scope.Strategy.Version ||
                openingReceipt.Scope.ClientOrderId != opening.Intent.IdempotencyKey)
                throw new InvalidDataException("Opening C receipt scope conflicts with the Coordinator.");
            ValidateReceiptBinding(stored.Id, stored, openingRequest, openingOperation, openingBinding, openingReceipt, openingReceipt);
            var held = await cReservationStore.ReadDispositionSnapshotAsync(openingOperation.OperationId, cancellationToken);
            if (held?.CurrentStatus != "HELD" || held.ReservationReceipt != openingReceipt)
                throw new InvalidDataException("Every opening reservation must remain held.");
        }
        var execution = ValidateSyntheticOrderProgress(snapshot, scope, exit, request, exitAgainstPosition: true);
        if (snapshot.Intents.Count(x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) != 1 ||
            snapshot.Intents.Any(x => x.Intent.Id != exitIntentId && x.State != DcaCoordinatedOrderState.Filled) ||
            snapshot.Fills.Any(x => x.IntentId != exitIntentId && x.Sequence > execution.Fills[0].Sequence) ||
            ExactRational.Parse(snapshot.ExposureQuantity.ToString(CultureInfo.InvariantCulture)) + execution.FilledQuantity !=
                ExactRational.Parse(exit.RequestedAmount.ToString(CultureInfo.InvariantCulture)))
            throw new InvalidDataException("Exit must be the sole full-residual intent with no later position changes.");
        return execution.Fills.Select(fill =>
            SyntheticAckFillEvidenceAdapter.CreateOrderFill(exit, request, receipt, fill)).ToArray();
    }

    public async Task<OfflineBcdFinancialIntegrationResult> RunSyntheticAsync(Guid intentId,
        long expectedBVersion, BcReservationReceiptRequestV1 request, string dResultJson,
        string canonicalDInput, SyntheticCoordinatorVenueEvidenceV1 coordinatorEvidence,
        CancellationToken cancellationToken = default, Action<string>? syntheticCommitObserver = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(coordinatorEvidence);
        var intent = await durableIntentStore.FindByIdempotencyKeyAsync(request.Scope.ClientOrderId, cancellationToken)
            ?? throw new InvalidDataException("Synthetic B/C/B06 integration requires an existing durable B intent.");
        ValidateIntentAndRequest(intentId, intent, request);
        ValidateCoordinatorVenueEvidence(intent, request, coordinatorEvidence);

        // The workflow is the sole writer to synthetic C. Replays of its W5 operation use lookup-only recovery.
        var workflowReceipt = await bcdWorkflow.ReserveAndBindAsync(intentId, expectedBVersion,
            request, dResultJson, canonicalDInput, cancellationToken);

        var operation = await durableIntentStore.FindOperationAsync(intentId, cancellationToken)
            ?? throw new InvalidDataException("W5 operation was not durably prepared.");
        var binding = await durableIntentStore.FindReceiptBindingAsync(intentId, cancellationToken)
            ?? throw new InvalidDataException("W5 receipt binding was not durably reconciled.");
        var cReceipt = await cReservationStore.FindCommittedReceiptAsync(request.OperationId,
                operation.RequestDigest, cancellationToken)
            ?? throw new InvalidDataException("Committed synthetic C receipt is unavailable for read-only verification.");

        ValidateReceiptBinding(intentId, intent, request, operation, binding, workflowReceipt, cReceipt);

        // All scope, amount, held-receipt, and W5 binding checks finish before any B06 event is appended.
        var fixture = SyntheticAckFillEvidenceAdapter.Create(intent, request, cReceipt, coordinatorEvidence);
        var firstEvent = true;
        foreach (var eventEvidence in fixture.Events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var append = await financialEventStore.AppendEventAsync(eventEvidence, cancellationToken);
            if (append.Disposition == FinancialEventAppendDisposition.Conflict)
                throw new InvalidDataException($"B06 rejected synthetic event {eventEvidence.Event.EventIdentity}: {append.ConflictCode}.");
            if (firstEvent) { firstEvent = false; syntheticCommitObserver?.Invoke("after-first-b06-event-persisted"); }
        }

        var coverageReferences = new List<SyntheticCB06CoverageReferenceV1>(fixture.Coverage.Count);
        foreach (var coverage in fixture.Coverage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recorded = await financialEventStore.RecordHistoryCoverageAsync(coverage, cancellationToken);
            if (recorded.Disposition == FinancialHistoryCoverageDisposition.Conflict)
                throw new InvalidDataException($"B06 rejected synthetic coverage {coverage.CoverageId:D}: {recorded.ConflictCode}.");
            coverageReferences.Add(new SyntheticCB06CoverageReferenceV1(coverage.Source, recorded.CoverageId,
                recorded.CoverageDigest));
        }

        var settlementResult = await financialEventStore.CreateSettlementAsync(fixture.SettlementRequest, cancellationToken);
        if (settlementResult.Disposition is not (FinancialSettlementDisposition.Created or FinancialSettlementDisposition.ExactReplay))
            throw new InvalidDataException($"B06 synthetic settlement did not complete: {string.Join(",", settlementResult.Reasons)}.");
        syntheticCommitObserver?.Invoke("after-settlement-persisted");

        var settlementReceipt = await financialEventStore.ReadSettlementAsync(
                fixture.SettlementRequest, cancellationToken)
            ?? throw new InvalidDataException("B06 synthetic settlement could not be read back after creation.");
        if (settlementReceipt.ReceiptDigest != settlementResult.ReceiptDigest ||
            settlementReceipt.InputEventDigest.Length != 64 || settlementReceipt.CoverageDigest.Length != 64)
            throw new InvalidDataException("B06 settlement readback does not match the created immutable receipt.");

        var eventReferences = fixture.Events.Select(x => new SyntheticCB06EventReferenceV1(
            x.Event.Source, x.Event.EventIdentity, x.Event.PayloadDigest)).ToArray();
        var dispositionSnapshot = await cReservationStore.ReadDispositionSnapshotAsync(request.OperationId,
            cancellationToken) ?? throw new InvalidDataException("C reservation disposition could not be read after B06 settlement.");
        SyntheticCDispositionReceiptV1? dispositionReceipt = null;
        if (dispositionSnapshot.CurrentStatus == "RELEASED")
        {
            // A restart after the C transaction returns the immutable existing decision without asking for a second effect.
            dispositionReceipt = dispositionSnapshot.LatestDispositionReceipt;
            if (dispositionReceipt is null || dispositionReceipt.DispositionKind != "RELEASE" ||
                dispositionReceipt.SettlementIdentity != settlementReceipt.SettlementIdentity ||
                dispositionReceipt.SettlementRevision != settlementReceipt.Revision ||
                dispositionReceipt.SettlementReceiptDigest != settlementReceipt.ReceiptDigest ||
                dispositionReceipt.InputEventDigest != settlementReceipt.InputEventDigest ||
                dispositionReceipt.CoverageDigest != settlementReceipt.CoverageDigest ||
                dispositionReceipt.EvidenceDigest.Length != 64)
                throw new InvalidDataException("Released C reservation does not reference this exact immutable B06 settlement.");
        }
        else if (dispositionEvidenceAuthority is not null)
        {
            var evidenceRequest = new SyntheticCReleaseEvidenceRequestV1(cReceipt, settlementReceipt,
                eventReferences, coverageReferences.OrderBy(x => x.Source).ToArray(), dispositionSnapshot,
                settlementReceipt.CreatedAtUtc);
            var releaseEvidence = await dispositionEvidenceAuthority.CollectCompleteEvidenceAsync(
                evidenceRequest, cancellationToken);
            if (releaseEvidence is not null)
            {
                dispositionReceipt = await cReservationStore.TryReleaseAsync(releaseEvidence, settlementReceipt,
                    eventReferences, coverageReferences.OrderBy(x => x.Source).ToArray(), cancellationToken);
                dispositionSnapshot = await cReservationStore.ReadDispositionSnapshotAsync(request.OperationId,
                    cancellationToken) ?? throw new InvalidDataException("C reservation disposition readback failed after release commit.");
                if (dispositionSnapshot.CurrentStatus != "RELEASED" ||
                    dispositionSnapshot.LatestDispositionReceipt?.ReceiptDigest != dispositionReceipt.ReceiptDigest ||
                    dispositionReceipt.DispositionKind != "RELEASE" ||
                    dispositionReceipt.EvidenceDigest != releaseEvidence.EvidenceDigest ||
                    dispositionReceipt.SettlementReceiptDigest != settlementReceipt.ReceiptDigest)
                    throw new InvalidDataException("C release disposition does not match the committed independent evidence.");
            }
        }

        return new OfflineBcdFinancialIntegrationResult(cReceipt, fixture.AcknowledgementEventIdentity,
            fixture.FillEventIdentity, fixture.Events.Select(x => x.Event.EventIdentity).ToArray(),
            fixture.Coverage.Select(x => x.CoverageId).ToArray(), settlementResult, settlementReceipt,
            dispositionSnapshot, dispositionReceipt);
    }

    private static void ValidateCoordinatorVenueEvidence(OrderIntent intent,
        BcReservationReceiptRequestV1 request, SyntheticCoordinatorVenueEvidenceV1 evidence)
    {
        if (evidence.IntentId != intent.Id || evidence.Scope is null || !evidence.Scope.IsValid ||
            evidence.Scope.AccountId != intent.AccountId || evidence.Scope.DealId != intent.DealId ||
            evidence.Scope.BotId != intent.BotId || evidence.Scope.Symbol != intent.Symbol ||
            evidence.Scope.Environment != request.Scope.Environment ||
            evidence.AcknowledgementEventIdentity.Length == 0 || evidence.AcknowledgementEvidenceId.Length == 0 ||
            evidence.FillEventIdentity.Length == 0 || evidence.FillEvidenceId.Length == 0 || evidence.VenueFillId.Length == 0 ||
            evidence.AcknowledgementEventIdentity == evidence.FillEventIdentity || evidence.BaseQuantity <= 0 ||
            evidence.FillPrice <= 0 || !evidence.FillTerminal || evidence.AcknowledgedAtUtc.Offset != TimeSpan.Zero ||
            evidence.FilledAtUtc.Offset != TimeSpan.Zero || evidence.FilledAtUtc < evidence.AcknowledgedAtUtc ||
            intent.AmountUnit != RequestedAmountUnit.QuoteNotional)
            throw new InvalidDataException("Synthetic coordinator evidence is incomplete or inconsistent.");
        var baseQuantity = ExactRational.Parse(evidence.BaseQuantity.ToString(CultureInfo.InvariantCulture));
        var fillPrice = ExactRational.Parse(evidence.FillPrice.ToString(CultureInfo.InvariantCulture));
        var quoteNotional = ExactRational.Parse(intent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
        if (baseQuantity * fillPrice != quoteNotional ||
            request.AmountNumerator != quoteNotional.Numerator.ToString(CultureInfo.InvariantCulture) ||
            request.AmountDenominator != quoteNotional.Denominator.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("Coordinator base fill and price do not equal the reserved quote notional.");
    }

    private static void ValidateIntentAndRequest(Guid intentId, OrderIntent intent,
        BcReservationReceiptRequestV1 request)
    {
        var scope = request.Scope;
        if (intentId == Guid.Empty || intent.Id != intentId || intent.State != OrderIntentState.Durable ||
            intent.AmountUnit != RequestedAmountUnit.QuoteNotional ||
            scope.BIntentId != intent.Id || scope.AccountId != intent.AccountId || scope.DealId != intent.DealId ||
            !string.Equals(scope.ClientOrderId, intent.IdempotencyKey, StringComparison.Ordinal) ||
            !string.Equals(scope.Environment, "SYNTHETIC", StringComparison.Ordinal) ||
            scope.DealGeneration < 1 || scope.StrategyRevision < 1 || request.PolicyRevision < 1 ||
            request.ConfigurationRevision < 1 || request.OperationId == Guid.Empty)
            throw new InvalidDataException("Durable B intent and synthetic C request identity, scope, or environment differ.");

        if (!TryParseRational(request.AmountNumerator, request.AmountDenominator, out var requestedAmount) ||
            requestedAmount != ExactRational.Parse(intent.RequestedAmount.ToString(CultureInfo.InvariantCulture)))
            throw new InvalidDataException("Synthetic C quote-notional amount does not equal the durable B intent amount.");
    }

    private static void ValidateReceiptBinding(Guid intentId, OrderIntent intent,
        BcReservationReceiptRequestV1 request, FourCommas.Persistence.Entities.DurableOperationRow operation,
        DurableReceiptBinding binding, BcReservationReceiptV1 workflowReceipt, BcReservationReceiptV1 cReceipt)
    {
        if (!BcReservationReceiptCodec.IsValid(workflowReceipt) || !BcReservationReceiptCodec.IsValid(cReceipt) ||
            workflowReceipt != cReceipt || cReceipt.ReservationStatus != "HELD" ||
            cReceipt.Scope != request.Scope || cReceipt.OperationId != request.OperationId ||
            cReceipt.AmountDimension != "QUOTE_NOTIONAL" || cReceipt.AmountUnit != "USDT" ||
            cReceipt.RequestDigest != BcReservationReceiptCodec.ComputeRequestDigest(request) ||
            cReceipt.AmountNumerator != request.AmountNumerator || cReceipt.AmountDenominator != request.AmountDenominator ||
            cReceipt.SnapshotId != request.SnapshotId || cReceipt.SnapshotDigest != request.SnapshotDigest ||
            cReceipt.PolicyRevision != request.PolicyRevision || cReceipt.ConfigurationRevision != request.ConfigurationRevision ||
            cReceipt.DecisionDigest != request.DecisionDigest || cReceipt.Scope.AccountId != intent.AccountId ||
            cReceipt.Scope.DealId != intent.DealId || cReceipt.Scope.BIntentId != intentId ||
            !string.Equals(cReceipt.Scope.Environment, "SYNTHETIC", StringComparison.Ordinal) ||
            !TryParseRational(cReceipt.AmountNumerator, cReceipt.AmountDenominator, out var receiptAmount) ||
            receiptAmount != ExactRational.Parse(intent.RequestedAmount.ToString(CultureInfo.InvariantCulture)))
            throw new InvalidDataException("Committed synthetic C receipt does not match the exact durable B intent and request.");

        if (operation.IntentId != intentId || operation.OperationId != request.OperationId ||
            operation.State != "Reconciled" || operation.AccountScope != intent.AccountId.ToString("D") ||
            binding.IntentId != intentId || binding.OperationId != operation.OperationId ||
            binding.RequestDigest != operation.RequestDigest || binding.ReceiptId != cReceipt.ReceiptId.ToString("D") ||
            binding.AccountScope != operation.AccountScope || binding.ExecutionScope != operation.ExecutionScope ||
            binding.BindingState != "Validated")
            throw new InvalidDataException("Durable W5 operation and normalized receipt binding do not match the committed C receipt.");

        var requestPayload = JsonSerializer.Deserialize<DurableOperationRequestPayload>(operation.RequestPayloadJson)
            ?? throw new InvalidDataException("Durable W5 request payload is missing.");
        if (!Guid.TryParseExact(requestPayload.OperationId, "N", out var payloadOperationId) ||
            !Guid.TryParseExact(requestPayload.IntentId, "N", out var payloadIntentId))
            throw new InvalidDataException("Durable W5 request identity is not in the canonical N format.");
        var durableRequest = new DurableOperationRequest(payloadIntentId, payloadOperationId,
            requestPayload.ContractVersion, requestPayload.AccountScope, requestPayload.ExecutionScope,
            requestPayload.Fields, operation.RequestDigest);
        durableRequest.Validate();
        if (durableRequest.CanonicalJson() != operation.RequestPayloadJson ||
            durableRequest.IntentId != intentId || durableRequest.OperationId != request.OperationId ||
            durableRequest.ContractVersion != operation.ContractVersion ||
            durableRequest.RequestDigest != operation.RequestDigest ||
            durableRequest.AccountScope != operation.AccountScope ||
            durableRequest.ExecutionScope != operation.ExecutionScope ||
            !durableRequest.Fields.TryGetValue("c_request_digest", out var durableCRequestDigest) ||
            durableCRequestDigest != cReceipt.RequestDigest)
            throw new InvalidDataException("Durable W5 request does not bind the exact synthetic C request and scopes.");

        var receiptPayload = JsonSerializer.Deserialize<ReservationReceiptPayload>(binding.ReceiptPayloadJson)
            ?? throw new InvalidDataException("Durable W5 receipt payload is missing.");
        if (!Guid.TryParseExact(receiptPayload.OperationId, "N", out var receiptOperationId) ||
            !Guid.TryParseExact(receiptPayload.IntentId, "N", out var receiptIntentId))
            throw new InvalidDataException("Durable W5 receipt identity is not in the canonical N format.");
        var recalculatedReceipt = ReservationReceiptV1.Create(receiptOperationId, receiptIntentId,
            receiptPayload.ContractVersion, receiptPayload.ReceiptId, receiptPayload.RequestDigest,
            receiptPayload.AccountScope, receiptPayload.ExecutionScope, receiptPayload.RecoveryState,
            receiptPayload.EvidenceReferences, receiptPayload.Fields);
        if (recalculatedReceipt.ReceiptDigest != binding.ReceiptDigest)
            throw new InvalidDataException("Durable W5 receipt digest does not match its canonical payload.");
        var durableReceipt = recalculatedReceipt;
        durableReceipt.Validate();
        if (durableReceipt.CanonicalJson() != binding.ReceiptPayloadJson ||
            durableReceipt.IntentId != intentId || durableReceipt.OperationId != request.OperationId ||
            durableReceipt.ContractVersion != operation.ContractVersion ||
            durableReceipt.RequestDigest != operation.RequestDigest || durableReceipt.ReceiptDigest != binding.ReceiptDigest ||
            durableReceipt.AccountScope != operation.AccountScope || durableReceipt.ExecutionScope != operation.ExecutionScope ||
            durableReceipt.ReceiptId != cReceipt.ReceiptId.ToString("D") ||
            !durableReceipt.Fields.TryGetValue("c_request_digest", out var cRequestDigest) ||
            cRequestDigest != cReceipt.RequestDigest ||
            !durableReceipt.Fields.TryGetValue("c_receipt_json", out var cReceiptJson) ||
            JsonSerializer.Deserialize<BcReservationReceiptV1>(cReceiptJson) != cReceipt)
            throw new InvalidDataException("Durable W5 receipt payload does not contain the exact committed C receipt evidence.");
    }

    private static bool TryParseRational(string numeratorText, string denominatorText, out ExactRational value)
    {
        value = ExactRational.Zero;
        if (!BigInteger.TryParse(numeratorText, System.Globalization.NumberStyles.None,
                CultureInfo.InvariantCulture, out var numerator) ||
            !BigInteger.TryParse(denominatorText, System.Globalization.NumberStyles.None,
                CultureInfo.InvariantCulture, out var denominator) || denominator <= BigInteger.Zero)
            return false;
        value = ExactRational.FromInteger(numerator) / ExactRational.FromInteger(denominator);
        return true;
    }

    private sealed record DurableOperationRequestPayload(int ContractVersion, string OperationId, string IntentId,
        string AccountScope, string ExecutionScope, IReadOnlyDictionary<string, string> Fields);
    private sealed record ReservationReceiptPayload(int ContractVersion, string OperationId, string IntentId,
        string ReceiptId, string RequestDigest, string AccountScope, string ExecutionScope, string RecoveryState,
        IReadOnlyList<string> EvidenceReferences, IReadOnlyDictionary<string, string> Fields);
}

/// <summary>
/// Synthetic evidence adapter: consumes validated Coordinator acknowledgement and fill identities, generates the
/// bounded local fill payload plus zero-value markers for other B06 sources, and makes no venue-semantic claim.
/// </summary>
internal static class SyntheticAckFillEvidenceAdapter
{
    private const string SourceSystem = "4COMMAS-R3.3-SYNTHETIC-B06-FIXTURE";
    private const string SourceRevision = "synthetic-r3.3-b06-fixture-v1";
    private const string ContractVersion = "B06.synthetic.r3.3.fixture.v1";
    private const int CoveragePageSize = 100;

    public static FinancialEventEvidenceV1 CreateOrderFill(OrderIntent intent,
        BcReservationReceiptRequestV1 request, BcReservationReceiptV1 receipt, DcaFillObservation fill)
    {
        if (intent.Kind == OrderIntentKind.Averaging)
            return CreateAveragingFill(intent, request, receipt, fill);

        var quantity = ExactRational.Parse(fill.Quantity.ToString(CultureInfo.InvariantCulture));
        var price = ExactRational.Parse(fill.Price.ToString(CultureInfo.InvariantCulture));
        var isExit = intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss;
        var identity = isExit
            ? $"synthetic-coordinator-exit-fill:{fill.EventId:N}"
            : $"synthetic-coordinator-fill:{fill.EventId:N}";
        var dealScope = $"synthetic-deal:{intent.DealId:N}:intent:{intent.Id:N}:operation:{request.OperationId:N}";
        return CreateEvent(intent, request, receipt, dealScope, fill.FilledAtUtc,
            new EventSpec(FinancialEventSource.Fills, isExit ? "exit-fill" : "fill",
                FinancialEventCategory.Fill, FinancialDimension.QuoteNotional, quantity * price,
                isExit ? "SYNTHETIC_COORDINATOR_BASE_EXIT_FILL_CONVERTED_TO_QUOTE" :
                    "SYNTHETIC_COORDINATOR_BASE_FILL_CONVERTED_TO_QUOTE",
                identity, fill.EvidenceId, fill.Quantity, fill.Price, fill.VenueFillId,
                isExit ? intent.Kind.ToString() : null));
    }

    public static FinancialEventEvidenceV1 CreateAveragingFill(OrderIntent intent,
        BcReservationReceiptRequestV1 request, BcReservationReceiptV1 receipt, DcaFillObservation fill)
    {
        var quantity = ExactRational.Parse(fill.Quantity.ToString(CultureInfo.InvariantCulture));
        var price = ExactRational.Parse(fill.Price.ToString(CultureInfo.InvariantCulture));
        return CreateEvent(intent, request, receipt,
            $"synthetic-r7-averaging:{intent.DealId:N}:intent:{intent.Id:N}:operation:{request.OperationId:N}",
            fill.FilledAtUtc, new EventSpec(FinancialEventSource.Fills, "averaging-fill",
                FinancialEventCategory.Fill, FinancialDimension.QuoteNotional, quantity * price,
                "SYNTHETIC_COORDINATOR_BASE_FILL_CONVERTED_TO_QUOTE",
                $"synthetic-coordinator-fill:{fill.EventId:N}", fill.EvidenceId, fill.Quantity, fill.Price,
                fill.VenueFillId));
    }

    internal sealed record Fixture(IReadOnlyList<FinancialEventEvidenceV1> Events,
        IReadOnlyList<FinancialHistoryCoverageV1> Coverage,
        FinancialSettlementRequestV1 SettlementRequest,
        string AcknowledgementEventIdentity, string FillEventIdentity);

    public static Fixture Create(OrderIntent intent, BcReservationReceiptRequestV1 request,
        BcReservationReceiptV1 receipt, SyntheticCoordinatorVenueEvidenceV1 coordinatorEvidence)
    {
        var amount = ExactRational.Parse(intent.RequestedAmount.ToString(CultureInfo.InvariantCulture));
        var operationId = request.OperationId;
        var intentId = intent.Id;
        var dealScope = $"synthetic-deal:{intent.DealId:N}:intent:{intentId:N}:operation:{operationId:N}";
        var occurredAt = coordinatorEvidence.AcknowledgedAtUtc;
        if (occurredAt < DateTimeOffset.MinValue.AddMinutes(1) || occurredAt > DateTimeOffset.MaxValue.AddMinutes(-2))
            throw new InvalidDataException("Durable intent timestamp is outside the deterministic synthetic evidence window.");

        var eventSpecs = new[]
        {
            new EventSpec(FinancialEventSource.Orders, "ack", FinancialEventCategory.Adjustment,
                FinancialDimension.PendingOrderCommitment, amount, "ACKNOWLEDGED",
                coordinatorEvidence.AcknowledgementEventIdentity, coordinatorEvidence.AcknowledgementEvidenceId),
            new EventSpec(FinancialEventSource.Fills, "fill", FinancialEventCategory.Fill,
                FinancialDimension.QuoteNotional, amount,
                "SYNTHETIC_COORDINATOR_BASE_FILL_CONVERTED_TO_QUOTE",
                coordinatorEvidence.FillEventIdentity, coordinatorEvidence.FillEvidenceId,
                coordinatorEvidence.BaseQuantity, coordinatorEvidence.FillPrice),
            new EventSpec(FinancialEventSource.Account, "account-marker", FinancialEventCategory.Adjustment,
                FinancialDimension.AccountBalance, ExactRational.Zero, "SYNTHETIC_ZERO_ACTIVITY_MARKER"),
            new EventSpec(FinancialEventSource.Position, "position-marker", FinancialEventCategory.Adjustment,
                FinancialDimension.UnrealizedPnl, ExactRational.Zero, "SYNTHETIC_ZERO_ACTIVITY_MARKER"),
            new EventSpec(FinancialEventSource.Costs, "costs-marker", FinancialEventCategory.TradingFee,
                FinancialDimension.TradingFee, ExactRational.Zero, "SYNTHETIC_ZERO_ACTIVITY_MARKER"),
            new EventSpec(FinancialEventSource.History, "history-marker", FinancialEventCategory.RealizedPnl,
                FinancialDimension.RealizedPnl, ExactRational.Zero, "SYNTHETIC_ZERO_ACTIVITY_MARKER")
        };

        var events = eventSpecs.Select(spec => CreateEvent(intent, request, receipt, dealScope, occurredAt, spec)).ToArray();
        var coverageStart = occurredAt.AddMinutes(-1);
        var coverageEnd = occurredAt.AddMinutes(1);
        var observedAt = occurredAt.AddMinutes(1);
        var coverage = eventSpecs.Select(spec => CreateCoverage(intent, request, dealScope,
            coverageStart, coverageEnd, observedAt, spec)).ToArray();
        var settlementRequest = new FinancialSettlementRequestV1(
            $"synthetic-r3.3:{intentId:N}:{operationId:N}", 1, intent.AccountId.ToString("D"),
            intent.DealId, "SYNTHETIC", dealScope, coverageStart, coverageEnd,
            Enum.GetValues<FinancialEventSource>().OrderBy(x => x).ToArray(), ContractVersion,
            occurredAt.AddMinutes(2));

        return new Fixture(events, coverage, settlementRequest,
            events.Single(x => x.Event.Source == FinancialEventSource.Orders).Event.EventIdentity,
            events.Single(x => x.Event.Source == FinancialEventSource.Fills).Event.EventIdentity);
    }

    private static FinancialEventEvidenceV1 CreateEvent(OrderIntent intent,
        BcReservationReceiptRequestV1 request, BcReservationReceiptV1 receipt, string dealScope,
        DateTimeOffset occurredAt, EventSpec spec)
    {
        var identity = spec.EventIdentity ?? $"r33:{request.OperationId:N}:{spec.Source.ToString().ToLowerInvariant()}:{spec.Kind}";
        var amount = spec.Amount;
        var payloadFields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["accountId"] = intent.AccountId.ToString("D"),
            ["amountDenominator"] = amount.Denominator.ToString(CultureInfo.InvariantCulture),
            ["amountNumerator"] = amount.Numerator.ToString(CultureInfo.InvariantCulture),
            ["currency"] = "USDT",
            ["dealId"] = intent.DealId.ToString("D"),
            ["dealScope"] = dealScope,
            ["eventKind"] = spec.Kind,
            ["intentId"] = intent.Id.ToString("D"),
            ["operationId"] = request.OperationId.ToString("D"),
            ["receiptDigest"] = receipt.ReceiptDigest,
            ["receiptId"] = receipt.ReceiptId.ToString("D"),
            ["source"] = spec.Source.ToString(),
            ["syntheticStatus"] = spec.Status
        };
        if (spec.EvidenceId is not null) payloadFields["coordinatorEvidenceId"] = spec.EvidenceId;
        if (spec.BaseQuantity is { } baseQuantity)
            payloadFields["baseQuantity"] = baseQuantity.ToString(CultureInfo.InvariantCulture);
        if (spec.FillPrice is { } fillPrice)
            payloadFields["fillPrice"] = fillPrice.ToString(CultureInfo.InvariantCulture);
        if (spec.VenueFillId is not null) payloadFields["venueFillId"] = spec.VenueFillId;
        if (spec.ExitRole is not null) payloadFields["orderRole"] = spec.ExitRole;
        var payload = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(payloadFields));
        var eventDigest = FinancialCanonicalJson.Digest(payload);
        var item = new FinancialEvent(spec.Source, intent.AccountId.ToString("D"), intent.DealId,
            "SYNTHETIC", spec.Category, identity, SourceRevision, identity, payload, eventDigest,
            spec.Dimension, amount, "USDT", occurredAt, occurredAt, null,
            AttributionStatus.Resolved, ContractVersion);
        return new FinancialEventEvidenceV1(item, SourceSystem, identity,
            dealScope, request.Scope.DealGeneration, true, FinancialCorrectionTreatment.None, null,
            [$"synthetic-r3.3:operation:{request.OperationId:N}", $"synthetic-r3.3:receipt:{receipt.ReceiptId:N}"]);
    }

    private static FinancialHistoryCoverageV1 CreateCoverage(OrderIntent intent,
        BcReservationReceiptRequestV1 request, string dealScope, DateTimeOffset intervalStart,
        DateTimeOffset intervalEnd, DateTimeOffset observedAt, EventSpec spec)
    {
        var coverageId = DeterministicGuid($"r33-coverage|{intent.Id:N}|{request.OperationId:N}|{spec.Source}");
        var response = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["completeSyntheticFixture"] = "true",
            ["dealId"] = intent.DealId.ToString("D"),
            ["dealScope"] = dealScope,
            ["intentId"] = intent.Id.ToString("D"),
            ["operationId"] = request.OperationId.ToString("D"),
            ["source"] = spec.Source.ToString(),
            ["sourceRevision"] = SourceRevision
        };
        var responseDigest = FinancialCanonicalJson.Digest(
            FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(response)));
        return new FinancialHistoryCoverageV1(coverageId, spec.Source, SourceSystem,
            intent.AccountId.ToString("D"), intent.DealId, "SYNTHETIC", dealScope,
            intervalStart, intervalEnd, SourceRevision, responseDigest, 1, 1, 1, CoveragePageSize,
            false, false, false, null, false, null, null, 0, true, observedAt, ContractVersion);
    }

    private static Guid DeterministicGuid(string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(digest.AsSpan(0, 16));
    }

    private sealed record EventSpec(FinancialEventSource Source, string Kind,
        FinancialEventCategory Category, FinancialDimension Dimension, ExactRational Amount, string Status,
        string? EventIdentity = null, string? EvidenceId = null,
        decimal? BaseQuantity = null, decimal? FillPrice = null, string? VenueFillId = null, string? ExitRole = null);
}
