using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence.Tests;

public sealed class OfflineBcdWorkflowTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-bcd-{Guid.NewGuid():N}");
    private string BPath => Path.Combine(root, "b.sqlite");
    private string CPath => Path.Combine(root, "c.sqlite");

    [Fact]
    public async Task Synthetic_D_to_C_to_B_flow_prepares_before_C_and_persists_normalized_binding()
    {
        var (factory, intent) = await NewBIntentAsync("flow-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var cStore = await NewCStoreAsync();
        var store = new RecordingDurableIntentStore(new DurableIntentStore(factory), cStore);
        var workflow = new OfflineBcdWorkflowService(store, cStore, new IntentReceiptRecoveryService(store, cStore), true);

        var receipt = await workflow.ReserveAndBindAsync(intent.Id, 1, request, outputJson, input);
        await using var b = await factory.CreateDbContextAsync();
        var operation = await store.FindOperationAsync(intent.Id);
        var binding = await store.FindReceiptBindingAsync(intent.Id);

        Assert.Equal((1, 0, 0), store.CSnapshotWhenPrepared);
        Assert.Equal((2, 1, 1), await cStore.GetSnapshotAsync());
        Assert.NotNull(operation);
        Assert.Equal("Reconciled", operation!.State);
        Assert.NotNull(binding);
        Assert.Equal(receipt.ReceiptId.ToString("D"), binding!.ReceiptId);
        Assert.Equal("Committed", binding.RecoveryState);
        Assert.Equal(OrderIntentState.Durable.ToString(), (await b.OrderIntents.SingleAsync(x => x.Id == intent.Id)).State);
        Assert.Equal("receipt-bound", workflow.Snapshot().LastOutcome);
    }

    [Fact]
    public async Task Retry_after_uncertain_bind_uses_lookup_only_and_keeps_single_C_hold()
    {
        var (factory, intent) = await NewBIntentAsync("retry-unknown-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var cStore = await NewCStoreAsync();
        var store = new RecordingDurableIntentStore(new DurableIntentStore(factory), cStore, failFirstBind: true);
        var workflow = new OfflineBcdWorkflowService(store, cStore, new IntentReceiptRecoveryService(store, cStore), true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workflow.ReserveAndBindAsync(intent.Id, 1, request, outputJson, input));
        Assert.Equal((2, 1, 1), await cStore.GetSnapshotAsync());
        Assert.Equal("Unknown", (await store.FindOperationAsync(intent.Id))!.State);

        var recovered = await workflow.ReserveAndBindAsync(intent.Id, 999, request, outputJson, input);

        Assert.Equal(request.OperationId, recovered.OperationId);
        Assert.Equal((2, 1, 1), await cStore.GetSnapshotAsync());
        Assert.Equal("Reconciled", (await store.FindOperationAsync(intent.Id))!.State);
        Assert.Equal("Recovered", (await store.FindReceiptBindingAsync(intent.Id))!.RecoveryState);
        Assert.Equal("receipt-recovered", workflow.Snapshot().LastOutcome);
    }

    [Fact]
    public async Task Unknown_operation_without_C_receipt_is_retained_without_creating_a_reservation()
    {
        var (factory, intent) = await NewBIntentAsync("unknown-no-receipt-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var cStore = await NewCStoreAsync();
        var durableStore = new DurableIntentStore(factory);
        var operationRequest = CreateOperationRequest(intent.Id, request, outputJson, input);
        var prepared = await durableStore.PrepareOperationAsync(intent.Id, 1, operationRequest);
        await durableStore.MarkOperationUnknownAsync(intent.Id, prepared.IntentVersion);
        var workflow = new OfflineBcdWorkflowService(durableStore, cStore,
            new IntentReceiptRecoveryService(durableStore, cStore), true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workflow.ReserveAndBindAsync(intent.Id, 3, request, outputJson, input));

        Assert.Equal((1, 0, 0), await cStore.GetSnapshotAsync());
        Assert.Equal("Unknown", (await durableStore.FindOperationAsync(intent.Id))!.State);
        Assert.Null(await durableStore.FindReceiptBindingAsync(intent.Id));
    }

    [Fact]
    public async Task Unknown_operation_with_missing_C_database_recovers_read_only_without_creating_file()
    {
        var (factory, intent) = await NewBIntentAsync("unknown-missing-c-db-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var cStore = new SqliteSyntheticCReservationStore(CPath);
        var durableStore = new DurableIntentStore(factory);
        var operationRequest = CreateOperationRequest(intent.Id, request, outputJson, input);
        var prepared = await durableStore.PrepareOperationAsync(intent.Id, 1, operationRequest);
        await durableStore.MarkOperationUnknownAsync(intent.Id, prepared.IntentVersion);
        var workflow = new OfflineBcdWorkflowService(durableStore, cStore,
            new IntentReceiptRecoveryService(durableStore, cStore), true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workflow.ReserveAndBindAsync(intent.Id, 3, request, outputJson, input));

        Assert.False(File.Exists(CPath));
        Assert.Equal("Unknown", (await durableStore.FindOperationAsync(intent.Id))!.State);
        Assert.Null(await durableStore.FindReceiptBindingAsync(intent.Id));
    }

    [Fact]
    public async Task Changed_operation_payload_conflicts_before_any_C_change()
    {
        var (factory, intent) = await NewBIntentAsync("conflict-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var cStore = await NewCStoreAsync();
        var store = new DurableIntentStore(factory);
        var workflow = new OfflineBcdWorkflowService(store, cStore, new IntentReceiptRecoveryService(store, cStore), true);
        await workflow.ReserveAndBindAsync(intent.Id, 1, request, outputJson, input);

        var changed = request with { SnapshotId = "snapshot-changed" };
        await Assert.ThrowsAsync<DurableOperationConflictException>(() =>
            workflow.ReserveAndBindAsync(intent.Id, 1, changed, outputJson, input));

        Assert.Equal((2, 1, 1), await cStore.GetSnapshotAsync());
    }

    [Fact]
    public async Task Legacy_C_only_receipt_is_not_retroactively_bound_to_a_W5_operation()
    {
        var (factory, intent) = await NewBIntentAsync("legacy-c-only-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var durableRequest = CreateOperationRequest(intent.Id, request, outputJson, input);
        var legacyReceipt = BcReservationReceiptCodec.Create(request, Guid.NewGuid(), Guid.NewGuid(), 2);
        Directory.CreateDirectory(root);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                         new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = CPath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE c_capacity (id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL, reserved_count INTEGER NOT NULL);
                INSERT INTO c_capacity(id,version,reserved_count) VALUES(1,2,1);
                CREATE TABLE c_reservations (
                    operation_id TEXT PRIMARY KEY, request_digest TEXT NOT NULL, receipt_json TEXT NOT NULL,
                    reservation_id TEXT NOT NULL UNIQUE, receipt_id TEXT NOT NULL UNIQUE,
                    capacity_version_after INTEGER NOT NULL, status TEXT NOT NULL CHECK(status='HELD'));
                INSERT INTO c_reservations(operation_id,request_digest,receipt_json,reservation_id,receipt_id,capacity_version_after,status)
                VALUES($operation,$digest,$receipt,$reservation,$receiptId,2,'HELD');
                """;
            command.Parameters.AddWithValue("$operation", request.OperationId.ToString("D"));
            command.Parameters.AddWithValue("$digest", legacyReceipt.RequestDigest);
            command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(legacyReceipt));
            command.Parameters.AddWithValue("$reservation", legacyReceipt.ReservationId.ToString("D"));
            command.Parameters.AddWithValue("$receiptId", legacyReceipt.ReceiptId.ToString("D"));
            await command.ExecuteNonQueryAsync();
        }

        var cStore = new SqliteSyntheticCReservationStore(CPath);
        await cStore.InitializeAsync();

        Assert.Null(await cStore.LoadReceiptAsync(request.OperationId, durableRequest.RequestDigest));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cStore.ReserveOrRecoverAsync(request, durableRequest));
        Assert.Equal((2, 1, 1), await cStore.GetSnapshotAsync());
    }

    [Fact]
    public async Task Invalid_D_payload_and_disabled_workflow_make_no_reservation_or_operation()
    {
        var (factory, intent) = await NewBIntentAsync("disabled-1");
        var request = MakeRequest(intent, Guid.NewGuid(), "100", "1", 1, out var outputJson, out var input);
        var cStore = await NewCStoreAsync();
        var store = new DurableIntentStore(factory);
        var disabled = new OfflineBcdWorkflowService(store, cStore, new IntentReceiptRecoveryService(store, cStore), false);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            disabled.ReserveAndBindAsync(intent.Id, 1, request, outputJson, input));
        var enabled = new OfflineBcdWorkflowService(store, cStore, new IntentReceiptRecoveryService(store, cStore), true);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            enabled.ReserveAndBindAsync(intent.Id, 1, request,
                outputJson.Replace("ExactResult", "Approximate", StringComparison.Ordinal), input));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            enabled.ReserveAndBindAsync(intent.Id, 1, request with { SnapshotDigest = "invalid" }, outputJson, input));

        Assert.Equal((1, 0, 0), await cStore.GetSnapshotAsync());
        Assert.Null(await store.FindOperationAsync(intent.Id));
    }

    private async Task<(IDbContextFactory<TradingDbContext> Factory, OrderIntent Intent)> NewBIntentAsync(string key)
    {
        Directory.CreateDirectory(root);
        var factory = NewFactory(BPath);
        await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
        var intent = await new DurableIntentStore(factory).PersistBeforeDispatchAsync(OrderIntent.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BTCUSDT", OrderIntentKind.Entry, 100m,
            RequestedAmountUnit.QuoteNotional, DateTimeOffset.UtcNow, key));
        return (factory, intent);
    }

    private async Task<SqliteSyntheticCReservationStore> NewCStoreAsync()
    {
        var store = new SqliteSyntheticCReservationStore(CPath);
        await store.InitializeAsync();
        return store;
    }

    private static IDbContextFactory<TradingDbContext> NewFactory(string path) => new TestFactory(
        new DbContextOptionsBuilder<TradingDbContext>().UseSqlite(LocalDatabaseOptions.CreateConnectionString(path)).Options);

    private static BcReservationReceiptRequestV1 MakeRequest(OrderIntent intent, Guid operationId, string numerator,
        string denominator, int capacityVersion, out string outputJson, out string canonicalInput)
    {
        canonicalInput = $"synthetic-d-input|{intent.Id:D}|{numerator}/{denominator}";
        var inputDigest = OfflineDResultAdapter.ComputeInputDigest(canonicalInput);
        outputJson = JsonSerializer.Serialize(new DResultEnvelopeV1(1, "ExactResult", inputDigest, numerator, denominator, true));
        var decisionDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(outputJson))).ToLowerInvariant();
        return new BcReservationReceiptRequestV1(new BcReservationReceiptScopeV1(intent.AccountId,
            "SYNTHETIC", intent.DealId, 1, 1, intent.Id, intent.IdempotencyKey), operationId,
            numerator, denominator, capacityVersion, "snapshot-1", new string('a', 64), 1, 1, decisionDigest);
    }

    private static DurableOperationRequest CreateOperationRequest(Guid intentId, BcReservationReceiptRequestV1 request,
        string dResultJson, string canonicalDInput)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["c_request_digest"] = BcReservationReceiptCodec.ComputeRequestDigest(request),
            ["d_input_digest"] = OfflineDResultAdapter.ComputeInputDigest(canonicalDInput),
            ["d_result_json"] = dResultJson,
            ["canonical_d_input"] = canonicalDInput
        };
        return DurableOperationRequest.Create(intentId, request.OperationId, 1,
            request.Scope.AccountId.ToString("D"),
            $"SYNTHETIC:{request.Scope.Environment}:{request.Scope.DealId:D}:{request.Scope.DealGeneration}:{request.Scope.StrategyRevision}",
            fields);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class RecordingDurableIntentStore(IDurableIntentStore inner, SqliteSyntheticCReservationStore cStore,
        bool failFirstBind = false) : IDurableIntentStore
    {
        private bool shouldFailFirstBind = failFirstBind;
        public (int Version, int ReservedCount, int Holds)? CSnapshotWhenPrepared { get; private set; }
        public Task<OrderIntent> PersistBeforeDispatchAsync(OrderIntent intent, CancellationToken cancellationToken = default) =>
            inner.PersistBeforeDispatchAsync(intent, cancellationToken);
        public Task<OrderIntent?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.FindByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
        public async Task<DurableOperationRow> PrepareOperationAsync(Guid intentId, long expectedIntentVersion,
            DurableOperationRequest request, CancellationToken cancellationToken = default)
        {
            CSnapshotWhenPrepared ??= await cStore.GetSnapshotAsync(cancellationToken);
            return await inner.PrepareOperationAsync(intentId, expectedIntentVersion, request, cancellationToken);
        }
        public Task<long> MarkOperationUnknownAsync(Guid intentId, long expectedIntentVersion, CancellationToken cancellationToken = default) =>
            inner.MarkOperationUnknownAsync(intentId, expectedIntentVersion, cancellationToken);
        public Task<DurableReceiptBinding> BindReceiptAsync(Guid intentId, long expectedIntentVersion,
            ReservationReceiptV1 receipt, CancellationToken cancellationToken = default)
        {
            if (shouldFailFirstBind)
            {
                shouldFailFirstBind = false;
                throw new DurableIntentConcurrencyException("Synthetic lost B bind response.");
            }
            return inner.BindReceiptAsync(intentId, expectedIntentVersion, receipt, cancellationToken);
        }
        public Task<DurableOperationRow?> FindOperationAsync(Guid intentId, CancellationToken cancellationToken = default) =>
            inner.FindOperationAsync(intentId, cancellationToken);
        public Task<DurableReceiptBinding?> FindReceiptBindingAsync(Guid intentId, CancellationToken cancellationToken = default) =>
            inner.FindReceiptBindingAsync(intentId, cancellationToken);
    }

    private sealed class TestFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}
