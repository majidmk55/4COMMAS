using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FourCommas.Persistence.Tests;

public sealed class DurableIntentReceiptBindingTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-w5-{Guid.NewGuid():N}");
    private readonly string databasePath;

    public DurableIntentReceiptBindingTests()
    {
        Directory.CreateDirectory(root);
        databasePath = Path.Combine(root, "journal.db");
    }

    [Fact]
    public async Task Legacy_database_upgrade_preserves_intents_events_unbound_and_backup_restores()
    {
        var factory = CreateFactory(databasePath);
        Guid intentId;
        Guid eventId;
        var botId = Guid.NewGuid(); var dealId = Guid.NewGuid(); var accountId = Guid.NewGuid();
        const string idempotencyKey = "legacy-key";
        var created = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.GetService<IMigrator>().MigrateAsync("20261118174719_InitialLocalSchema");
            intentId = Guid.NewGuid();
            eventId = Guid.NewGuid();
            await using var connection = (SqliteConnection)context.Database.GetDbConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO order_intents (Id, BotId, DealId, AccountId, Symbol, Kind, State, RequestedAmount, AmountUnit, IdempotencyKey, CreatedAtUtc) VALUES ($id, $bot, $deal, $account, 'BTCUSDT', 'Entry', 'Durable', '100', 'QuoteNotional', 'legacy-key', $created); INSERT INTO domain_events (EventId, EventType, AggregateType, AggregateId, PayloadJson, OccurredAtUtc) VALUES ($event, 'OrderIntentDurable', 'OrderIntent', $id, '{\"legacy\":true}', $created);";
            command.Parameters.AddWithValue("$id", intentId.ToString());
            command.Parameters.AddWithValue("$bot", botId.ToString());
            command.Parameters.AddWithValue("$deal", dealId.ToString());
            command.Parameters.AddWithValue("$account", accountId.ToString());
            command.Parameters.AddWithValue("$event", eventId.ToString());
            command.Parameters.AddWithValue("$created", created.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        var backupPath = Path.Combine(root, "pre-migration.db");
        await BackupDatabaseAsync(databasePath, backupPath);
        var backupHash = HashFile(backupPath);
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.Database.MigrateAsync();
        }

        await using (var context = await factory.CreateDbContextAsync())
        {
            var intent = await context.OrderIntents.AsNoTracking().SingleAsync();
            var @event = await context.DomainEvents.AsNoTracking().SingleAsync();
            Assert.Equal(intentId, intent.Id);
            Assert.Equal(botId, intent.BotId);
            Assert.Equal(dealId, intent.DealId);
            Assert.Equal(accountId, intent.AccountId);
            Assert.Equal("Durable", intent.State);
            Assert.Equal("BTCUSDT", intent.Symbol);
            Assert.Equal("Entry", intent.Kind);
            Assert.Equal(100m, intent.RequestedAmount);
            Assert.Equal("QuoteNotional", intent.AmountUnit);
            Assert.Equal(idempotencyKey, intent.IdempotencyKey);
            Assert.Equal(created, intent.CreatedAtUtc);
            Assert.Equal(1, intent.Version);
            Assert.Equal(eventId, @event.EventId);
            Assert.Equal("{\"legacy\":true}", @event.PayloadJson);
            Assert.Empty(await context.IntentOperations.ToListAsync());
            Assert.Empty(await context.IntentReceiptBindings.ToListAsync());
        }
        Assert.Equal(backupHash, HashFile(backupPath));
        Assert.Equal("ok", await IntegrityAsync(databasePath));
        Assert.Empty(await ForeignKeyViolationsAsync(databasePath));

        var restoredPath = Path.Combine(root, "restored-legacy.db");
        File.Copy(backupPath, restoredPath);
        Assert.Equal("ok", await IntegrityAsync(restoredPath));
        Assert.Empty(await ForeignKeyViolationsAsync(restoredPath));
        await using var restored = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = restoredPath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await restored.OpenAsync();
        Assert.Equal(1L, await ScalarLongAsync(restored, "SELECT count(*) FROM order_intents WHERE Id = $id AND State = 'Durable';", "$id", intentId.ToString()));
        Assert.Equal(1L, await ScalarLongAsync(restored, "SELECT count(*) FROM domain_events WHERE EventId = $id AND EventType = 'OrderIntentDurable';", "$id", eventId.ToString()));
    }

    [Fact]
    public async Task Bind_receipt_commits_binding_and_one_event_then_reopens_exactly()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        var unknownVersion = await store.MarkOperationUnknownAsync(intent.Id, operation.IntentVersion);
        var receipt = ReservationReceiptV1.Create(
            operation.OperationId, intent.Id, 1, "receipt-0001", operation.RequestDigest, operation.AccountScope, operation.ExecutionScope,
            "Recovered", ["synthetic:evidence-1"], new Dictionary<string, string> { ["result"] = "accepted" });

        var binding = await store.BindReceiptAsync(intent.Id, unknownVersion, receipt);
        var same = await store.FindReceiptBindingAsync(intent.Id);

        Assert.Equal(unknownVersion + 1, binding.IntentVersion);
        Assert.Equal("Validated", binding.BindingState);
        Assert.Equal("Recovered", binding.RecoveryState);
        Assert.Equal(receipt.ReceiptDigest, same!.ReceiptDigest);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(4, await verify.DomainEvents.CountAsync());
        Assert.Equal(1, await verify.DomainEvents.CountAsync(x => x.EventType == "OrderIntentReceiptBound"));
        Assert.Equal("Reconciled", (await verify.IntentOperations.SingleAsync()).State);
        Assert.Equal("ok", await IntegrityAsync(databasePath));
    }

    [Fact]
    public async Task Stale_cas_and_conflicting_replay_do_not_append_binding_event()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        var receipt = ReceiptFor(operation, intent.Id);
        await Assert.ThrowsAsync<DurableIntentConcurrencyException>(() => store.BindReceiptAsync(intent.Id, operation.IntentVersion - 1, receipt));
        await store.BindReceiptAsync(intent.Id, operation.IntentVersion, receipt);
        await store.BindReceiptAsync(intent.Id, operation.IntentVersion, receipt);
        var changed = ReservationReceiptV1.Create(operation.OperationId, intent.Id, 1, "receipt-other", operation.RequestDigest,
            operation.AccountScope, operation.ExecutionScope, "Recovered", ["synthetic:evidence-1"],
            new Dictionary<string, string> { ["result"] = "accepted" });
        await Assert.ThrowsAsync<DurableOperationConflictException>(() => store.BindReceiptAsync(intent.Id, operation.IntentVersion, changed));

        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.IntentReceiptBindings.CountAsync());
        Assert.Equal(1, await verify.DomainEvents.CountAsync(x => x.EventType == "OrderIntentReceiptBound"));
    }

    [Fact]
    public async Task Competing_connections_have_one_cas_winner_and_one_prepared_event()
    {
        var factory = await MigratedFactoryAsync(Path.Combine(root, "race.db"));
        var store = new DurableIntentStore(factory);
        var intent = await store.PersistBeforeDispatchAsync(NewIntent("race-key"));
        using var start = new ManualResetEventSlim(false);
        var requests = Enumerable.Range(0, 2).Select(_ => DurableOperationRequest.Create(
            intent.Id, Guid.NewGuid(), 1, "account:test", "execution:synthetic",
            new Dictionary<string, string> { ["quantity"] = "1" })).ToArray();
        var tasks = requests.Select(request => Task.Run(async () =>
        {
            start.Wait();
            try { await store.PrepareOperationAsync(intent.Id, 1, request); return true; }
            catch (Exception ex) when (ex is DurableIntentConcurrencyException or DurableOperationConflictException) { return false; }
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Single(results, x => x);
        Assert.Single(results, x => !x);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.IntentOperations.CountAsync());
        Assert.Equal(1, await verify.DomainEvents.CountAsync(x => x.EventType == "OrderIntentOperationPrepared"));
        Assert.Equal("ok", await IntegrityAsync(Path.Combine(root, "race.db")));
    }

    [Fact]
    public async Task Receipt_insert_failure_rolls_back_cas_and_event()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER reject_receipt_event BEFORE INSERT ON domain_events WHEN NEW.EventType = 'OrderIntentReceiptBound' BEGIN SELECT RAISE(ABORT, 'injected event failure'); END;";
            await command.ExecuteNonQueryAsync();
        }
        var receipt = ReceiptFor(operation, intent.Id);
        await Assert.ThrowsAnyAsync<Exception>(() => store.BindReceiptAsync(intent.Id, operation.IntentVersion, receipt));

        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(operation.IntentVersion, (await verify.OrderIntents.SingleAsync()).Version);
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
        Assert.Equal(0, await verify.DomainEvents.CountAsync(x => x.EventType == "OrderIntentReceiptBound"));
    }

    [Fact]
    public async Task Lost_c_response_recovery_reuses_original_receipt_and_never_resends()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        var unknownVersion = await store.MarkOperationUnknownAsync(intent.Id, operation.IntentVersion);
        var fakeC = new SyntheticReceiptProvider();
        var original = ReceiptFor(operation, intent.Id);
        fakeC.CommitOnce(original);
        var recovery = new IntentReceiptRecoveryService(store, fakeC);

        var outcome = await recovery.RecoverAsync(intent.Id);
        var replay = await recovery.RecoverAsync(intent.Id);

        Assert.Equal(ReceiptRecoveryOutcome.Recovered, outcome.Outcome);
        Assert.Equal(ReceiptRecoveryOutcome.AlreadyRecovered, replay.Outcome);
        Assert.Equal(unknownVersion + 1, outcome.IntentVersion);
        Assert.Equal(1, fakeC.CapacityMutationCount);
        Assert.Equal(1, fakeC.LookupCount);
        Assert.Equal(0, fakeC.DispatchCount);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.IntentReceiptBindings.CountAsync());
        Assert.Equal(1, await verify.DomainEvents.CountAsync(x => x.EventType == "OrderIntentReceiptBound"));
    }

    [Fact]
    public async Task Conflicting_recovery_digest_keeps_unknown_and_dispatch_blocked()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        await store.MarkOperationUnknownAsync(intent.Id, operation.IntentVersion);
        var fakeC = new SyntheticReceiptProvider { ReturnConflictingDigest = true };
        fakeC.CommitOnce(ReceiptFor(operation, intent.Id));
        var recovery = new IntentReceiptRecoveryService(store, fakeC);

        await Assert.ThrowsAsync<InvalidReceiptContractException>(() => recovery.RecoverAsync(intent.Id));
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
        Assert.Equal("Unknown", (await verify.IntentOperations.SingleAsync()).State);
        Assert.Equal(0, fakeC.DispatchCount);
        Assert.Equal("ok", await IntegrityAsync(databasePath));
    }

    [Fact]
    public async Task Missing_c_receipt_after_restart_keeps_unknown_without_resend_or_release()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        var unknownVersion = await store.MarkOperationUnknownAsync(intent.Id, operation.IntentVersion);
        var provider = new SyntheticReceiptProvider();
        var recovery = new IntentReceiptRecoveryService(store, provider);

        var first = await recovery.RecoverAsync(intent.Id);
        var second = await recovery.RecoverAsync(intent.Id);

        Assert.Equal(ReceiptRecoveryOutcome.UnknownRetained, first.Outcome);
        Assert.Equal(ReceiptRecoveryOutcome.UnknownRetained, second.Outcome);
        Assert.Equal(unknownVersion, first.IntentVersion);
        Assert.Equal(0, provider.CapacityMutationCount);
        Assert.Equal(0, provider.DispatchCount);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal("Unknown", (await verify.IntentOperations.SingleAsync()).State);
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
    }

    [Fact]
    public async Task Malformed_receipt_and_partial_operation_are_rejected()
    {
        var (factory, store, intent, operation) = await PreparedIntentAsync();
        var receipt = ReceiptFor(operation, intent.Id);
        var malformed = receipt with { ReceiptDigest = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidReceiptContractException>(() => store.BindReceiptAsync(intent.Id, operation.IntentVersion, malformed));
        var newIntent = await store.PersistBeforeDispatchAsync(NewIntent($"invalid-{Guid.NewGuid():N}"));
        var badRequest = DurableOperationRequest.Create(newIntent.Id, Guid.NewGuid(), 1, "account:test", "execution:synthetic",
            new Dictionary<string, string> { ["quantity"] = "1" }) with { RequestDigest = new string('f', 64) };
        await Assert.ThrowsAsync<InvalidReceiptContractException>(() => store.PrepareOperationAsync(newIntent.Id, 1, badRequest));
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.IntentOperations.CountAsync());
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
    }

    private async Task<(IDbContextFactory<TradingDbContext> Factory, DurableIntentStore Store, OrderIntent Intent, DurableOperationRow Operation)> PreparedIntentAsync()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new DurableIntentStore(factory);
        var intent = await store.PersistBeforeDispatchAsync(NewIntent($"key-{Guid.NewGuid():N}"));
        var request = DurableOperationRequest.Create(intent.Id, Guid.NewGuid(), 1, "account:test", "execution:synthetic",
            new Dictionary<string, string> { ["quantity"] = "1", ["unit"] = "quote" });
        var operation = await store.PrepareOperationAsync(intent.Id, 1, request);
        return (factory, store, intent, operation);
    }

    private ReservationReceiptV1 ReceiptFor(DurableOperationRow operation, Guid intentId) => ReservationReceiptV1.Create(
        operation.OperationId, intentId, 1, "receipt-0001", operation.RequestDigest, operation.AccountScope, operation.ExecutionScope,
        "Committed", ["synthetic:evidence-1"], new Dictionary<string, string> { ["result"] = "accepted" });

    private static async Task<IDbContextFactory<TradingDbContext>> MigratedFactoryAsync(string path)
    {
        var factory = CreateFactory(path);
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.MigrateAsync();
        return factory;
    }

    private static IDbContextFactory<TradingDbContext> CreateFactory(string path)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateConnectionString(path))
            .Options;
        return new TestDbContextFactory(options);
    }

    private static OrderIntent NewIntent(string key) => OrderIntent.Create(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "btcusdt", OrderIntentKind.Entry, 100m,
        RequestedAmountUnit.QuoteNotional, new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero), key);

    private static async Task BackupDatabaseAsync(string sourcePath, string destinationPath)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
        await source.OpenAsync();
        await destination.OpenAsync();
        source.BackupDatabase(destination);
    }

    private static async Task<string> IntegrityAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<List<string>> ForeignKeyViolationsAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand(); command.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await command.ExecuteReaderAsync(); var violations = new List<string>();
        while (await reader.ReadAsync()) violations.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
        return violations;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, string parameter, string value)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue(parameter, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static string HashFile(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class TestDbContextFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TradingDbContext(options));
    }

    private sealed class SyntheticReceiptProvider : IReservationReceiptLookup
    {
        private ReservationReceiptV1? receipt;
        public int CapacityMutationCount { get; private set; }
        public int LookupCount { get; private set; }
        public int DispatchCount { get; private set; }
        public bool ReturnConflictingDigest { get; init; }

        public void CommitOnce(ReservationReceiptV1 value)
        {
            if (receipt is null) { receipt = value; CapacityMutationCount++; }
        }

        public Task<ReservationReceiptV1?> LoadReceiptAsync(Guid operationId, string requestDigest, CancellationToken cancellationToken = default)
        {
            LookupCount++;
            if (receipt is null) return Task.FromResult<ReservationReceiptV1?>(null);
            if (ReturnConflictingDigest)
            {
                return Task.FromResult<ReservationReceiptV1?>(ReservationReceiptV1.Create(
                    receipt.OperationId, receipt.IntentId, receipt.ContractVersion, receipt.ReceiptId,
                    new string('0', 64), receipt.AccountScope, receipt.ExecutionScope, receipt.RecoveryState,
                    receipt.EvidenceReferences, receipt.Fields));
            }
            return Task.FromResult<ReservationReceiptV1?>(receipt.OperationId == operationId ? receipt : null);
        }
    }
}
