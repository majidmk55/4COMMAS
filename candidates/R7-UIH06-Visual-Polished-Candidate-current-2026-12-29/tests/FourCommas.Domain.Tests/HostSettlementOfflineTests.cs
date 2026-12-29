using FourCommas.Domain.Trading;
using FourCommas.Host;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Domain.Tests;

public sealed class HostSettlementOfflineTests
{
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


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scoped_host_settlement_requires_explicit_complete_fixture_and_replays(bool partial)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-host-qa-{Guid.NewGuid():N}");
        try
        {
            var f = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var exit = await f.Execution.ExecuteSyntheticExitAsync(f.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, partial ? 0.1m : null);
            var snapshot = f.Journal.FindExistingRecovery(Assert.Single(f.Journal.ListStoredScopeKeys()))!;
            var scope = snapshot.Intents[0].Scope;
            var service = new SyntheticHostSettlementService(f.Factory, f.Journal, f.Integration, f.Fixtures);
            var fixture = new SyntheticHostSettlementFixture(scope.AccountId, scope.DealId, scope.Generation,
                "qa:explicit-zero-fees", "USDT", snapshot.Fills.Select(x =>
                    new SyntheticHostFeeFixture(x.EventId, "0", "1")).ToArray(), true,
                snapshot.Fills.Max(x => x.Sequence));
            Assert.Null(await service.SettleConfiguredAsync(scope));
            f.Fixtures.Value = fixture with { FundingHistoryComplete = false };
            var invalid = await service.SettleConfiguredAsync(scope);
            Assert.Equal(FinancialSettlementDisposition.Blocked, invalid!.Disposition);
            f.Fixtures.Value = fixture with { Fees = fixture.Fees.Take(1).ToArray() };
            Assert.Equal(FinancialSettlementDisposition.Blocked, (await service.SettleConfiguredAsync(scope))!.Disposition);
            f.Fixtures.Value = fixture with { Fees = fixture.Fees.Select(x => x with { FeeDenominator = "0" }).ToArray() };
            Assert.Equal(FinancialSettlementDisposition.Blocked, (await service.SettleConfiguredAsync(scope))!.Disposition);
            f.Fixtures.Value = fixture;
            var result = (await service.SettleConfiguredAsync(scope))!;
            Assert.Equal(FinancialSettlementDisposition.Created, result.Disposition);
            Assert.Equal(partial ? "3/20" : "0/1", result.Totals["remainingQuantity"]);
            var replay = await service.SettleAsync(scope, fixture);
            Assert.Equal(FinancialSettlementDisposition.ExactReplay, replay.Disposition);
            Assert.Equal(result.ReceiptDigest, replay.ReceiptDigest);
            var conflict = await service.SettleAsync(scope, fixture with { FixtureReference = "changed" });
            Assert.Equal(FinancialSettlementDisposition.Conflict, conflict.Disposition);
            f.Fixtures.Value = fixture with { Fees = fixture.Fees.Select(x => x with { FeeNumerator = "1" }).ToArray() };
            Assert.Equal(FinancialSettlementDisposition.Conflict, (await service.SettleConfiguredAsync(scope))!.Disposition);
            f.Fixtures.Value = fixture;
            await f.Recovery.ReconcileAsync();
            await f.Recovery.ReconcileAsync();
            Assert.Equal(result.ReceiptDigest, (await service.SettleConfiguredAsync(scope))!.ReceiptDigest);
            Assert.DoesNotContain(f.Status.Snapshot.Items, x => x.DealId == f.DealId && x.Classification.Contains("QUARANTINED"));
            await using var db = await f.Factory.CreateDbContextAsync();
            Assert.Equal(1, await db.FinancialSettlementReceipts.CountAsync(x => x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1"));
            var hostReceipt = await db.FinancialSettlementReceipts.SingleAsync(x => x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1");
            var linked = await db.FinancialSettlementReceiptEvents.Where(x => x.ReceiptId == hostReceipt.Id).Select(x => x.FinancialEventId).ToListAsync();
            var eventIds = await db.FinancialEvents.Where(x => x.DealId == f.DealId).Select(x => x.Id).ToListAsync();
            Assert.True(linked.ToHashSet().SetEquals(eventIds));
            var deal = await db.Deals.SingleAsync(x => x.Id == f.DealId);
            var receipts = await f.CStore.ListCommittedReceiptsForDealAsync(deal.AccountId, f.DealId);
            Assert.NotEmpty(receipts);
            foreach (var receipt in receipts)
                Assert.Equal("HELD", (await f.CStore.ReadDispositionSnapshotAsync(receipt.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configured_exit_persists_receipt_before_return_and_recovery_replays(bool partial)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-host-e2e-{Guid.NewGuid():N}");
        try
        {
            var f = await CreateAsync(root);
            f.Fixtures.Dynamic = true;
            var now = DateTimeOffset.UtcNow;
            var exit = await f.Execution.ExecuteSyntheticExitAsync(f.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, partial ? 0.1m : null);
            Assert.Equal(partial ? "EXIT_PARTIAL_HELD" : "EXIT_FILLED_HELD", exit.State);
            await using var db = await f.Factory.CreateDbContextAsync();
            var receipt = await db.FinancialSettlementReceipts.SingleAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1");
            var snapshot = f.Journal.FindExistingRecovery(Assert.Single(f.Journal.ListStoredScopeKeys()))!;
            var service = new SyntheticHostSettlementService(f.Factory, f.Journal, f.Integration, f.Fixtures);
            var replay = (await service.SettleConfiguredAsync(snapshot.Intents[0].Scope))!;
            Assert.Equal(FinancialSettlementDisposition.ExactReplay, replay.Disposition);
            Assert.Equal(receipt.ReceiptDigest, replay.ReceiptDigest);
            await f.Recovery.ReconcileAsync();
            Assert.DoesNotContain(f.Status.Snapshot.Items, x => x.DealId == f.DealId && x.Classification.Contains("QUARANTINED"));
            Assert.Equal(1, await db.FinancialSettlementReceipts.CountAsync(x =>
                x.DealId == f.DealId && x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1"));
            var receipts = await f.CStore.ListCommittedReceiptsForDealAsync(snapshot.Intents[0].Scope.AccountId, f.DealId);
            Assert.NotEmpty(receipts);
            foreach (var held in receipts)
                Assert.Equal("HELD", (await f.CStore.ReadDispositionSnapshotAsync(held.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}



