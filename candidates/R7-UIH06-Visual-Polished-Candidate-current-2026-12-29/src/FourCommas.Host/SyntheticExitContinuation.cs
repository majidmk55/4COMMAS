using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

public sealed partial class SyntheticExecutionService
{
    // Records an explicitly identified local synthetic fill on the existing exit.
    // This path never creates an intent, dispatches, corrects a receipt or releases a reservation.
    public async Task<SyntheticExitEvaluationView> ContinueSyntheticExitAsync(Guid dealId, Guid intentId,
        Guid fillEventId, decimal quantity, decimal price, CancellationToken cancellationToken = default)
    {
        await recoveryState.Gate.WaitAsync(cancellationToken);
        var appended = false;
        try
        {
            if (!accountBoundary.IsConfigured || accountBoundary.Environment != "SYNTHETIC" ||
                settlementService is null || fillEventId == Guid.Empty || quantity <= 0m || price <= 0m)
                return new("CONTINUATION_HELD", null, null);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dealId &&
                x.AccountId == accountBoundary.AccountId && x.Environment == "SYNTHETIC", cancellationToken);
            if (deal is null || deal.State != "SyntheticOpen" || exitPolicy?.DealId != dealId ||
                exitPolicy.StrategyRevision != deal.ConfigurationVersion)
                return new("CONTINUATION_HELD", null, null);
            var scope = CreateScope(deal);
            var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key);
            if (snapshot is not { Complete: true, ExposureKnown: true, Quarantined: false } ||
                snapshot.Intents.Any(x => x.Scope != scope))
                return new("CONTINUATION_HELD", null, null);
            var exits = snapshot.Intents.Where(x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss).ToArray();
            if (exits.Length != 1 || exits[0].Intent.Id != intentId)
                return new("CONTINUATION_CONFLICT_HELD", null, null);
            var exit = exits[0];
            var prior = snapshot.Fills.SingleOrDefault(x => x.EventId == fillEventId);
            if (prior is not null && (prior.IntentId != intentId || prior.Quantity != quantity || prior.Price != price))
                return new("CONTINUATION_CONFLICT_HELD", exit.Intent.Kind.ToString(), snapshot.ExposureQuantity);
            if (prior is null && (exit.State != DcaCoordinatedOrderState.PartiallyFilled ||
                quantity > snapshot.ExposureQuantity || quantity > exit.Intent.RequestedAmount - exit.ExecutedQuantity))
                return new("CONTINUATION_HELD", exit.Intent.Kind.ToString(), snapshot.ExposureQuantity);
            var validated = await settlementService.ValidateConfiguredAsync(scope, cancellationToken);
            if (validated?.Disposition != FinancialSettlementDisposition.ExactReplay)
                return new("CONTINUATION_RECEIPT_HELD", exit.Intent.Kind.ToString(), snapshot.ExposureQuantity);
            var receipts = await cStore.ListCommittedReceiptsForDealAsync(scope.AccountId, dealId, cancellationToken);
            var receipt = receipts.SingleOrDefault(x => x.Scope.BIntentId == snapshot.Intents
                .Single(x => x.Intent.Kind == OrderIntentKind.Entry).Intent.Id);
            if (receipt is null || (await cStore.ReadDispositionSnapshotAsync(receipt.OperationId, cancellationToken))?.CurrentStatus != "HELD")
                return new("CONTINUATION_HELD", exit.Intent.Kind.ToString(), snapshot.ExposureQuantity);
            var request = new BcReservationReceiptRequestV1(receipt.Scope, receipt.OperationId,
                receipt.AmountNumerator, receipt.AmountDenominator, receipt.CapacityVersionBefore,
                receipt.SnapshotId, receipt.SnapshotDigest, receipt.PolicyRevision,
                receipt.ConfigurationRevision, receipt.DecisionDigest);
            var verifiedIds = (await db.FinancialSettlementReceipts.AsNoTracking().Where(x =>
                x.DealId == dealId && x.AccountScope == scope.AccountId.ToString("D") &&
                x.Environment == scope.Environment && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1")
                .Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet();
            await financialIntegration.PreflightSyntheticExitGrossFillsAsync(coordinatorJournal, scope, intentId,
                request, cancellationToken, verifiedIds);
            if (prior is null)
            {
                var now = DateTimeOffset.UtcNow;
                var coordinator = new DcaOrderCoordinator(scope, coordinatorJournal, new RecordingSyntheticSink(),
                    RejectSyntheticClosureValidator.Instance, () => DateTimeOffset.UtcNow);
                await SyntheticExitProjectionCommit.PrepareAsync(contextFactory, scope, intentId, fillEventId, quantity, price, cancellationToken);
                var result = coordinator.ApplyFill(new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic,
                    $"synthetic-exit-continuation:{fillEventId:N}", now, fillEventId, snapshot.Sequence + 1,
                    coordinator.Version, intentId, $"synthetic-exit-fill:{fillEventId:N}", quantity,
                    RequestedAmountUnit.VerifiedBaseQuantity, price, now, quantity == snapshot.ExposureQuantity));
                if (result.Decision != DcaCoordinatorDecision.Accepted)
                    return new("CONTINUATION_CONFLICT_HELD", exit.Intent.Kind.ToString(), snapshot.ExposureQuantity);
                appended = true;
                R6SyntheticCrashInjection.Hit("after-exit-continuation-fill-persisted", dealId, intentId, receipt.OperationId);
            }
            await financialIntegration.PostSyntheticExitGrossFillsAsync(coordinatorJournal, scope, intentId, request,
                cancellationToken, verifiedIds);
            R6SyntheticCrashInjection.Hit("after-exit-continuation-b06-before-receipt", dealId, intentId, receipt.OperationId);
            var settlement = await settlementService.SettleConfiguredAsync(scope, cancellationToken);
            if (settlement?.Disposition is not (FinancialSettlementDisposition.Created or FinancialSettlementDisposition.ExactReplay))
                throw new InvalidDataException("Synthetic continuation settlement remains held.");
            R6SyntheticCrashInjection.Hit("after-exit-continuation-receipt-before-projection", dealId, intentId, receipt.OperationId);
            await SyntheticExitProjectionCommit.ApplyAsync(contextFactory, scope, intentId, fillEventId, quantity, price, cancellationToken);
            R6SyntheticCrashInjection.Hit("after-exit-continuation-projection-persisted", dealId, intentId, receipt.OperationId);
            var latest = coordinatorJournal.FindExistingRecovery(scope.Key) ?? throw new InvalidDataException("Missing continuation snapshot.");
            recoveryState.MarkNeedsReconciliation(dealId, "exit-reservation-held", "Independent terminal authority is unavailable.");
            return new(latest.ExposureQuantity == 0m ? "EXIT_FILLED_HELD" : "EXIT_PARTIAL_HELD",
                exit.Intent.Kind.ToString(), latest.ExposureQuantity) { IntentId = intentId };
        }
        catch
        {
            if (appended) recoveryState.MarkNeedsReconciliation(dealId, "exit-interrupted", "Preserve durable evidence and reconcile.");
            throw;
        }
        finally { recoveryState.Gate.Release(); }
    }
}

