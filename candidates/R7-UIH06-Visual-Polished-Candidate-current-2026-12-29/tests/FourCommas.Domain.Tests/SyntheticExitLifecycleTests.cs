using FourCommas.Domain.Trading;
using FourCommas.Host;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Domain.Tests;

public sealed class SyntheticExitLifecycleTests
{
    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }

    private sealed class Fixture
    {
        public required Factory Factory { get; init; }
        public required ProductWorkspaceService Workspace { get; init; }
        public required SyntheticExecutionService Execution { get; init; }
        public required SyntheticRecoveryEngine Recovery { get; init; }
        public required SyntheticStartupReconciliation Status { get; init; }
        public required SqliteSyntheticCReservationStore CStore { get; init; }
        public required SqliteDcaIntentJournal Journal { get; init; }
        public required Guid DealId { get; init; }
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
        var recovery = new SyntheticRecoveryEngine(factory, boundary, authority, status, journal,
            bStore, projection, workflow, receiptRecovery, cStore, integration);
        await recovery.ReconcileAsync();
        var execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
            journal, projection, workflow, cStore, integration, status, recovery);
        var entry = await execution.ActivateEntryAsync(bot.Id);
        if (withPolicy)
            execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
                journal, projection, workflow, cStore, integration, status, recovery,
                new SyntheticExitFixturePolicy(entry.DealId, bot.ConfigurationVersion, 110m, 90m, TimeSpan.FromSeconds(2)),
                TimeProvider.System);
        return new Fixture { Factory = factory, Workspace = workspace, Execution = execution, Recovery = recovery,
            Status = status, CStore = cStore, Journal = journal, DealId = entry.DealId };
    }

    [Fact]
    public async Task Invalid_and_nontriggering_quotes_do_not_change_financial_or_reservation_state()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var before = (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray();
            var now = DateTimeOffset.UtcNow;
            var invalid = await fixture.Execution.EvaluateSyntheticExitAsync(fixture.DealId, null, 100m, now, 1, 0,
                now, TimeSpan.FromSeconds(2), 110m, 90m);
            var quiet = await fixture.Execution.EvaluateSyntheticExitAsync(fixture.DealId, 99m, 100m, now, 2, 1,
                now, TimeSpan.FromSeconds(2), 110m, 90m);
            Assert.Equal("QUOTE_OR_LEVEL_HELD", invalid.State);
            Assert.Equal("NO_TRIGGER", quiet.State);
            await fixture.Recovery.ReconcileAsync();
            var after = (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray();
            Assert.Equal(before, after);
            await using var db = await fixture.Factory.CreateDbContextAsync();
            var accountId = (await db.Deals.SingleAsync(x => x.Id == fixture.DealId)).AccountId;
            var receipts = await fixture.CStore.ListCommittedReceiptsForDealAsync(
                accountId,
                fixture.DealId);
            Assert.Single(receipts);
            var disposition = await fixture.CStore.ReadDispositionSnapshotAsync(receipts[0].OperationId);
            Assert.Equal("HELD", disposition?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Concurrent_same_quote_evaluations_preserve_single_position_and_held_reservation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                fixture.Execution.EvaluateSyntheticExitAsync(fixture.DealId, 111m, 112m, now, 1, 0,
                    now, TimeSpan.FromSeconds(2), 110m, 90m)));
            Assert.All(results, x => Assert.Equal("TakeProfit", x.Role));
            Assert.All(results, x => Assert.Equal(0.25m, x.RemainingQuantity));
            await fixture.Recovery.ReconcileAsync();
            await using var db = await fixture.Factory.CreateDbContextAsync();
            var deal = await db.Deals.SingleAsync(x => x.Id == fixture.DealId);
            var receipts = await fixture.CStore.ListCommittedReceiptsForDealAsync(deal.AccountId, fixture.DealId);
            foreach (var receipt in receipts)
                Assert.Equal("HELD", (await fixture.CStore.ReadDispositionSnapshotAsync(receipt.OperationId))?.CurrentStatus);
            Assert.NotEmpty(receipts);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exit_posts_gross_evidence_once_and_recovery_keeps_reservations_held(bool partial)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var fill = partial ? 0.1m : (decimal?)null;
            var result = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, fill);
            Assert.Equal(partial ? "EXIT_PARTIAL_HELD" : "EXIT_FILLED_HELD", result.State);
            Assert.Equal("TakeProfit", result.Role);
            Assert.Equal(partial ? 0.15m : 0m, result.RemainingQuantity);
            var events = (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray();
            await fixture.Recovery.ReconcileAsync();
            await fixture.Recovery.ReconcileAsync();
            var after = (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray();
            Assert.Equal(events, after);
            var retry = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, fill);
            Assert.Equal("EXIT_REPLAY_HELD", retry.State);
            Assert.Equal(result.IntentId, retry.IntentId);
            var sibling = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 80m, 81m,
                now, 2, 1, now, TimeSpan.FromSeconds(2), 110m, 90m);
            Assert.Equal("EXIT_CONFLICT_HELD", sibling.State);
            Assert.Equal(events, (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray());
            var snapshot = fixture.Journal.FindExistingRecovery(Assert.Single(fixture.Journal.ListStoredScopeKeys()));
            Assert.NotNull(snapshot);
            Assert.Equal(partial ? 0.15m : 0m, snapshot!.ExposureQuantity);
            Assert.Single(snapshot.Intents, x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss);
            if (partial)
            {
                var averagingFailure = await Record.ExceptionAsync(() => fixture.Execution.ExecuteAveragingOrderAsync(fixture.DealId, 1));
                Assert.NotNull(averagingFailure);
            }
            await using var db = await fixture.Factory.CreateDbContextAsync();
            var deal = await db.Deals.SingleAsync(x => x.Id == fixture.DealId);
            var receipts = await fixture.CStore.ListCommittedReceiptsForDealAsync(deal.AccountId, fixture.DealId);
            Assert.NotEmpty(receipts);
            foreach (var receipt in receipts)
                Assert.Equal("HELD", (await fixture.CStore.ReadDispositionSnapshotAsync(receipt.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Concurrent_exit_requests_create_at_most_one_exit()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                    now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m)));
            Assert.Single(results, x => x.State == "EXIT_FILLED_HELD");
            await fixture.Recovery.ReconcileAsync();
            var keys = fixture.Journal.ListStoredScopeKeys();
            var snapshot = fixture.Journal.FindExistingRecovery(Assert.Single(keys));
            Assert.NotNull(snapshot);
            Assert.Single(snapshot!.Intents, x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Over_exit_is_rejected_before_intent_or_financial_mutation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var result = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, 0.26m);
            Assert.Equal("QUANTITY_HELD", result.State);
            var snapshot = fixture.Journal.FindExistingRecovery(Assert.Single(fixture.Journal.ListStoredScopeKeys()));
            Assert.NotNull(snapshot);
            Assert.DoesNotContain(snapshot!.Intents, x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss);
            Assert.Equal(0.25m, snapshot.ExposureQuantity);
            Assert.Equal(6, (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId)).Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Durable_quote_cursor_rejects_reversal_and_policy_change_after_reconciliation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var first = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 99m, 100m,
                now, 2, 0, now, TimeSpan.FromSeconds(2), 110m, 90m);
            Assert.Equal("NO_TRIGGER", first.State);
            await fixture.Recovery.ReconcileAsync();
            var reversed = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m);
            Assert.Equal("QUOTE_OR_LEVEL_HELD", reversed.State);
            var changed = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 3, 0, now, TimeSpan.FromSeconds(2), 111m, 90m);
            Assert.Equal("POLICY_HELD", changed.State);
            Assert.Equal(6, (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId)).Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Missing_policy_and_changed_levels_age_or_clock_cannot_authorize_exit()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        var absentRoot = root + "-absent";
        try
        {
            var absent = await CreateAsync(absentRoot, withPolicy: false);
            var now = DateTimeOffset.UtcNow;
            var noPolicy = await absent.Execution.ExecuteSyntheticExitAsync(absent.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m);
            Assert.Null(noPolicy.IntentId);
            var fixture = await CreateAsync(root);
            var changedLevel = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 111m, 90m);
            var changedAge = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromHours(1), 110m, 90m);
            var forgedClock = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now.AddHours(-1), 1, 0, now.AddHours(-1), TimeSpan.FromSeconds(2), 110m, 90m);
            Assert.Null(changedLevel.IntentId);
            Assert.Null(changedAge.IntentId);
            Assert.Null(forgedClock.IntentId);
            Assert.Equal(6, (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId)).Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(absentRoot)) Directory.Delete(absentRoot, true);
        }
    }

    [Fact]
    public async Task Scoped_exit_read_model_binds_fills_quote_revision_and_keeps_release_authority_false()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            var executed = await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 111m, 112m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m, 0.1m);
            var read = await fixture.Execution.ReadSyntheticExitAsync(fixture.DealId);
            Assert.Equal("EXIT_PARTIAL_HELD", executed.State);
            Assert.True(read.Complete, read.UnavailableReason);
            Assert.Equal("FRESH", read.Freshness);
            Assert.Equal("SYNTHETIC", read.Environment);
            Assert.Equal(fixture.DealId, read.DealId);
            Assert.Equal("TakeProfit", read.Role);
            Assert.Equal(1, read.ExitOrdinal);
            Assert.Equal(0.25m, read.FrozenQuantity);
            Assert.Equal(0.1m, read.CumulativeFilledQuantity);
            Assert.Equal(0.15m, read.ResidualQuantity);
            Assert.Single(read.Fills);
            Assert.NotNull(read.QuoteIdentity);
            Assert.NotNull(read.PayloadDigest);
            Assert.Equal("HELD", read.ReservationDisposition);
            Assert.False(read.TerminalFlatAuthority);
            Assert.False(read.ReleaseAuthority);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("{\"decision\":\"None\"}")]
    [InlineData("[]")]
    [InlineData("{\"decision\":\"None\",\"scopeKey\":7}")]
    [InlineData("{\"decision\":\"None\",\"scopeKey\":\"scope\",\"sequence\":\"bad\"}")]
    public async Task Malformed_valid_digest_quote_returns_unavailable_without_mutation(string malformed)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-exit-fixture-{Guid.NewGuid():N}");
        try
        {
            var fixture = await CreateAsync(root);
            var now = DateTimeOffset.UtcNow;
            await fixture.Execution.ExecuteSyntheticExitAsync(fixture.DealId, 99m, 100m,
                now, 1, 0, now, TimeSpan.FromSeconds(2), 110m, 90m);
            var eventsBefore = (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray();
            var snapshotBefore = fixture.Journal.FindExistingRecovery(
                Assert.Single(fixture.Journal.ListStoredScopeKeys()));
            Assert.NotNull(snapshotBefore);
            await using var db = await fixture.Factory.CreateDbContextAsync();
            var quote = await db.DomainEvents.SingleAsync(x => x.AggregateId == fixture.DealId &&
                x.EventType == "SyntheticExitQuoteV1");
            var cursor = System.Text.Json.Nodes.JsonNode.Parse(quote.PayloadJson)!;
            cursor["Payload"] = malformed;
            cursor["Digest"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(malformed))).ToLowerInvariant();
            quote.PayloadJson = cursor.ToJsonString();
            await db.SaveChangesAsync();

            var read = await fixture.Execution.ReadSyntheticExitAsync(fixture.DealId);
            Assert.False(read.Complete);
            Assert.Equal("UNAVAILABLE", read.State);
            Assert.False(read.ReleaseAuthority);
            Assert.Equal(eventsBefore, (await fixture.Workspace.ListFinancialEventsAsync(fixture.DealId))
                .Select(x => x.EventIdentity).Order().ToArray());
            var snapshotAfter = fixture.Journal.FindExistingRecovery(
                Assert.Single(fixture.Journal.ListStoredScopeKeys()));
            Assert.NotNull(snapshotAfter);
            Assert.Equal(snapshotBefore!.Intents.Select(x => x.Intent.Id).Order(),
                snapshotAfter!.Intents.Select(x => x.Intent.Id).Order());
            var deal = await db.Deals.AsNoTracking().SingleAsync(x => x.Id == fixture.DealId);
            var receipt = Assert.Single(await fixture.CStore.ListCommittedReceiptsForDealAsync(
                deal.AccountId, fixture.DealId));
            Assert.Equal("HELD", (await fixture.CStore.ReadDispositionSnapshotAsync(receipt.OperationId))?.CurrentStatus);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}
