using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence;

public sealed class DurableIntentStore(IDbContextFactory<TradingDbContext> contextFactory) : IDurableIntentStore
{
    public async Task<OrderIntent> PersistBeforeDispatchAsync(OrderIntent intent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        var durable = intent.TransitionTo(OrderIntentState.Durable);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        context.OrderIntents.Add(new OrderIntentRow
        {
            Id = durable.Id, BotId = durable.BotId, DealId = durable.DealId, AccountId = durable.AccountId,
            Symbol = durable.Symbol, Kind = durable.Kind.ToString(), State = durable.State.ToString(),
            RequestedAmount = durable.RequestedAmount, AmountUnit = durable.AmountUnit.ToString(),
            IdempotencyKey = durable.IdempotencyKey, Version = 1, CreatedAtUtc = durable.CreatedAtUtc
        });
        context.DomainEvents.Add(Event("OrderIntentDurable", durable.Id,
            JsonSerializer.Serialize(new { durable.Kind, durable.Symbol, durable.AmountUnit })));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return durable;
    }

    public async Task<OrderIntent?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.OrderIntents.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, cancellationToken);
        return row is null ? null : OrderIntent.Rehydrate(row.Id, row.BotId, row.DealId, row.AccountId, row.Symbol,
            Enum.Parse<OrderIntentKind>(row.Kind), row.RequestedAmount, Enum.Parse<RequestedAmountUnit>(row.AmountUnit),
            row.CreatedAtUtc, row.IdempotencyKey, Enum.Parse<OrderIntentState>(row.State));
    }

    public async Task<DurableOperationRow> PrepareOperationAsync(Guid intentId, long expectedIntentVersion,
        DurableOperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        if (request.IntentId != intentId) throw new InvalidReceiptContractException("Request intent identity does not match the target intent.");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var existing = await context.IntentOperations.SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken);
        if (existing is not null)
        {
            if (SameOperation(existing, request)) return existing;
            throw new DurableOperationConflictException("Intent already has a different durable operation.");
        }
        if (await context.IntentOperations.AnyAsync(x => x.OperationId == request.OperationId, cancellationToken))
            throw new DurableOperationConflictException("Operation ID is already bound to another intent.");
        var intent = await context.OrderIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == intentId, cancellationToken)
            ?? throw new KeyNotFoundException("Intent does not exist.");
        if (intent.State != OrderIntentState.Durable.ToString()) throw new DurableOperationConflictException("Only a durable, undispatched intent can be prepared.");
        if (intent.Version != expectedIntentVersion) throw new DurableIntentConcurrencyException("Intent version changed before operation preparation.");
        try
        {
            var updated = await context.OrderIntents.Where(x => x.Id == intentId && x.Version == expectedIntentVersion)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            if (updated != 1) throw new DurableIntentConcurrencyException("Intent compare-and-swap was lost.");
            var operation = new DurableOperationRow
            {
                IntentId = intentId, OperationId = request.OperationId, ContractVersion = request.ContractVersion,
                RequestDigest = request.RequestDigest, AccountScope = request.AccountScope, ExecutionScope = request.ExecutionScope,
                RequestPayloadJson = request.CanonicalJson(), State = "Prepared", IntentVersion = expectedIntentVersion + 1,
                PreparedAtUtc = DateTimeOffset.UtcNow
            };
            context.IntentOperations.Add(operation);
            context.DomainEvents.Add(Event("OrderIntentOperationPrepared", intentId,
                JsonSerializer.Serialize(new { operation.OperationId, operation.RequestDigest, operation.ContractVersion, operation.IntentVersion })));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return operation;
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            throw new DurableIntentConcurrencyException("SQLite write race prevented this operation preparation; retry only after reconciliation.", ex);
        }
    }

    public async Task<long> MarkOperationUnknownAsync(Guid intentId, long expectedIntentVersion, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var operation = await context.IntentOperations.SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken)
            ?? throw new KeyNotFoundException("Durable operation does not exist.");
        var intent = await context.OrderIntents.AsNoTracking().SingleAsync(x => x.Id == intentId, cancellationToken);
        if (operation.State == "Unknown") return intent.Version;
        if (operation.State != "Prepared") throw new DurableOperationConflictException("Only a prepared operation can become UNKNOWN.");
        if (intent.Version != expectedIntentVersion) throw new DurableIntentConcurrencyException("Intent version changed before UNKNOWN was recorded.");
        try
        {
            var updated = await context.OrderIntents.Where(x => x.Id == intentId && x.Version == expectedIntentVersion)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            if (updated != 1) throw new DurableIntentConcurrencyException("Intent compare-and-swap was lost.");
            operation.State = "Unknown";
            operation.IntentVersion = expectedIntentVersion + 1;
            context.DomainEvents.Add(Event("OrderIntentOperationUnknown", intentId,
                JsonSerializer.Serialize(new { operation.OperationId, operation.RequestDigest, IntentVersion = expectedIntentVersion + 1 })));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return expectedIntentVersion + 1;
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            throw new DurableIntentConcurrencyException("SQLite write race prevented UNKNOWN persistence.", ex);
        }
    }

    public async Task<DurableReceiptBinding> BindReceiptAsync(Guid intentId, long expectedIntentVersion,
        ReservationReceiptV1 receipt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        receipt.Validate();
        if (receipt.IntentId != intentId) throw new InvalidReceiptContractException("Receipt intent identity does not match the target intent.");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var prior = await context.IntentReceiptBindings.AsNoTracking().SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken);
        if (prior is not null)
        {
            if (prior.OperationId == receipt.OperationId && prior.ReceiptDigest == receipt.ReceiptDigest)
                return ToBinding(prior, true);
            throw new DurableOperationConflictException("A different receipt is already bound to this intent.");
        }
        var operation = await context.IntentOperations.SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken)
            ?? throw new DurableOperationConflictException("Receipt cannot be bound before its durable operation request.");
        var intent = await context.OrderIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == intentId, cancellationToken)
            ?? throw new KeyNotFoundException("Intent does not exist.");
        if (receipt.OperationId != operation.OperationId || receipt.ContractVersion != operation.ContractVersion ||
            receipt.RequestDigest != operation.RequestDigest || receipt.AccountScope != operation.AccountScope || receipt.ExecutionScope != operation.ExecutionScope)
            throw new InvalidReceiptContractException("Receipt operation, version, account scope, or execution scope does not match the persisted request.");
        if (operation.State is not ("Prepared" or "Unknown")) throw new DurableOperationConflictException("Operation is not eligible for receipt binding.");
        if (intent.State != OrderIntentState.Durable.ToString()) throw new DurableOperationConflictException("Intent is not in its durable pre-dispatch state.");
        if (intent.Version != expectedIntentVersion) throw new DurableIntentConcurrencyException("Intent version changed before receipt binding.");
        try
        {
            var updated = await context.OrderIntents.Where(x => x.Id == intentId && x.Version == expectedIntentVersion)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            if (updated != 1) throw new DurableIntentConcurrencyException("Intent compare-and-swap was lost.");
            var recoveryState = operation.State == "Unknown" ? "Recovered" : receipt.RecoveryState;
            var binding = new IntentReceiptBindingRow
            {
                IntentId = intentId, OperationId = receipt.OperationId, ContractVersion = receipt.ContractVersion,
                ReceiptId = receipt.ReceiptId, RequestDigest = operation.RequestDigest, ReceiptDigest = receipt.ReceiptDigest,
                AccountScope = receipt.AccountScope, ExecutionScope = receipt.ExecutionScope,
                BoundIntentVersion = expectedIntentVersion + 1, RecoveryState = recoveryState,
                BindingState = "Validated", EvidenceReferencesJson = receipt.EvidenceReferencesJson(),
                ReceiptPayloadJson = receipt.CanonicalJson(), BoundAtUtc = DateTimeOffset.UtcNow
            };
            operation.State = "Reconciled";
            operation.IntentVersion = expectedIntentVersion + 1;
            context.IntentReceiptBindings.Add(binding);
            context.DomainEvents.Add(Event("OrderIntentReceiptBound", intentId,
                JsonSerializer.Serialize(new { binding.OperationId, binding.RequestDigest, binding.ReceiptId, binding.ReceiptDigest, binding.BoundIntentVersion, binding.RecoveryState })));
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ToBinding(binding, false);
        }
        catch (SqliteException ex) when (IsBusy(ex))
        {
            throw new DurableIntentConcurrencyException("SQLite write race prevented receipt binding; prior state was rolled back.", ex);
        }
    }

    public async Task<DurableOperationRow?> FindOperationAsync(Guid intentId, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IntentOperations.AsNoTracking().SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken);
    }

    public async Task<DurableReceiptBinding?> FindReceiptBindingAsync(Guid intentId, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.IntentReceiptBindings.AsNoTracking().SingleOrDefaultAsync(x => x.IntentId == intentId, cancellationToken);
        return row is null ? null : ToBinding(row, false);
    }

    private static bool SameOperation(DurableOperationRow row, DurableOperationRequest request) =>
        row.OperationId == request.OperationId && row.RequestDigest == request.RequestDigest &&
        row.ContractVersion == request.ContractVersion && row.RequestPayloadJson == request.CanonicalJson();

    private static DomainEventRow Event(string type, Guid intentId, string payload) => new()
    {
        EventId = Guid.NewGuid(), EventType = type, AggregateType = "OrderIntent", AggregateId = intentId,
        PayloadJson = payload, OccurredAtUtc = DateTimeOffset.UtcNow
    };

    private static DurableReceiptBinding ToBinding(IntentReceiptBindingRow row, bool replay) => new(
        row.IntentId, row.OperationId, row.ContractVersion, row.ReceiptId, row.RequestDigest, row.ReceiptDigest,
        row.AccountScope, row.ExecutionScope, row.BoundIntentVersion, row.RecoveryState, row.BindingState,
        row.EvidenceReferencesJson, row.ReceiptPayloadJson, row.BoundAtUtc, replay);

    private static bool IsBusy(SqliteException ex) => ex.SqliteErrorCode is 5 or 6;
}
