using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence;

public enum CoordinatorProjectionStatus { Projected, Replayed, UnknownRetained, Incomplete, Conflict }
public enum CoordinatorProjectionBoundary { SourceRead, BeforeProjectionCommit, ProjectionCommitted }
public sealed record CoordinatorProjectionResult(CoordinatorProjectionStatus Status, Guid IntentId,
    long? JournalVersion, string? IdentityDigest, string Detail);

/// <summary>
/// Reconciles a coordinator journal intent into W5 without dispatch. The journal owns the
/// source identity and coordinator state; W5 owns its own row, operation and receipt. There
/// is no cross-database transaction. Re-entry only looks up/reconciles; it never resends.
/// A result from this class is not authority to dispatch or release a reservation.
/// </summary>
public sealed class CoordinatorIntentProjection(SqliteDcaIntentJournal journal,
    IDbContextFactory<TradingDbContext> contextFactory)
{
    private const string ProjectionEvent = "CoordinatorIntentProjectedV2";
    private const string UnknownEvent = "CoordinatorIntentUnknownObservedV2";

    public async Task<CoordinatorProjectionResult> ReconcileAsync(string scopeKey, Guid intentId,
        Func<CoordinatorProjectionBoundary, Task>? fault = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || intentId == Guid.Empty)
            throw new ArgumentException("Scope and intent identity are required.");
        var snapshot = journal.FindExistingRecovery(scopeKey);
        var source = snapshot?.Intents.SingleOrDefault(x => x.Intent.Id == intentId);
        if (snapshot is null || source is null || snapshot.Quarantined || !source.Scope.IsValid ||
            source.Scope.Key != scopeKey || source.Intent.BotId != source.Scope.BotId ||
            source.Intent.DealId != source.Scope.DealId || source.Intent.AccountId != source.Scope.AccountId ||
            source.Intent.Symbol != source.Scope.Symbol || source.Intent.State != OrderIntentState.Durable || source.CreationEventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(source.CommandFingerprint) || source.AggregateVersion <= 0 ||
            source.AggregateVersion > snapshot.Version)
            return new(CoordinatorProjectionStatus.Incomplete, intentId, snapshot?.Version, null, "Missing, incomplete, quarantined or invalid coordinator evidence.");
        if (source.State is not (DcaCoordinatedOrderState.Durable or DcaCoordinatedOrderState.Unknown))
            return new(CoordinatorProjectionStatus.Incomplete, intentId, snapshot.Version, null, "Coordinator state requires separate observation reconciliation.");
        var bindingSource = source.DispatchBinding;
        var risk = bindingSource?.RiskV2;
        if (source.Intent.Kind is OrderIntentKind.Entry or OrderIntentKind.Averaging &&
            (bindingSource is null || bindingSource.Scope.Key != scopeKey ||
             bindingSource.Amount != source.Intent.RequestedAmount || bindingSource.AmountUnit != source.Intent.AmountUnit ||
             bindingSource.Risk is not null || bindingSource.RequiredRiskNotional is not null || risk is null ||
             source.Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
             !risk.IsValid(source.Scope, risk.ObservedAtUtc, TimeSpan.Zero) ||
             !risk.MapsBaseQuantityExactly(source.Intent.RequestedAmount)))
            return new(CoordinatorProjectionStatus.Incomplete, intentId, snapshot.Version, null, "V2 risk evidence is absent or invalid; projection is blocked.");
        var intent = source.Intent;
        var projectedAmount = intent.RequestedAmount;
        var projectedUnit = intent.AmountUnit;
        if (intent.Kind is OrderIntentKind.Entry or OrderIntentKind.Averaging)
        {
            var quoteValue = risk!.Values.Single(x => x.Dimension == DcaRiskDimension.PlannedQuoteNotional).ExactAmount;
            if (!decimal.TryParse(quoteValue, System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out projectedAmount) || projectedAmount <= 0 ||
                projectedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture) != quoteValue)
                return new(CoordinatorProjectionStatus.Incomplete, intentId, snapshot.Version, null, "Projected quote notional is not exactly representable in the W5 decimal contract.");
            projectedUnit = RequestedAmountUnit.QuoteNotional;
        }
        var riskPayload = risk is null ? null : JsonSerializer.Serialize(risk);
        if (fault is not null) await fault(CoordinatorProjectionBoundary.SourceRead);
        var payload = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2, ScopeKey = scopeKey, intent.Id, intent.BotId, intent.DealId, intent.AccountId,
            intent.Symbol, Kind = intent.Kind.ToString(), SourceRequestedAmount = intent.RequestedAmount,
            SourceAmountUnit = intent.AmountUnit.ToString(), ProjectedRequestedAmount = projectedAmount,
            ProjectedAmountUnit = projectedUnit.ToString(), intent.CreatedAtUtc, intent.IdempotencyKey,
            source.Sequence, source.CreationEventId, source.CommandFingerprint, RiskPayloadJson = riskPayload
        });
        var digest = FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(payload));
        var marker = JsonSerializer.Serialize(new { SchemaVersion = 2, ScopeKey = scopeKey, Digest = digest,
            JournalVersion = snapshot.Version, SourceVersion = source.AggregateVersion,
            RiskDigest = risk?.Digest, RiskPayloadJson = riskPayload });
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var row = await db.OrderIntents.SingleOrDefaultAsync(x => x.Id == intentId, cancellationToken);
        var prior = await db.DomainEvents.AsNoTracking().Where(x => x.AggregateId == intentId && x.EventType == ProjectionEvent)
            .ToListAsync(cancellationToken);
        var unknown = await db.DomainEvents.AsNoTracking().AnyAsync(x => x.AggregateId == intentId && x.EventType == UnknownEvent, cancellationToken);
        if (prior.Count > 1 || (row is null) != (prior.Count == 0))
            return new(CoordinatorProjectionStatus.Conflict, intentId, snapshot.Version, digest, "Partial or duplicate projection marker.");
        var replay = row is not null;
        if (row is not null)
        {
            using var document = JsonDocument.Parse(prior[0].PayloadJson);
            var root = document.RootElement;
            if (root.GetProperty("SchemaVersion").GetInt32() != 2 || root.GetProperty("Digest").GetString() != digest || root.GetProperty("ScopeKey").GetString() != scopeKey ||
                root.GetProperty("RiskDigest").GetString() != risk?.Digest || root.GetProperty("RiskPayloadJson").GetString() != riskPayload ||
                root.GetProperty("JournalVersion").GetInt64() > snapshot.Version ||
                root.GetProperty("SourceVersion").GetInt64() > source.AggregateVersion ||
                row.BotId != intent.BotId || row.DealId != intent.DealId || row.AccountId != intent.AccountId ||
                row.Symbol != intent.Symbol || row.Kind != intent.Kind.ToString() || row.RequestedAmount != projectedAmount ||
                row.AmountUnit != projectedUnit.ToString() || row.IdempotencyKey != intent.IdempotencyKey ||
                row.CreatedAtUtc != intent.CreatedAtUtc || row.State != "Durable" || (unknown && source.State != DcaCoordinatedOrderState.Unknown))
                return new(CoordinatorProjectionStatus.Conflict, intentId, snapshot.Version, digest, "Source identity, revision or W5 projection conflicts.");
        }
        else
        {
            if (await db.OrderIntents.AnyAsync(x => x.IdempotencyKey == intent.IdempotencyKey, cancellationToken))
                return new(CoordinatorProjectionStatus.Conflict, intentId, snapshot.Version, digest, "Idempotency key belongs to another W5 intent.");
            row = new OrderIntentRow { Id = intent.Id, BotId = intent.BotId, DealId = intent.DealId,
                AccountId = intent.AccountId, Symbol = intent.Symbol, Kind = intent.Kind.ToString(), State = "Durable",
                RequestedAmount = projectedAmount, AmountUnit = projectedUnit.ToString(),
                IdempotencyKey = intent.IdempotencyKey, Version = 1, CreatedAtUtc = intent.CreatedAtUtc };
            db.OrderIntents.Add(row);
            db.DomainEvents.Add(Event(ProjectionEvent, intentId, marker));
        }
        var operation = await db.IntentOperations.SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken);
        var binding = await db.IntentReceiptBindings.AsNoTracking().SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken);
        if (operation is null && binding is not null || operation is not null &&
            (!OperationIsConsistent(operation, intentId, row.Version) ||
             (operation.State == "Reconciled") != (binding is not null) ||
             binding is not null && (binding.OperationId != operation.OperationId || binding.RequestDigest != operation.RequestDigest)))
            return new(CoordinatorProjectionStatus.Conflict, intentId, snapshot.Version, digest, "W5 operation or receipt is inconsistent.");
        if (source.State == DcaCoordinatedOrderState.Unknown)
        {
            if (operation is not null && operation.State == "Prepared")
            {
                if (operation.IntentVersion != row.Version)
                    return new(CoordinatorProjectionStatus.Conflict, intentId, snapshot.Version, digest, "W5 operation revision mismatch.");
                row.Version++;
                operation.IntentVersion = row.Version;
                operation.State = "Unknown";
            }
            if (!unknown) db.DomainEvents.Add(Event(UnknownEvent, intentId, marker));
        }
        if (fault is not null) await fault(CoordinatorProjectionBoundary.BeforeProjectionCommit);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        if (fault is not null) await fault(CoordinatorProjectionBoundary.ProjectionCommitted);
        var verify = journal.FindExistingRecovery(scopeKey);
        if (verify is null || verify.Version != snapshot.Version)
            return new(CoordinatorProjectionStatus.Incomplete, intentId, snapshot.Version, digest, "Coordinator changed during reconciliation; lookup again before further processing.");
        if (source.State == DcaCoordinatedOrderState.Unknown)
            return new(CoordinatorProjectionStatus.UnknownRetained, intentId, snapshot.Version, digest,
                operation is null ? "UNKNOWN retained; W5 operation is absent." : "UNKNOWN retained; no dispatch was attempted.");
        return new(replay ? CoordinatorProjectionStatus.Replayed : CoordinatorProjectionStatus.Projected,
            intentId, snapshot.Version, digest, "Intent identity projected; no dispatch authority is conferred.");
    }

    private static DomainEventRow Event(string type, Guid intentId, string payload) => new()
    {
        EventId = Guid.NewGuid(), EventType = type, AggregateType = "OrderIntent", AggregateId = intentId,
        PayloadJson = payload, OccurredAtUtc = DateTimeOffset.UtcNow
    };

    private static bool OperationIsConsistent(DurableOperationRow operation, Guid intentId, long intentVersion)
    {
        if (operation.IntentId != intentId || operation.OperationId == Guid.Empty || operation.ContractVersion != 1 ||
            operation.IntentVersion != intentVersion || operation.RequestDigest != DurableOperationRequest.Digest(operation.RequestPayloadJson) ||
            operation.State is not ("Prepared" or "Unknown" or "Reconciled")) return false;
        try
        {
            using var json = JsonDocument.Parse(operation.RequestPayloadJson);
            var root = json.RootElement;
            return root.GetProperty("ContractVersion").GetInt32() == operation.ContractVersion &&
                root.GetProperty("IntentId").GetString() == intentId.ToString("N") &&
                root.GetProperty("OperationId").GetString() == operation.OperationId.ToString("N") &&
                root.GetProperty("AccountScope").GetString() == operation.AccountScope &&
                root.GetProperty("ExecutionScope").GetString() == operation.ExecutionScope;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { return false; }
    }
}
