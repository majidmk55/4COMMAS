using FourCommas.Domain.Trading;
using FourCommas.Host;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Domain.Tests;

public sealed class HostSettlementContinuationAcceptanceTests
{
    // Test-only rewind of a newly created disposable database. Preserve and restore
    // the append-only trigger definitions before exercising recovery.
    private static async Task<List<string>> SuspendDeleteGuardsAsync(TradingDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        var connection = db.Database.GetDbConnection();
        var guards = new List<(string Name, string Sql)>();
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT name, sql FROM sqlite_master WHERE type='trigger' AND name LIKE 'TR_%_no_delete'";
            using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) guards.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var guard in guards)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER \"" + guard.Name.Replace("\"", "\"\"") + "\"";
            await command.ExecuteNonQueryAsync();
        }
        return guards.Select(x => x.Sql).ToList();
    }

    private static async Task RestoreDeleteGuardsAsync(TradingDbContext db, List<string> guards)
    {
        foreach (var sql in guards)
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        await db.Database.CloseConnectionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_holds_conflicting_fixture_or_missing_legacy_marker(bool missingMarker)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-recovery-negative-{Guid.NewGuid():N}");
        try
        {
            var f = await CreateAsync(root);
            f.Fixtures.Dynamic = true;
            var now = DateTimeOffset.UtcNow;
            var partial = await f.Execution.ExecuteSyntheticExitAsync(f.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, 0.1m);
            var scope = f.Journal.FindExistingRecovery(Assert.Single(f.Journal.ListStoredScopeKeys()))!.Intents[0].Scope;
            await using var db = await f.Factory.CreateDbContextAsync();
            var version = await db.Deals.Where(x => x.Id == f.DealId).Select(x => x.Version).SingleAsync();
            var restart = await RestartAsync(f, root, scope);
            if (missingMarker)
                await db.DomainEvents.Where(x => x.AggregateId == f.DealId &&
                    x.EventType == "SyntheticExitProjectionPreparedV1").ExecuteDeleteAsync();
            else
            {
                var fixture = (await restart.Provider.FindAsync(scope, CancellationToken.None))!;
                restart.Provider.Dynamic = false;
                restart.Provider.Value = fixture with { Fees = fixture.Fees.Select(x => x with { FeeNumerator = "1" }).ToArray() };
            }
            await restart.Recovery.ReconcileAsync();
            Assert.Equal(1, restart.Status.Snapshot.QuarantinedCount);
            Assert.Equal(version, await db.Deals.Where(x => x.Id == f.DealId).Select(x => x.Version).SingleAsync());
            Assert.Equal(1, await db.FinancialSettlementReceipts.CountAsync(x => x.DealId == f.DealId &&
                x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0)] // fill persisted, B06 not yet posted
    [InlineData(1)] // B06 posted, successor receipt not yet written
    [InlineData(2)] // successor receipt written, projection not yet applied
    [InlineData(3)] // all committed, repeated recovery must not increment
    public async Task Recovery_replays_only_verified_pending_exit_boundaries(int cut)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-recovery-qa-{Guid.NewGuid():N}");
        try
        {
            var f = await CreateAsync(root);
            f.Fixtures.Dynamic = true;
            var now = DateTimeOffset.UtcNow;
            var partial = await f.Execution.ExecuteSyntheticExitAsync(f.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, 0.1m);
            var intent = Assert.IsType<Guid>(partial.IntentId);
            var scope = f.Journal.FindExistingRecovery(Assert.Single(f.Journal.ListStoredScopeKeys()))!.Intents[0].Scope;
            await using var db = await f.Factory.CreateDbContextAsync();
            var priorVersion = await db.Deals.Where(x => x.Id == f.DealId).Select(x => x.Version).SingleAsync();
            var firstReceipt = await db.FinancialSettlementReceipts.AsNoTracking().SingleAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1");
            var firstLinks = (await db.FinancialSettlementReceiptEvents.AsNoTracking().Where(x => x.ReceiptId == firstReceipt.Id)
                .Select(x => x.FinancialEventId).ToListAsync()).ToHashSet();
            var fill = Guid.NewGuid();
            Assert.Equal("EXIT_FILLED_HELD", (await f.Execution.ContinueSyntheticExitAsync(f.DealId, intent, fill, 0.15m, 111m)).State);
            var latest = await db.FinancialSettlementReceipts.AsNoTracking().SingleAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1" && x.Revision == 2);
            var newEvents = (await db.FinancialSettlementReceiptEvents.AsNoTracking().Where(x => x.ReceiptId == latest.Id)
                .Select(x => x.FinancialEventId).ToListAsync()).Where(x => !firstLinks.Contains(x)).ToArray();
            Assert.Single(newEvents);
            if (cut < 3)
            {
                // Rewind only the independently committed records for the chosen cut.
                await db.DomainEvents.Where(x => x.AggregateId == f.DealId &&
                    x.EventType == "SyntheticExitProjectionAppliedV1" && x.PayloadJson.Contains(fill.ToString())).ExecuteDeleteAsync();
                await db.Deals.Where(x => x.Id == f.DealId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version - 1));
                if (cut < 2)
                {
                    var guards = await SuspendDeleteGuardsAsync(db);
                    try
                    {
                        await db.FinancialSettlementReceiptEvents.Where(x => x.ReceiptId == latest.Id).ExecuteDeleteAsync();
                        await db.FinancialSettlementReceipts.Where(x => x.Id == latest.Id).ExecuteDeleteAsync();
                        if (cut == 0) await db.FinancialEvents.Where(x => newEvents.Contains(x.Id)).ExecuteDeleteAsync();
                    }
                    finally { await RestoreDeleteGuardsAsync(db, guards); }
                }
            }
            var restart = await RestartAsync(f, root, scope);
            Assert.Equal(0, restart.Status.Snapshot.QuarantinedCount);
            Assert.Equal(priorVersion + 1, await db.Deals.Where(x => x.Id == f.DealId).Select(x => x.Version).SingleAsync());
            Assert.Equal(2, await db.FinancialSettlementReceipts.CountAsync(x => x.DealId == f.DealId &&
                x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1"));
            await restart.Recovery.ReconcileAsync();
            Assert.Equal(0, restart.Status.Snapshot.QuarantinedCount);
            Assert.Equal(priorVersion + 1, await db.Deals.Where(x => x.Id == f.DealId).Select(x => x.Version).SingleAsync());
            foreach (var r in await f.CStore.ListCommittedReceiptsForDealAsync(scope.AccountId, f.DealId))
                Assert.Equal("HELD", (await f.CStore.ReadDispositionSnapshotAsync(r.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }

    private sealed class Fixture
    {
        public required Provider Fixtures { get; init; }
        public required OfflineBcdFinancialIntegrationService Integration { get; init; }
        public required Factory Factory { get; init; }
        public required ProductWorkspaceService Workspace { get; init; }
        public required SyntheticExecutionService Execution { get; init; }
        public required SyntheticRecoveryEngine Recovery { get; init; }
        public required SyntheticStartupReconciliation Status { get; init; }
        public required SqliteSyntheticCReservationStore CStore { get; init; }
        public required SqliteDcaIntentJournal Journal { get; init; }
        public required Guid DealId { get; init; }
    }

    private sealed class Provider : ISyntheticHostSettlementFixtureProvider
    {
        public SyntheticHostSettlementFixture? Value { get; set; }
        public SqliteDcaIntentJournal? Journal { get; set; }
        public bool Dynamic { get; set; }
        public Task<SyntheticHostSettlementFixture?> FindAsync(DcaExecutionScope scope, CancellationToken ct)
        {
            if (!Dynamic) return Task.FromResult(Value);
            var snapshot = Journal!.FindExistingRecovery(scope.Key);
            if (snapshot is null) return Task.FromResult<SyntheticHostSettlementFixture?>(null);
            return Task.FromResult<SyntheticHostSettlementFixture?>(new(scope.AccountId, scope.DealId,
                scope.Generation, "qa:explicit-zero-fees", "USDT",
                snapshot.Fills.Select(x => new SyntheticHostFeeFixture(x.EventId, "0", "1")).ToArray(),
                true, snapshot.Fills.Max(x => x.Sequence)));
        }
    }

    private static async Task<Fixture> CreateAsync(string root, bool withPolicy = true)
    {
        Directory.CreateDirectory(root);
        var factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "workspace.sqlite"), Pooling = false }.ToString()).Options);
        await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
        var accountId = Guid.NewGuid();
        var boundary = new LocalAccountBoundary(accountId, accountId.ToString("D"), "SYNTHETIC");
        var workspace = new ProductWorkspaceService(factory, boundary);
        var bot = await workspace.CreateBotAsync(new BotConfigurationRequest("Exit fixture", "BTCUSDT",
            "100", "25", 2, "Position", "FixedCoin", "5", "1", "1"));
        var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
        await cStore.InitializeAsync();
        var bStore = new DurableIntentStore(factory);
        var receiptRecovery = new IntentReceiptRecoveryService(bStore, cStore);
        var workflow = new OfflineBcdWorkflowService(bStore, cStore, receiptRecovery, enabled: true);
        var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, workflow, new FinancialEventStore(factory));
        var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
        var projection = new CoordinatorIntentProjection(journal, factory);
        var authority = new SyntheticExecutionAuthority(accountId, accountId.ToString("N"), "SYNTHETIC");
        var status = new SyntheticStartupReconciliation();
        var fixtures = new Provider { Journal = journal };
        var settlement = new SyntheticHostSettlementService(factory, journal, integration, fixtures);
        var recovery = new SyntheticRecoveryEngine(factory, boundary, authority, status, journal,
            bStore, projection, workflow, receiptRecovery, cStore, integration, settlement);
        await recovery.ReconcileAsync();
        var execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
            journal, projection, workflow, cStore, integration, status, recovery);
        var entry = await execution.ActivateEntryAsync(bot.Id);
        if (withPolicy)
            execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
                journal, projection, workflow, cStore, integration, status, recovery,
                new SyntheticExitFixturePolicy(entry.DealId, bot.ConfigurationVersion, 110m, 90m, TimeSpan.FromSeconds(2)),
                TimeProvider.System, settlement);
        return new Fixture { Fixtures = fixtures, Integration = integration, Factory = factory, Workspace = workspace, Execution = execution, Recovery = recovery,
            Status = status, CStore = cStore, Journal = journal, DealId = entry.DealId };
    }



    private static async Task<(SyntheticExecutionService Execution, SyntheticRecoveryEngine Recovery,
        SyntheticHostSettlementService Settlement, SqliteDcaIntentJournal Journal, Provider Provider,
        SyntheticStartupReconciliation Status)> RestartAsync(Fixture f, string root, DcaExecutionScope scope)
    {
        var boundary = new LocalAccountBoundary(scope.AccountId, scope.AccountId.ToString("D"), "SYNTHETIC");
        var authority = new SyntheticExecutionAuthority(scope.AccountId, scope.AccountId.ToString("N"), "SYNTHETIC");
        var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
        var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
        await cStore.InitializeAsync();
        var bStore = new DurableIntentStore(f.Factory);
        var receiptRecovery = new IntentReceiptRecoveryService(bStore, cStore);
        var workflow = new OfflineBcdWorkflowService(bStore, cStore, receiptRecovery, enabled: true);
        var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, workflow, new FinancialEventStore(f.Factory));
        var provider = new Provider { Journal = journal, Dynamic = true };
        var settlement = new SyntheticHostSettlementService(f.Factory, journal, integration, provider);
        var status = new SyntheticStartupReconciliation();
        var projection = new CoordinatorIntentProjection(journal, f.Factory);
        var recovery = new SyntheticRecoveryEngine(f.Factory, boundary, authority, status, journal,
            bStore, projection, workflow, receiptRecovery, cStore, integration, settlement);
        await recovery.ReconcileAsync();
        await using var db = await f.Factory.CreateDbContextAsync();
        var deal = await db.Deals.AsNoTracking().SingleAsync(x => x.Id == f.DealId);
        var execution = new SyntheticExecutionService(f.Factory, f.Workspace, boundary, authority,
            journal, projection, workflow, cStore, integration, status, recovery,
            new SyntheticExitFixturePolicy(f.DealId, deal.ConfigurationVersion, 110m, 90m, TimeSpan.FromSeconds(2)),
            TimeProvider.System, settlement);
        return (execution, recovery, settlement, journal, provider, status);
    }

    [Fact]
    public async Task Partial_then_full_preserves_prior_receipt_and_replays_after_restart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-continuation-qa-{Guid.NewGuid():N}");
        try
        {
            var f = await CreateAsync(root);
            f.Fixtures.Dynamic = true;
            var now = DateTimeOffset.UtcNow;
            var partial = await f.Execution.ExecuteSyntheticExitAsync(f.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, 0.1m);
            Assert.Equal("EXIT_PARTIAL_HELD", partial.State);
            var first = f.Journal.FindExistingRecovery(Assert.Single(f.Journal.ListStoredScopeKeys()))!;
            var scope = first.Intents[0].Scope;
            var intentId = Assert.IsType<Guid>(partial.IntentId);
            await using var db = await f.Factory.CreateDbContextAsync();
            var old = await db.FinancialSettlementReceipts.AsNoTracking().SingleAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1");
            var oldLinks = await db.FinancialSettlementReceiptEvents.AsNoTracking()
                .Where(x => x.ReceiptId == old.Id).Select(x => x.FinancialEventId).ToListAsync();
            var restarted = await RestartAsync(f, root, scope);
            var originalFixture = (await restarted.Provider.FindAsync(scope, CancellationToken.None))!;
            var changedFixture = originalFixture with {
                Fees = originalFixture.Fees.Select(x => x with { FeeNumerator = "1" }).ToArray() };
            var changed = await restarted.Settlement.SettleAsync(scope, changedFixture);
            Assert.Equal(FinancialSettlementDisposition.Conflict, changed.Disposition);
            Assert.Equal(old.ReceiptDigest, changed.ReceiptDigest);
            Assert.Equal(1, await db.FinancialSettlementReceipts.CountAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1"));
            restarted.Provider.Dynamic = false;
            restarted.Provider.Value = changedFixture;
            var blocked = await restarted.Execution.ContinueSyntheticExitAsync(f.DealId, intentId, Guid.NewGuid(), 0.15m, 111m);
            Assert.Equal("CONTINUATION_RECEIPT_HELD", blocked.State);
            Assert.Equal(2, restarted.Journal.FindExistingRecovery(scope.Key)!.Fills.Count);
            restarted.Provider.Value = null;
            restarted.Provider.Dynamic = true;
            var overfill = await restarted.Execution.ContinueSyntheticExitAsync(f.DealId, intentId, Guid.NewGuid(), 0.16m, 111m);
            Assert.Equal("CONTINUATION_HELD", overfill.State);
            Assert.Equal(2, restarted.Journal.FindExistingRecovery(scope.Key)!.Fills.Count);
            var fillId = Guid.NewGuid();
            var full = await restarted.Execution.ContinueSyntheticExitAsync(f.DealId, intentId, fillId, 0.15m, 111m);
            Assert.Equal("EXIT_FILLED_HELD", full.State);
            var rows = await db.FinancialSettlementReceipts.AsNoTracking().Where(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1")
                .OrderBy(x => x.Revision).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal(old.Id, rows[0].Id);
            Assert.Equal(old.CanonicalReceiptJson, rows[0].CanonicalReceiptJson);
            Assert.Equal(old.ReceiptDigest, rows[0].ReceiptDigest);
            Assert.True(oldLinks.ToHashSet().SetEquals(await db.FinancialSettlementReceiptEvents.AsNoTracking()
                .Where(x => x.ReceiptId == old.Id).Select(x => x.FinancialEventId).ToListAsync()));
            Assert.Contains(old.ReceiptDigest, rows[1].CanonicalReceiptJson);
            var current = restarted.Journal.FindExistingRecovery(scope.Key)!;
            Assert.Equal(0m, current.ExposureQuantity);
            Assert.Single(current.Intents, x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss);
            Assert.Equal(3, current.Fills.Count);
            var replay = await restarted.Execution.ContinueSyntheticExitAsync(f.DealId, intentId, fillId, 0.15m, 111m);
            Assert.Equal(intentId, replay.IntentId);
            var conflict = await restarted.Execution.ContinueSyntheticExitAsync(f.DealId, intentId, fillId, 0.14m, 111m);
            Assert.NotEqual("EXIT_FILLED_HELD", conflict.State);
            var wrongIntent = await restarted.Execution.ContinueSyntheticExitAsync(f.DealId, Guid.NewGuid(), Guid.NewGuid(), 0.01m, 111m);
            Assert.NotEqual("EXIT_FILLED_HELD", wrongIntent.State);
            var afterRestart = await RestartAsync(f, root, scope);
            var settled = await afterRestart.Settlement.SettleConfiguredAsync(scope);
            Assert.Equal(FinancialSettlementDisposition.ExactReplay, settled!.Disposition);
            Assert.Equal(rows[1].ReceiptDigest, settled.ReceiptDigest);
            Assert.Equal(2, await db.FinancialSettlementReceipts.CountAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1"));
            var reservations = await f.CStore.ListCommittedReceiptsForDealAsync(scope.AccountId, f.DealId);
            Assert.NotEmpty(reservations);
            foreach (var r in reservations)
                Assert.Equal("HELD", (await f.CStore.ReadDispositionSnapshotAsync(r.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Exit_read_accepts_only_independently_validated_host_receipt_prefix()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-read-prefix-{Guid.NewGuid():N}");
        try
        {
            var f = await CreateAsync(root);
            f.Fixtures.Dynamic = true;
            var now = DateTimeOffset.UtcNow;
            var partial = await f.Execution.ExecuteSyntheticExitAsync(f.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, 0.1m);
            Assert.Equal("EXIT_PARTIAL_HELD", partial.State);
            var scope = f.Journal.FindExistingRecovery(Assert.Single(f.Journal.ListStoredScopeKeys()))!.Intents[0].Scope;
            var valid = await f.Execution.ReadSyntheticExitAsync(f.DealId);
            Assert.True(valid.Complete, valid.UnavailableReason);
            Assert.Equal("HELD", valid.ReservationDisposition);
            Assert.False(valid.ReleaseAuthority);

            var fixture = (await f.Fixtures.FindAsync(scope, CancellationToken.None))!;
            f.Fixtures.Dynamic = false;
            f.Fixtures.Value = fixture with {
                Fees = fixture.Fees.Select(x => x with { FeeNumerator = "1" }).ToArray() };
            await using var db = await f.Factory.CreateDbContextAsync();
            var before = await db.FinancialSettlementReceipts.CountAsync(x => x.DealId == f.DealId);
            var invalid = await f.Execution.ReadSyntheticExitAsync(f.DealId);
            Assert.False(invalid.Complete);
            Assert.Equal("B06_EXIT_EVIDENCE_INCOMPLETE_OR_CONFLICTING", invalid.UnavailableReason);
            Assert.False(invalid.ReleaseAuthority);
            Assert.Equal(before, await db.FinancialSettlementReceipts.CountAsync(x => x.DealId == f.DealId));
            foreach (var receipt in await f.CStore.ListCommittedReceiptsForDealAsync(scope.AccountId, f.DealId))
                Assert.Equal("HELD", (await f.CStore.ReadDispositionSnapshotAsync(receipt.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}
