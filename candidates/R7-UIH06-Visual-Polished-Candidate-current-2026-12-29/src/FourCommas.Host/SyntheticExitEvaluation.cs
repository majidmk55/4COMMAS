using FourCommas.Domain.Trading;
using Microsoft.EntityFrameworkCore;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FourCommas.Host;

public sealed record SyntheticExitEvaluationView(string State, string? Role, decimal? RemainingQuantity)
{
    public Guid? IntentId { get; init; }
}

public sealed partial class SyntheticExecutionService
{
    private bool TryGetExitTime(DealRow deal, decimal? takeProfit, decimal? stopLoss,
        TimeSpan maxAge, out DateTimeOffset now)
    {
        now = default;
        if (exitPolicy is null || exitClock is null || exitPolicy.DealId != deal.Id ||
            exitPolicy.StrategyRevision != deal.ConfigurationVersion ||
            exitPolicy.TakeProfit != takeProfit || exitPolicy.StopLoss != stopLoss ||
            exitPolicy.MaxAge != maxAge || maxAge <= TimeSpan.Zero) return false;
        now = exitClock.GetUtcNow();
        return true;
    }
    // Evaluation is read-only until an approved binding to the existing held position is available.
    public async Task<SyntheticExitEvaluationView> EvaluateSyntheticExitAsync(Guid dealId,
        decimal? bid, decimal? ask, DateTimeOffset? observedAtUtc, long sequence, long previousSequence,
        DateTimeOffset nowUtc, TimeSpan maxAge, decimal? takeProfit, decimal? stopLoss,
        CancellationToken cancellationToken = default)
    {
        await recoveryState.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!accountBoundary.IsConfigured || accountBoundary.Environment != "SYNTHETIC" ||
                !recoveryState.Snapshot.MutationsAllowed)
                return new("RECOVERY_HELD", null, null);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dealId &&
                x.AccountId == accountBoundary.AccountId && x.Environment == "SYNTHETIC", cancellationToken);
            if (deal is null || deal.State != "SyntheticOpen") return new("DEAL_UNAVAILABLE", null, null);
            if (!TryGetExitTime(deal, takeProfit, stopLoss, maxAge, out nowUtc))
                return new("POLICY_HELD", null, null);
            var scope = CreateScope(deal);
            var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key);
            if (snapshot is not { Complete: true, ExposureKnown: true, Quarantined: false } ||
                snapshot.Intents.Any(x => x.Scope != scope || x.State != DcaCoordinatedOrderState.Filled) ||
                snapshot.Intents.Any(x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss) ||
                snapshot.ExposureQuantity <= 0m)
                return new("POSITION_HELD", null, null);
            var decision = SyntheticLongExitTrigger.Evaluate(bid, ask, observedAtUtc, sequence,
                previousSequence, nowUtc, maxAge, takeProfit, stopLoss);
            return decision.Status switch
            {
                SyntheticExitTriggerStatus.TakeProfit => new("EXIT_BINDING_REQUIRED", "TakeProfit", snapshot.ExposureQuantity),
                SyntheticExitTriggerStatus.StopLoss => new("EXIT_BINDING_REQUIRED", "StopLoss", snapshot.ExposureQuantity),
                SyntheticExitTriggerStatus.None => new("NO_TRIGGER", null, snapshot.ExposureQuantity),
                _ => new("QUOTE_OR_LEVEL_HELD", null, null)
            };
        }
        finally { recoveryState.Gate.Release(); }
    }

    public async Task<SyntheticExitEvaluationView> ExecuteSyntheticExitAsync(Guid dealId,
        decimal? bid, decimal? ask, DateTimeOffset? observedAtUtc, long sequence, long previousSequence,
        DateTimeOffset nowUtc, TimeSpan maxAge, decimal? takeProfit, decimal? stopLoss,
        decimal? syntheticFillQuantity = null, CancellationToken cancellationToken = default)
    {
        await recoveryState.Gate.WaitAsync(cancellationToken);
        var started = false;
        try
        {
            if (!accountBoundary.IsConfigured || accountBoundary.Environment != "SYNTHETIC")
                return new("RECOVERY_HELD", null, null);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dealId &&
                x.AccountId == accountBoundary.AccountId && x.Environment == "SYNTHETIC", cancellationToken);
            if (deal is null || deal.State != "SyntheticOpen") return new("DEAL_UNAVAILABLE", null, null);
            if (!TryGetExitTime(deal, takeProfit, stopLoss, maxAge, out nowUtc))
                return new("POLICY_HELD", null, null);
            var scope = CreateScope(deal);
            var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key);
            if (snapshot is not { Complete: true, ExposureKnown: true, Quarantined: false } ||
                snapshot.Intents.Any(x => x.Scope != scope))
                return new("POSITION_HELD", null, null);
            // An existing exit prevents a sibling or replacement. Replay is read-only.
            var prior = snapshot.Intents.Where(x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss).ToArray();
            if (prior.Length != 0)
            {
                if (prior.Length != 1) return new("EXIT_CONFLICT_HELD", null, null);
                var existing = prior[0];
                var frozen = existing.Intent.RequestedAmount;
                var retryDigest = ExitDigest(scope.Key, existing.Intent.Kind, frozen,
                    syntheticFillQuantity ?? frozen, bid, ask, observedAtUtc, sequence, maxAge, takeProfit, stopLoss);
                var evidence = existing.DispatchBinding?.Numeric.EvidenceId;
                if (evidence != $"exit-v1:{sequence}:{retryDigest}")
                    return new("EXIT_CONFLICT_HELD", existing.Intent.Kind.ToString(), snapshot.ExposureQuantity);
                return new("EXIT_REPLAY_HELD", existing.Intent.Kind.ToString(), snapshot.ExposureQuantity)
                    { IntentId = existing.Intent.Id };
            }
            if (!recoveryState.Snapshot.MutationsAllowed) return new("RECOVERY_HELD", null, null);
            if (snapshot.Intents.Any(x => x.State != DcaCoordinatedOrderState.Filled) || snapshot.ExposureQuantity <= 0m)
                return new("POSITION_HELD", null, null);
            // The durable cursor, rather than a caller-supplied previous sequence, orders observations.
            var decision = SyntheticLongExitTrigger.Evaluate(bid, ask, observedAtUtc, sequence,
                0, nowUtc, maxAge, takeProfit, stopLoss);
            if (decision.Status is SyntheticExitTriggerStatus.InvalidQuote or SyntheticExitTriggerStatus.InvalidLevels or SyntheticExitTriggerStatus.AmbiguousOrder)
                return new("QUOTE_OR_LEVEL_HELD", null, null);
            if (!await RecordExitQuoteAsync(db, scope.Key, dealId, bid, ask, observedAtUtc, sequence,
                maxAge, takeProfit, stopLoss, decision.Status.ToString(), cancellationToken))
                return new("QUOTE_OR_LEVEL_HELD", null, null);
            if (decision.Status == SyntheticExitTriggerStatus.None) return new("NO_TRIGGER", null, snapshot.ExposureQuantity);
            if (decision.Status is not (SyntheticExitTriggerStatus.TakeProfit or SyntheticExitTriggerStatus.StopLoss))
                return new("QUOTE_OR_LEVEL_HELD", null, null);
            var role = decision.Status == SyntheticExitTriggerStatus.StopLoss ? OrderIntentKind.StopLoss : OrderIntentKind.TakeProfit;
            var quantity = snapshot.ExposureQuantity;
            var fillQuantity = syntheticFillQuantity ?? quantity;
            if (fillQuantity <= 0m || fillQuantity > quantity) return new("QUANTITY_HELD", role.ToString(), quantity);
            var entry = snapshot.Intents.SingleOrDefault(x => x.Intent.Kind == OrderIntentKind.Entry);
            if (entry is null) return new("POSITION_HELD", null, null);
            var receipts = await cStore.ListCommittedReceiptsForDealAsync(accountBoundary.AccountId, dealId, cancellationToken);
            var receipt = receipts.SingleOrDefault(x => x.Scope.BIntentId == entry.Intent.Id);
            if (receipt is null || (await cStore.ReadDispositionSnapshotAsync(receipt.OperationId, cancellationToken))?.CurrentStatus != "HELD")
                return new("POSITION_HELD", null, null);
            var request = new BcReservationReceiptRequestV1(receipt.Scope, receipt.OperationId,
                receipt.AmountNumerator, receipt.AmountDenominator, receipt.CapacityVersionBefore,
                receipt.SnapshotId, receipt.SnapshotDigest, receipt.PolicyRevision,
                receipt.ConfigurationRevision, receipt.DecisionDigest);
            var digest = ExitDigest(scope.Key, role, quantity, fillQuantity, bid, ask, observedAtUtc,
                sequence, maxAge, takeProfit, stopLoss);
            var clientId = $"synthetic-exit:{scope.Key}:1";
            var sink = new RecordingSyntheticSink();
            var coordinator = new DcaOrderCoordinator(scope, coordinatorJournal, sink,
                RejectSyntheticClosureValidator.Instance, () => DateTimeOffset.UtcNow);
            var created = coordinator.CreateIntent(new DcaOrderCommand(scope, coordinator.Version,
                snapshot.Sequence + 1, DeterministicGuid($"synthetic-exit-create|{scope.Key}|1"),
                role, 0, null, quantity, RequestedAmountUnit.VerifiedBaseQuantity, clientId,
                new DcaNumericEvidence(true, true, quantity, DateTimeOffset.UtcNow, $"exit-v1:{sequence}:{digest}")));
            if (created.Decision != DcaCoordinatorDecision.Accepted || created.IntentId is null)
                return new("EXIT_CONFLICT_HELD", role.ToString(), quantity);
            started = true;
            var id = created.IntentId.Value;
            var projectedIntent = await projection.ReconcileAsync(scope.Key, id, cancellationToken: cancellationToken);
            if (projectedIntent.Status != CoordinatorProjectionStatus.Projected)
                throw new InvalidDataException("Exit W5 projection failed.");
            var projectionSource = coordinatorJournal.FindExistingRecovery(scope.Key)?.Intents
                .SingleOrDefault(x => x.Intent.Id == id)
                ?? throw new InvalidDataException("Exit creation evidence missing.");
            var claim = coordinator.ClaimDispatch(id, coordinator.Version);
            if (claim.Decision != DcaCoordinatorDecision.Accepted || !sink.Contains(id))
                throw new InvalidDataException("Synthetic exit claim is unresolved.");
            var latest = coordinatorJournal.FindExistingRecovery(scope.Key) ?? throw new InvalidDataException("Exit snapshot missing.");
            var ackId = DeterministicGuid($"synthetic-exit-ack|{id:N}");
            var ack = coordinator.ObserveAcknowledgement(scope, DcaObservationSource.LocalSynthetic,
                DateTimeOffset.UtcNow, ackId, latest.Sequence + 1, coordinator.Version, id, digest);
            if (ack.Decision != DcaCoordinatorDecision.Accepted) throw new InvalidDataException("Exit acknowledgement rejected.");
            latest = coordinatorJournal.FindExistingRecovery(scope.Key) ?? throw new InvalidDataException("Exit snapshot missing.");
            var fillId = DeterministicGuid($"synthetic-exit-fill|{id:N}");
            var at = DateTimeOffset.UtcNow;
            await SyntheticExitProjectionCommit.PrepareAsync(contextFactory, scope, id, fillId, fillQuantity,
                role == OrderIntentKind.TakeProfit ? bid!.Value : ask!.Value, cancellationToken);
            var fill = coordinator.ApplyFill(new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic,
                $"synthetic-exit-evidence:{fillId:N}", at, fillId, latest.Sequence + 1, coordinator.Version, id,
                $"synthetic-exit-fill:{fillId:N}", fillQuantity, RequestedAmountUnit.VerifiedBaseQuantity,
                role == OrderIntentKind.TakeProfit ? bid!.Value : ask!.Value, at, fillQuantity == quantity));
            if (fill.Decision != DcaCoordinatorDecision.Accepted) throw new InvalidDataException("Exit fill rejected.");
            R6SyntheticCrashInjection.Hit("after-exit-fill-persisted", dealId, id, receipt.OperationId);
            await financialIntegration.PostSyntheticExitGrossFillsAsync(coordinatorJournal, scope, id, request, cancellationToken);
            R6SyntheticCrashInjection.Hit("after-exit-b06-before-receipt", dealId, id, receipt.OperationId);
            await financialIntegration.PreflightSyntheticExitGrossFillsAsync(coordinatorJournal, scope, id, request, cancellationToken);
            if (!await SyntheticExitProjectionReadback.VerifyAsync(db, projectionSource, cancellationToken))
                throw new InvalidDataException("Exit W5 projection readback failed.");
            if (settlementService is not null)
            {
                var settled = await settlementService.SettleConfiguredAsync(scope, cancellationToken);
                if (settled is not null && settled.Disposition is not
                    (FinancialSettlementDisposition.Created or FinancialSettlementDisposition.ExactReplay))
                    throw new InvalidDataException("Synthetic settlement remains held.");
            }
            R6SyntheticCrashInjection.Hit("after-exit-receipt-before-projection", dealId, id, receipt.OperationId);
            var remaining = quantity - fillQuantity;
            // The coordinator projection owns durable intent identity. Validated
            // financial readback gates the deal projection CAS for every fill.
            await SyntheticExitProjectionCommit.ApplyAsync(contextFactory, scope, id, fillId, fillQuantity,
                role == OrderIntentKind.TakeProfit ? bid!.Value : ask!.Value, cancellationToken);
            R6SyntheticCrashInjection.Hit("after-exit-projection-persisted", dealId, id, receipt.OperationId);
            recoveryState.MarkNeedsReconciliation(dealId, "exit-reservation-held", "Independent terminal authority is unavailable.");
            return new(fillQuantity == quantity ? "EXIT_FILLED_HELD" : "EXIT_PARTIAL_HELD", role.ToString(), remaining) { IntentId = id };
        }
        catch
        {
            if (started) recoveryState.MarkNeedsReconciliation(dealId, "exit-interrupted", "Preserve durable evidence and reconcile.");
            throw;
        }
        finally { recoveryState.Gate.Release(); }
    }
    private static string ExitDigest(string scopeKey, OrderIntentKind role, decimal quantity, decimal fillQuantity,
        decimal? bid, decimal? ask, DateTimeOffset? observedAtUtc, long sequence, TimeSpan maxAge,
        decimal? takeProfit, decimal? stopLoss)
    {
        var payload = JsonSerializer.Serialize(new { scopeKey, ordinal = 1, role = role.ToString(),
            quantity, fillQuantity, bid, ask, observedAtUtc, sequence, maxAgeTicks = maxAge.Ticks, takeProfit, stopLoss });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
    private sealed record ExitQuoteCursor(long Sequence, DateTimeOffset ObservedAtUtc, string Digest,
        string PolicyDigest, string Payload);

    private static async Task<bool> RecordExitQuoteAsync(TradingDbContext db, string scopeKey, Guid dealId,
        decimal? bid, decimal? ask, DateTimeOffset? observedAtUtc, long sequence, TimeSpan maxAge,
        decimal? takeProfit, decimal? stopLoss, string decision, CancellationToken cancellationToken)
    {
        if (observedAtUtc is null || sequence <= 0) return false;
        var payload = JsonSerializer.Serialize(new { scopeKey, sequence, observedAtUtc, bid, ask,
            maxAgeTicks = maxAge.Ticks, takeProfit, stopLoss, decision });
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        var policyPayload = JsonSerializer.Serialize(new { scopeKey, maxAgeTicks = maxAge.Ticks, takeProfit, stopLoss });
        var policyDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(policyPayload))).ToLowerInvariant();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var rows = await db.DomainEvents.AsNoTracking().Where(x => x.AggregateId == dealId &&
            x.EventType == "SyntheticExitQuoteV1").OrderByDescending(x => x.Sequence).ToListAsync(cancellationToken);
        if (rows.Count > 0)
        {
            ExitQuoteCursor? last;
            try { last = JsonSerializer.Deserialize<ExitQuoteCursor>(rows[0].PayloadJson); }
            catch (JsonException) { return false; }
            if (last is null || last.PolicyDigest != policyDigest || string.IsNullOrWhiteSpace(last.Payload) ||
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(last.Payload))).ToLowerInvariant() != last.Digest)
                return false;
            try
            {
                using var stored = JsonDocument.Parse(last.Payload);
                var root = stored.RootElement;
                if (root.GetProperty("scopeKey").GetString() != scopeKey ||
                    root.GetProperty("sequence").GetInt64() != last.Sequence ||
                    root.GetProperty("observedAtUtc").GetDateTimeOffset() != last.ObservedAtUtc ||
                    root.GetProperty("maxAgeTicks").GetInt64() != maxAge.Ticks ||
                    root.GetProperty("takeProfit").Deserialize<decimal?>() != takeProfit ||
                    root.GetProperty("stopLoss").Deserialize<decimal?>() != stopLoss ||
                    string.IsNullOrWhiteSpace(root.GetProperty("decision").GetString()))
                    return false;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            { return false; }
            if (sequence == last.Sequence) return digest == last.Digest;
            if (sequence < last.Sequence || observedAtUtc < last.ObservedAtUtc) return false;
        }
        var eventId = DeterministicGuid($"synthetic-exit-quote|{scopeKey}|{sequence}");
        db.DomainEvents.Add(new DomainEventRow { EventId = eventId, EventType = "SyntheticExitQuoteV1",
            AggregateType = "SyntheticExitQuote", AggregateId = dealId, OccurredAtUtc = observedAtUtc.Value,
            PayloadJson = JsonSerializer.Serialize(new ExitQuoteCursor(sequence, observedAtUtc.Value, digest, policyDigest, payload)) });
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }
}
