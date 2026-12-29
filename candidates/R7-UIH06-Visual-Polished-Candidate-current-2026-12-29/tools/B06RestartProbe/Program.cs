using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

if (args.Length != 3 || args[0] is not ("seed" or "conflict" or "verify" or "seed-incomplete" or "incomplete-verify" or "complete-history" or "complete-verify" or "migration" or "lineage"))
    throw new ArgumentException("Usage: seed|conflict|verify|seed-incomplete|incomplete-verify|complete-history|complete-verify|migration|lineage <database-path> <deal-id>");

var mode = args[0];
var databasePath = Path.GetFullPath(args[1]);
var dealId = Guid.Parse(args[2]);
var pid = Environment.ProcessId;
var options = new DbContextOptionsBuilder<TradingDbContext>()
    .UseSqlite(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false, DefaultTimeout = 10 }.ToString())
    .Options;
var factory = new ProbeFactory(options);
var store = new FinancialEventStore(factory);

if (mode == "migration")
{
    await RunMigrationCompatibilityAsync(databasePath);
}
else if (mode == "lineage")
{
    await RunCorrectionLineageAsync(databasePath, dealId);
}
else if (mode == "seed")
{
    await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
    var result = await store.AppendEventAsync(CreateEvent(dealId, "{\"qty\":1}"));
    if (result.Disposition != FinancialEventAppendDisposition.Added) throw new InvalidOperationException($"Seed failed: {result.Disposition}");
    Console.WriteLine(JsonSerializer.Serialize(new { mode, pid, dealId, eventId = result.EventId, result.Disposition }));
}
else if (mode == "conflict")
{
    var result = await store.AppendEventAsync(CreateEvent(dealId, "{\"qty\":2}"));
    if (result.Disposition != FinancialEventAppendDisposition.Conflict) throw new InvalidOperationException($"Conflict was not detected: {result.Disposition}");
    Console.WriteLine(JsonSerializer.Serialize(new { mode, pid, dealId, result.EventId, result.Disposition, result.ConflictCode }));
}
else if (mode == "seed-incomplete")
{
    await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
    var appended = await store.AppendEventAsync(CreateEvent(dealId, "{\"qty\":1}"));
    if (appended.Disposition != FinancialEventAppendDisposition.Added) throw new InvalidOperationException("Could not seed financial event.");
    await store.RecordHistoryCoverageAsync(CreateCoverage(dealId, complete: false, minute: 1));
    Console.WriteLine(JsonSerializer.Serialize(new { mode, pid, dealId, appended.Disposition, historyComplete = false }));
}
else if (mode == "complete-history")
{
    var result = await store.RecordHistoryCoverageAsync(CreateCoverage(dealId, complete: true, minute: 2));
    if (result.Disposition != FinancialHistoryCoverageDisposition.Added) throw new InvalidOperationException($"Could not record completed history: {result.Disposition}");
    Console.WriteLine(JsonSerializer.Serialize(new { mode, pid, dealId, result.Disposition, result.CoverageId }));
}
else
{
    var request = new FinancialSettlementRequestV1(
        mode is "incomplete-verify" or "complete-verify" ? "restart-history-probe" : "restart-conflict-probe",
        1, "account:b06-probe", dealId, "Synthetic",
        mode is "incomplete-verify" or "complete-verify" ? "deal:probe" : null,
        new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero),
        [FinancialEventSource.Costs], "B06.synthetic.v1",
        new DateTimeOffset(2026, 12, 12, 15, 3, 0, TimeSpan.Zero));
    var blocked = await store.CreateSettlementAsync(request);
    await using var verify = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await verify.OpenAsync();
    var rowCount = await ScalarLongAsync(verify, "SELECT count(*) FROM financial_events;");
    var conflictCount = await ScalarLongAsync(verify, "SELECT count(*) FROM financial_event_conflicts WHERE AccountScope = 'account:b06-probe' AND Environment = 'Synthetic';");
    var integral = await ScalarStringAsync(verify, "PRAGMA integrity_check;");
    var fkCount = await ScalarLongAsync(verify, "SELECT count(*) FROM pragma_foreign_key_check;");
    var expectedReason = mode == "incomplete-verify" ? "HISTORY_INCOMPLETE" : "FINANCIAL_SCOPE_CONFLICT_LATCHED";
    var expectedDisposition = mode == "complete-verify" ? FinancialSettlementDisposition.Created : FinancialSettlementDisposition.Blocked;
    if (blocked.Disposition != expectedDisposition ||
        (expectedDisposition == FinancialSettlementDisposition.Blocked && !blocked.Reasons.Contains(expectedReason)) ||
        (mode == "verify" && (rowCount != 1 || conflictCount != 1 || integral != "ok" || fkCount != 0)))
        throw new InvalidOperationException($"Restart verification failed: {JsonSerializer.Serialize(new { blocked, rowCount, conflictCount, integral, fkCount })}");
    Console.WriteLine(JsonSerializer.Serialize(new { mode, pid, dealId, blocked = blocked.Disposition, blocked.Reasons, rowCount, conflictCount, integral, fkCount }));
}

static FinancialHistoryCoverageV1 CreateCoverage(Guid dealId, bool complete, int minute) =>
    new(Guid.NewGuid(), FinancialEventSource.Costs, "synthetic-source", "account:b06-probe", dealId, "Synthetic", "deal:probe",
        new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero), "source-r1",
        new string('c', 64), 1, 10, 10, 100, false, !complete, false, null,
        false, null, null, 0, complete,
        new DateTimeOffset(2026, 12, 12, 15, minute, 0, TimeSpan.Zero), "B06.synthetic.v1");

static FinancialEventEvidenceV1 CreateEvent(Guid dealId, string payload)
{
    var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    var at = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
    var item = new FinancialEvent(FinancialEventSource.Costs, "account:b06-probe", dealId, "Synthetic",
        FinancialEventCategory.TradingFee, "native-fee-1", "source-r1", "observation-r1", payload,
        digest, FinancialDimension.TradingFee, ExactRational.FromInteger(5), "USDT", at, at, null,
        AttributionStatus.Resolved, "B06.synthetic.v1");
    return new FinancialEventEvidenceV1(item, "synthetic-source", "native-fee-1", "deal:probe", 1,
        true, FinancialCorrectionTreatment.None, null, ["synthetic:restart-probe"]);
}

static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
{
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static async Task<string> ScalarStringAsync(SqliteConnection connection, string sql)
{
    await using var command = connection.CreateCommand(); command.CommandText = sql;
    return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
}

static async Task RunMigrationCompatibilityAsync(string databasePath)
{
    var backupPath = databasePath + ".pre-b06.db";
    var restoredPath = databasePath + ".restored.db";
    var options = new DbContextOptionsBuilder<TradingDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString()).Options;
    var factory = new ProbeFactory(options);
    var intentId = Guid.NewGuid(); var operationId = Guid.NewGuid();
    var requestDigest = new string('a', 64); var receiptDigest = new string('b', 64);
    var at = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
    await using (var context = await factory.CreateDbContextAsync())
    {
        await context.GetService<IMigrator>().MigrateAsync("20261212133240_BindReservationReceipt");
        await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO order_intents (Id, BotId, DealId, AccountId, Symbol, Kind, State, RequestedAmount, AmountUnit, IdempotencyKey, Version, CreatedAtUtc) VALUES ({intentId}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'BTCUSDT', 'Entry', 'Durable', '100', 'QuoteNotional', 'b06-migration-probe', 3, {at});");
        await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO intent_operations (IntentId, OperationId, ContractVersion, RequestDigest, AccountScope, ExecutionScope, RequestPayloadJson, State, IntentVersion, PreparedAtUtc) VALUES ({intentId}, {operationId}, 1, {requestDigest}, 'account:migration-probe', 'execution:synthetic', '{{}}', 'Unknown', 3, {at});");
        await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO intent_receipt_bindings (IntentId, OperationId, ContractVersion, ReceiptId, RequestDigest, ReceiptDigest, AccountScope, ExecutionScope, BoundIntentVersion, RecoveryState, BindingState, EvidenceReferencesJson, ReceiptPayloadJson, BoundAtUtc) VALUES ({intentId}, {operationId}, 1, 'receipt-migration-probe', {requestDigest}, {receiptDigest}, 'account:migration-probe', 'execution:synthetic', 3, 'Recovered', 'Validated', '[]', '{{}}', {at});");
    }
    await BackupDatabaseAsync(databasePath, backupPath);
    await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
    await BackupDatabaseAsync(backupPath, restoredPath);
    var restoredOptions = new DbContextOptionsBuilder<TradingDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = restoredPath, Pooling = false }.ToString()).Options;
    await using (var context = new TradingDbContext(restoredOptions)) await context.Database.MigrateAsync();
    var original = await VerifyMigrationDatabaseAsync(databasePath, intentId);
    var restored = await VerifyMigrationDatabaseAsync(restoredPath, intentId);
    if (!original.Valid || !restored.Valid || original.IntentVersion != 3 || restored.IntentVersion != 3 ||
        original.OperationState != "Unknown" || restored.OperationState != "Unknown" ||
        original.ReceiptId != "receipt-migration-probe" || restored.ReceiptId != original.ReceiptId)
        throw new InvalidOperationException($"Migration preservation failed: {JsonSerializer.Serialize(new { original, restored })}");
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        mode = "migration", processId = Environment.ProcessId, intentId, operationId,
        originalTargetToW5ToB06 = original, restoredW5BackupToB06 = restored,
        preMigrationBackupSha256 = HashFile(backupPath), originalDatabaseSha256 = HashFile(databasePath),
        restoredDatabaseSha256 = HashFile(restoredPath), dispatchCount = 0
    }));
}

static async Task RunCorrectionLineageAsync(string databasePath, Guid dealId)
{
    var options = new DbContextOptionsBuilder<TradingDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false, DefaultTimeout = 10 }.ToString())
        .Options;
    var lineageFactory = new ProbeFactory(options);
    var lineageStore = new FinancialEventStore(lineageFactory);
    var processId = Environment.ProcessId;
    await using (var context = await lineageFactory.CreateDbContextAsync()) await context.Database.MigrateAsync();
    var parent = CreateEvent(dealId, "{\"qty\":1}");
    var appendedParent = await lineageStore.AppendEventAsync(parent);
    if (appendedParent.Disposition != FinancialEventAppendDisposition.Added) throw new InvalidOperationException("Could not append correction parent.");
    await lineageStore.RecordHistoryCoverageAsync(CreateCoverage(dealId, complete: true, minute: 1));

    FinancialSettlementRequestV1 Settlement(int revision, int minute) => new(
        "restart-lineage-probe", revision, "account:b06-probe", dealId, "Synthetic", "deal:probe",
        new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero),
        [FinancialEventSource.Costs], "B06.synthetic.v1",
        new DateTimeOffset(2026, 12, 12, 15, minute, 0, TimeSpan.Zero));

    var firstReceipt = await lineageStore.CreateSettlementAsync(Settlement(1, 2));
    if (firstReceipt.Disposition != FinancialSettlementDisposition.Created || firstReceipt.Totals.GetValueOrDefault("TradingFee|USDT") != "5/1")
        throw new InvalidOperationException($"Initial lineage settlement failed: {JsonSerializer.Serialize(firstReceipt)}");

    var at = new DateTimeOffset(2026, 12, 12, 14, 1, 0, TimeSpan.Zero);
    const string correctionPayload = "{\"corrected\":true,\"qty\":1}";
    var correctionEvent = new FinancialEvent(FinancialEventSource.Costs, "account:b06-probe", dealId, "Synthetic",
        FinancialEventCategory.TradingFee, "native-fee-1-replacement", "source-r2", "observation-r2", correctionPayload,
        FinancialCanonicalJson.Digest(correctionPayload), FinancialDimension.TradingFee, ExactRational.FromInteger(7),
        "USDT", at, at, "native-fee-1", AttributionStatus.Resolved, "B06.synthetic.v1");
    var correction = new FinancialEventEvidenceV1(correctionEvent, "synthetic-source", "native-fee-1-replacement",
        "deal:probe", 2, true, FinancialCorrectionTreatment.ReplaceParent, "synthetic-policy:replace-v1",
        ["synthetic:restart-correction"]);
    var appendedCorrection = await lineageStore.AppendEventAsync(correction);
    if (appendedCorrection.Disposition != FinancialEventAppendDisposition.Added) throw new InvalidOperationException("Could not append authorized correction.");
    var successor = await lineageStore.CreateSettlementAsync(Settlement(2, 3));
    var original = await lineageStore.ReadSettlementAsync("restart-lineage-probe", 1);
    if (successor.Disposition != FinancialSettlementDisposition.Created || successor.Totals.GetValueOrDefault("TradingFee|USDT") != "7/1" ||
        original?.Totals.GetValueOrDefault("TradingFee|USDT") != "5/1" || original.ReceiptDigest != firstReceipt.ReceiptDigest)
        throw new InvalidOperationException($"Correction lineage/receipt immutability failed: {JsonSerializer.Serialize(new { successor, original, firstReceipt })}");

    const string invalidPayload = "{\"invalid\":true,\"qty\":1}";
    var invalidAt = new DateTimeOffset(2026, 12, 12, 14, 2, 0, TimeSpan.Zero);
    var invalidEvent = new FinancialEvent(FinancialEventSource.Costs, "account:b06-probe", dealId, "Synthetic",
        FinancialEventCategory.TradingFee, "native-fee-invalid", "source-r3", "observation-r3", invalidPayload,
        FinancialCanonicalJson.Digest(invalidPayload), FinancialDimension.TradingFee, ExactRational.FromInteger(11),
        "USDT", invalidAt, invalidAt, "missing-parent", AttributionStatus.Resolved, "B06.synthetic.v1");
    var invalidEvidence = new FinancialEventEvidenceV1(invalidEvent, "synthetic-source", "native-fee-invalid",
        "deal:probe", 3, true, FinancialCorrectionTreatment.AdditiveAdjustment, "synthetic-policy:additive-v1",
        ["synthetic:invalid-correction"]);
    var invalidAppend = await lineageStore.AppendEventAsync(invalidEvidence);
    if (invalidAppend.Disposition != FinancialEventAppendDisposition.Conflict || invalidAppend.ConflictCode != "CORRECTION_PARENT_INVALID")
        throw new InvalidOperationException($"Invalid correction evidence was not persisted: {JsonSerializer.Serialize(invalidAppend)}");
    var blockedAfterInvalidParent = await lineageStore.CreateSettlementAsync(Settlement(3, 4));
    if (blockedAfterInvalidParent.Disposition != FinancialSettlementDisposition.Blocked ||
        !blockedAfterInvalidParent.Reasons.Contains("FINANCIAL_SCOPE_CONFLICT_LATCHED"))
        throw new InvalidOperationException("Invalid-parent conflict did not latch settlement eligibility.");

    await using var verify = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await verify.OpenAsync();
    var eventCount = await ScalarLongAsync(verify, "SELECT count(*) FROM financial_events;");
    var receiptCount = await ScalarLongAsync(verify, "SELECT count(*) FROM financial_settlement_receipts;");
    var conflictCount = await ScalarLongAsync(verify, "SELECT count(*) FROM financial_event_conflicts;");
    var parentId = await ScalarStringAsync(verify, "SELECT Id FROM financial_events WHERE EventIdentity = 'native-fee-1';");
    var parentRevision = await ScalarStringAsync(verify, "SELECT SourceRevision FROM financial_events WHERE EventIdentity = 'native-fee-1';");
    var lineage = await ScalarStringAsync(verify, "SELECT CorrectionParentId || '|' || CorrectionParentSourceRevision FROM financial_events WHERE EventIdentity = 'native-fee-1-replacement';");
    var integrity = await ScalarStringAsync(verify, "PRAGMA integrity_check;");
    var fkCount = await ScalarLongAsync(verify, "SELECT count(*) FROM pragma_foreign_key_check;");
    var attemptedConflictJson = await ScalarStringAsync(verify, "SELECT AttemptedEventJson FROM financial_event_conflicts WHERE ConflictCode = 'CORRECTION_PARENT_INVALID';");
    using var attemptedConflict = JsonDocument.Parse(attemptedConflictJson);
    var attemptedRoot = attemptedConflict.RootElement;
    if (eventCount != 2 || receiptCount != 2 || conflictCount != 1 || lineage != $"{parentId}|{parentRevision}" ||
        attemptedRoot.GetProperty("dealId").GetString() != dealId.ToString("N").ToLowerInvariant() ||
        attemptedRoot.GetProperty("category").GetString() != "TradingFee" ||
        attemptedRoot.GetProperty("sourceRevision").GetString() != "source-r3" ||
        attemptedRoot.GetProperty("sourceObservationId").GetString() != "observation-r3" ||
        attemptedRoot.GetProperty("amountNumerator").GetString() != "11" ||
        attemptedRoot.GetProperty("dimension").GetString() != "TradingFee" ||
        attemptedRoot.GetProperty("currency").GetString() != "USDT" || integrity != "ok" || fkCount != 0)
        throw new InvalidOperationException($"Stored lineage/conflict verification failed: {JsonSerializer.Serialize(new { eventCount, receiptCount, conflictCount, parentId, parentRevision, lineage, attemptedConflictJson, integrity, fkCount })}");
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        mode = "lineage", pid = processId, dealId, parentEventId = parentId, parentSourceRevision = parentRevision,
        correctionEventId = appendedCorrection.EventId, correctionParent = lineage,
        invalidParentConflict = invalidAppend.ConflictCode, invalidParentEvidence = attemptedConflictJson,
        blockedAfterInvalidParent = blockedAfterInvalidParent.Disposition, eventCount, receiptCount, conflictCount,
        originalReceiptDigest = original.ReceiptDigest, originalTotals = original.Totals,
        successorTotals = successor.Totals, integrity, fkCount
    }));
}

static async Task BackupDatabaseAsync(string sourcePath, string destinationPath)
{
    await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = destinationPath, Pooling = false }.ToString());
    await source.OpenAsync(); await destination.OpenAsync(); source.BackupDatabase(destination);
}

static async Task<MigrationVerification> VerifyMigrationDatabaseAsync(string path, Guid intentId)
{
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    await connection.OpenAsync();
    var integrity = await ScalarStringAsync(connection, "PRAGMA integrity_check;");
    var fkCount = await ScalarLongAsync(connection, "SELECT count(*) FROM pragma_foreign_key_check;");
    var migrationCount = await ScalarLongAsync(connection, "SELECT count(*) FROM __EFMigrationsHistory;");
    var dbIntentId = intentId.ToString().ToUpperInvariant();
    var version = await ScalarLongAsync(connection, $"SELECT Version FROM order_intents WHERE Id = '{dbIntentId}';");
    var operationState = await ScalarStringAsync(connection, $"SELECT State FROM intent_operations WHERE IntentId = '{dbIntentId}';");
    var receiptId = await ScalarStringAsync(connection, $"SELECT ReceiptId FROM intent_receipt_bindings WHERE IntentId = '{dbIntentId}';");
    var financialTables = await ScalarLongAsync(connection, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('financial_events','financial_event_conflicts','financial_history_coverages','financial_settlement_receipts');");
    var valid = integrity == "ok" && fkCount == 0 && migrationCount == 4 && version == 3 &&
        operationState == "Unknown" && receiptId == "receipt-migration-probe" && financialTables == 4;
    return new MigrationVerification(path, integrity, fkCount, migrationCount, version,
        operationState, receiptId, financialTables, valid);
}

static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

sealed class ProbeFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
{
    public TradingDbContext CreateDbContext() => new(options);
    public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new TradingDbContext(options));
}

sealed record MigrationVerification(string Path, string Integrity, long ForeignKeyViolations,
    long MigrationCount, long IntentVersion, string OperationState, string ReceiptId,
    long FinancialTables, bool Valid);
