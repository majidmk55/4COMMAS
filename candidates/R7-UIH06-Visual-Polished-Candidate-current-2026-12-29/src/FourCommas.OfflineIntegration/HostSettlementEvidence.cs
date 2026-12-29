using FourCommas.Domain.Trading;
using FourCommas.Persistence;

namespace FourCommas.OfflineIntegration;

public sealed record HostSettlementFill(DcaFillObservation Fill, bool IsExit, FinancialEventEvidenceV1 Expected);
public sealed record HostSettlementEvidence(IReadOnlyList<HostSettlementFill> Fills,
    IReadOnlyList<FinancialEventEvidenceV1> LegacyMarkers);

public sealed partial class OfflineBcdFinancialIntegrationService
{
    // Builds expected immutable B06 evidence from the durable Coordinator and W5/C bindings.
    // The caller must compare the complete deal row set in its settlement transaction.
    public async Task<HostSettlementEvidence> ReadHostSettlementEvidenceAsync(SqliteDcaIntentJournal journal,
        DcaExecutionScope scope, IReadOnlySet<string> existingIdentities, CancellationToken ct = default)
    {
        if (!scope.IsValid || scope.Environment != "SYNTHETIC")
            throw new InvalidDataException("A synthetic execution scope is required.");
        var snapshot = journal.FindExistingRecovery(scope.Key);
        if (snapshot is not { Complete: true, ExposureKnown: true, Quarantined: false } ||
            snapshot.Intents.Any(x => x.Scope != scope) ||
            snapshot.Intents.Count(x => x.Intent.Kind == OrderIntentKind.Entry) != 1 ||
            snapshot.Intents.Count(x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) != 1)
            throw new InvalidDataException("A complete scoped entry and single exit are required.");
        var fills = new List<HostSettlementFill>();
        var markers = new List<FinancialEventEvidenceV1>();
        BcReservationReceiptRequestV1? entryRequest = null;
        foreach (var order in snapshot.Intents.OrderBy(x => x.Sequence))
        {
            var intent = await durableIntentStore.FindByIdempotencyKeyAsync(order.Intent.IdempotencyKey, ct)
                ?? throw new InvalidDataException("Missing durable order.");
            if (intent.Id != order.Intent.Id || intent.AccountId != scope.AccountId ||
                intent.DealId != scope.DealId || intent.BotId != scope.BotId ||
                intent.Symbol != scope.Symbol || intent.Kind != order.Intent.Kind)
                throw new InvalidDataException("Cross-scope durable order.");
            var isExit = intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss;
            BcReservationReceiptRequestV1 request;
            BcReservationReceiptV1 receipt;
            if (isExit)
            {
                request = entryRequest ?? throw new InvalidDataException("Entry must precede exit.");
                var op = await durableIntentStore.FindOperationAsync(request.Scope.BIntentId, ct)
                    ?? throw new InvalidDataException("Missing entry operation.");
                receipt = await cReservationStore.FindCommittedReceiptAsync(request.OperationId, op.RequestDigest, ct)
                    ?? throw new InvalidDataException("Missing entry reservation.");
                await PrepareSyntheticExitGrossFillsAsync(journal, scope, intent.Id, request, ct);
            }
            else
            {
                if (intent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging))
                    throw new InvalidDataException("Unsupported order role.");
                var op = await durableIntentStore.FindOperationAsync(intent.Id, ct)
                    ?? throw new InvalidDataException("Missing opening operation.");
                var binding = await durableIntentStore.FindReceiptBindingAsync(intent.Id, ct)
                    ?? throw new InvalidDataException("Missing opening binding.");
                receipt = await cReservationStore.FindCommittedReceiptAsync(op.OperationId, op.RequestDigest, ct)
                    ?? throw new InvalidDataException("Missing opening reservation.");
                request = new(receipt.Scope, receipt.OperationId, receipt.AmountNumerator, receipt.AmountDenominator,
                    receipt.CapacityVersionBefore, receipt.SnapshotId, receipt.SnapshotDigest, receipt.PolicyRevision,
                    receipt.ConfigurationRevision, receipt.DecisionDigest);
                ValidateReceiptBinding(intent.Id, intent, request, op, binding, receipt, receipt);
                if ((await cReservationStore.ReadDispositionSnapshotAsync(op.OperationId, ct))?.CurrentStatus != "HELD")
                    throw new InvalidDataException("Opening reservation is not held.");
                if (intent.Kind == OrderIntentKind.Entry) entryRequest = request;
            }
            var execution = ValidateSyntheticOrderProgress(snapshot, scope, intent, request, isExit);
            var expected = execution.Fills.Select(f => SyntheticAckFillEvidenceAdapter.CreateOrderFill(intent, request, receipt, f)).ToArray();
            // The original R3.3 entry uses its original six-event fixture. Reconstruct it
            // only when its immutable original fill identity is present.
            if (intent.Kind == OrderIntentKind.Entry && execution.Fills.Count == 1)
            {
                var f = execution.Fills[0];
                if (existingIdentities.Contains(f.EventId.ToString("N")))
                {
                    var a = execution.Acknowledgement;
                    var legacy = SyntheticAckFillEvidenceAdapter.Create(intent, request, receipt,
                        new(intent.Id, scope, a.EventId.ToString("N"), a.EvidenceId, f.EventId.ToString("N"),
                            f.EvidenceId, f.VenueFillId, f.Quantity, f.Price, a.ObservedAtUtc, f.FilledAtUtc,
                            f.OrderTerminalAfterFill));
                    expected = [legacy.Events.Single(x => x.Event.Source == FinancialEventSource.Fills)];
                    markers.AddRange(legacy.Events.Where(x => x.Event.Source != FinancialEventSource.Fills));
                }
            }
            for (var i = 0; i < execution.Fills.Count; i++)
                fills.Add(new(execution.Fills[i], isExit, expected[i]));
        }
        return new(fills.OrderBy(x => x.Fill.Sequence).ToArray(), markers);
    }
}
