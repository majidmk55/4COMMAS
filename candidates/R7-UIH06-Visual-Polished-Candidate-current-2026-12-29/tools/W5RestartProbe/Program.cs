using System.Diagnostics;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

if (args.Length < 2) throw new ArgumentException("Usage: prepare-bound|prepare-unknown|commit-c|recover|verify <B-db> <intent-id> [C-db]");
var mode = args[0];
var bPath = Path.GetFullPath(args[1]);
var intentId = args.Length > 2 ? Guid.Parse(args[2]) : Guid.NewGuid();
var cPath = args.Length > 3 ? Path.GetFullPath(args[3]) : string.Empty;
var processId = Environment.ProcessId;
var options = new DbContextOptionsBuilder<TradingDbContext>()
    .UseSqlite(new SqliteConnectionStringBuilder { DataSource = bPath, Pooling = false, DefaultTimeout = 5 }.ToString())
    .Options;
var factory = new ProbeFactory(options);
var store = new DurableIntentStore(factory);

switch (mode)
{
    case "prepare-bound":
    case "prepare-unknown":
    {
        await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
        var operationId = Guid.NewGuid();
        var intent = OrderIntent.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BTCUSDT", OrderIntentKind.Entry,
            100m, RequestedAmountUnit.QuoteNotional, DateTimeOffset.UtcNow, $"restart-{Guid.NewGuid():N}") with { };
        // Use the caller-provided identity to bind the durable test fixture to the command trace.
        intent = OrderIntent.Rehydrate(intentId, intent.BotId, intent.DealId, intent.AccountId, intent.Symbol, intent.Kind,
            intent.RequestedAmount, intent.AmountUnit, intent.CreatedAtUtc, intent.IdempotencyKey, intent.State);
        var durable = await store.PersistBeforeDispatchAsync(intent);
        var request = DurableOperationRequest.Create(intentId, operationId, 1, "account:synthetic-restart", "execution:offline-test",
            new Dictionary<string, string> { ["quantity"] = "1", ["unit"] = "quote" });
        var operation = await store.PrepareOperationAsync(intentId, 1, request);
        var version = operation.IntentVersion;
        if (mode == "prepare-unknown") version = await store.MarkOperationUnknownAsync(intentId, version);
        else
        {
            var receipt = ReservationReceiptV1.Create(operation.OperationId, intentId, operation.ContractVersion,
                "receipt-process-restart", operation.RequestDigest, operation.AccountScope, operation.ExecutionScope,
                "Committed", ["synthetic:restart-fixture"], new Dictionary<string, string> { ["result"] = "accepted" });
            await store.BindReceiptAsync(intentId, version, receipt);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { mode, processId, intentId, operationId, requestDigest = operation.RequestDigest, intentVersion = version }));
        break;
    }
    case "commit-c":
    {
        if (string.IsNullOrWhiteSpace(cPath)) throw new ArgumentException("C database path is required.");
        var operation = await store.FindOperationAsync(intentId) ?? throw new InvalidOperationException("B operation missing.");
        var receipt = ReservationReceiptV1.Create(operation.OperationId, intentId, operation.ContractVersion,
            "receipt-process-restart", operation.RequestDigest, operation.AccountScope, operation.ExecutionScope,
            "Committed", ["synthetic:restart-fixture"], new Dictionary<string, string> { ["result"] = "accepted" });
        var mutations = await SyntheticC.CommitOnceAsync(cPath, receipt);
        Console.WriteLine(JsonSerializer.Serialize(new { mode, processId, operation.OperationId, operation.RequestDigest, capacityMutationCount = mutations }));
        break;
    }
    case "legacy-migration":
    {
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.GetService<IMigrator>().MigrateAsync("20261118174719_InitialLocalSchema");
            await using var connection = (SqliteConnection)context.Database.GetDbConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO order_intents (Id, BotId, DealId, AccountId, Symbol, Kind, State, RequestedAmount, AmountUnit, IdempotencyKey, CreatedAtUtc) VALUES ($id, $bot, $deal, $account, 'BTCUSDT', 'Entry', 'Durable', '100', 'QuoteNotional', 'legacy-process-key', $created); INSERT INTO domain_events (EventId, EventType, AggregateType, AggregateId, PayloadJson, OccurredAtUtc) VALUES ($event, 'OrderIntentDurable', 'OrderIntent', $id, '{\"legacy\":true}', $created);";
            command.Parameters.AddWithValue("$id", intentId.ToString("N"));
            command.Parameters.AddWithValue("$bot", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$deal", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$account", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$event", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var backupPath = Path.ChangeExtension(bPath, ".pre-migration.db");
        var restoredPath = Path.ChangeExtension(bPath, ".restored.db");
        await BackupDatabaseAsync(bPath, backupPath);
        await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
        await BackupDatabaseAsync(backupPath, restoredPath);
        Console.WriteLine(JsonSerializer.Serialize(new { mode, processId, intentId, sourceDatabase = bPath,
            preMigrationBackup = backupPath, restoredCopy = restoredPath,
            sourceSha256 = HashFile(bPath), backupSha256 = HashFile(backupPath), restoredSha256 = HashFile(restoredPath) }));
        break;
    }
    case "recover":
    {
        if (string.IsNullOrWhiteSpace(cPath)) throw new ArgumentException("C database path is required.");
        var recovery = new IntentReceiptRecoveryService(store, new SyntheticC(cPath));
        var result = await recovery.RecoverAsync(intentId);
        Console.WriteLine(JsonSerializer.Serialize(new { mode, processId, result.Outcome, result.IntentVersion, result.ReceiptId }));
        break;
    }
    case "verify":
    {
        var readOnlyOptions = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = bPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString())
            .Options;
        await using var verifyContext = new TradingDbContext(readOnlyOptions);
        var row = await verifyContext.OrderIntents.AsNoTracking().SingleAsync(x => x.Id == intentId);
        var operation = await verifyContext.IntentOperations.AsNoTracking().SingleAsync(x => x.IntentId == intentId);
        var binding = await verifyContext.IntentReceiptBindings.AsNoTracking().SingleOrDefaultAsync(x => x.IntentId == intentId);
        var intentVersion = row.Version; var intentState = row.State;
        var operationState = operation.State; var operationVersion = operation.IntentVersion;
        var receiptId = binding?.ReceiptId; var receiptDigest = binding?.ReceiptDigest; var boundIntentVersion = binding?.BoundIntentVersion;
        var events = await verifyContext.DomainEvents.AsNoTracking().CountAsync(x => x.AggregateId == intentId);
        var bindingEvents = await verifyContext.DomainEvents.AsNoTracking().CountAsync(x => x.AggregateId == intentId && x.EventType == "OrderIntentReceiptBound");
        var integrity = await SqliteScalarAsync(bPath, "PRAGMA integrity_check;");
        var foreignKeys = await SqliteRowsAsync(bPath, "PRAGMA foreign_key_check;");
        var cCounts = string.IsNullOrWhiteSpace(cPath) ? null : await SyntheticC.ReadCountsAsync(cPath);
        Console.WriteLine(JsonSerializer.Serialize(new { mode, processId, intentVersion, intentState,
            operationState, operationVersion, receiptId, receiptDigest, boundIntentVersion,
            bindingEvents, totalIntentEvents = events, integrity, foreignKeyViolations = foreignKeys, cCounts }));
        break;
    }
    case "legacy-verify":
    {
        var expectsVersion = string.Equals(Path.GetFileName(cPath), "new", StringComparison.Ordinal);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = bPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();
        var hasVersion = await SqliteRowsForAsync(connection, "PRAGMA table_info(order_intents);", "name", "Version");
        var legacyCount = await ScalarLongAsync(connection, "SELECT count(*) FROM order_intents WHERE Id = $id AND State = 'Durable' AND IdempotencyKey = 'legacy-process-key';", "$id", intentId.ToString("N"));
        var eventCount = await ScalarLongAsync(connection, "SELECT count(*) FROM domain_events WHERE AggregateId = $id AND EventType = 'OrderIntentDurable' AND PayloadJson = '{\"legacy\":true}';", "$id", intentId.ToString("N"));
        var version = hasVersion ? await ScalarLongAsync(connection, "SELECT Version FROM order_intents WHERE Id = $id;", "$id", intentId.ToString("N")) : (long?)null;
        var migrations = await ScalarLongNoParameterAsync(connection, "SELECT count(*) FROM __EFMigrationsHistory;");
        var integrity = await SqliteScalarAsync(bPath, "PRAGMA integrity_check;");
        var foreignKeys = await SqliteRowsAsync(bPath, "PRAGMA foreign_key_check;");
        var valid = hasVersion == expectsVersion && legacyCount == 1 && eventCount == 1 && integrity == "ok" && foreignKeys == 0 && (!expectsVersion || version == 1);
        Console.WriteLine(JsonSerializer.Serialize(new { mode, processId, intentId, expectsVersion, hasVersion, version,
            legacyCount, eventCount, migrations, integrity, foreignKeyViolations = foreignKeys, valid }));
        if (!valid) Environment.ExitCode = 4;
        break;
    }
    default: throw new ArgumentException($"Unknown mode: {mode}");
}

static async Task<string> SqliteScalarAsync(string path, string sql)
{
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await connection.OpenAsync();
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
}

static async Task BackupDatabaseAsync(string sourcePath, string destinationPath)
{
    await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
    await source.OpenAsync(); await destination.OpenAsync(); source.BackupDatabase(destination);
}

static string HashFile(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

static async Task<int> SqliteRowsAsync(string path, string sql)
{
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await connection.OpenAsync();
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    await using var reader = await command.ExecuteReaderAsync(); var count = 0;
    while (await reader.ReadAsync()) count++;
    return count;
}

static async Task<bool> SqliteRowsForAsync(SqliteConnection connection, string sql, string columnName, string value)
{
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) if (string.Equals(reader.GetString(1), value, StringComparison.Ordinal)) return true;
    return false;
}

static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, string parameter, string value)
{
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    command.Parameters.AddWithValue(parameter, value);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static async Task<long> ScalarLongNoParameterAsync(SqliteConnection connection, string sql)
{
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

sealed class ProbeFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
{
    public TradingDbContext CreateDbContext() => new(options);
    public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TradingDbContext(options));
}

sealed class SyntheticC(string path) : IReservationReceiptLookup
{
    public async Task<ReservationReceiptV1?> LoadReceiptAsync(Guid operationId, string requestDigest, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE IF NOT EXISTS receipts (OperationId TEXT PRIMARY KEY, RequestDigest TEXT NOT NULL, PayloadJson TEXT NOT NULL); CREATE TABLE IF NOT EXISTS counters (Name TEXT PRIMARY KEY, Value INTEGER NOT NULL); INSERT OR IGNORE INTO counters (Name, Value) VALUES ('capacity_mutations', 0), ('dispatches', 0), ('lookups', 0); UPDATE counters SET Value = Value + 1 WHERE Name = 'lookups';";
            await create.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PayloadJson FROM receipts WHERE OperationId = $operation AND RequestDigest = $digest;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("N"));
        command.Parameters.AddWithValue("$digest", requestDigest);
        var payload = await command.ExecuteScalarAsync(cancellationToken);
        return payload is null or DBNull ? null : JsonSerializer.Deserialize<ReservationReceiptV1>(Convert.ToString(payload)!);
    }

    public static async Task<int> CommitOnceAsync(string path, ReservationReceiptV1 receipt)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS receipts (OperationId TEXT PRIMARY KEY, RequestDigest TEXT NOT NULL, PayloadJson TEXT NOT NULL); CREATE TABLE IF NOT EXISTS counters (Name TEXT PRIMARY KEY, Value INTEGER NOT NULL); INSERT OR IGNORE INTO counters (Name, Value) VALUES ('capacity_mutations', 0), ('dispatches', 0), ('lookups', 0); INSERT OR IGNORE INTO receipts (OperationId, RequestDigest, PayloadJson) VALUES ($operation, $digest, $payload); UPDATE counters SET Value = Value + changes() WHERE Name = 'capacity_mutations'; SELECT Value FROM counters WHERE Name = 'capacity_mutations';";
        command.Parameters.AddWithValue("$operation", receipt.OperationId.ToString("N"));
        command.Parameters.AddWithValue("$digest", receipt.RequestDigest);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(receipt));
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public static async Task<object> ReadCountsAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name, Value FROM counters ORDER BY Name;";
        await using var reader = await command.ExecuteReaderAsync();
        var values = new SortedDictionary<string, int>(StringComparer.Ordinal);
        while (await reader.ReadAsync()) values[reader.GetString(0)] = reader.GetInt32(1);
        return values;
    }
}
