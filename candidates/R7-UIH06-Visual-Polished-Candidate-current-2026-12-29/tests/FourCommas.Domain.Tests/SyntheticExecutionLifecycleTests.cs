using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Host;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Domain.Tests;

public sealed class SyntheticExecutionLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Averaging_progress_hides_malformed_or_noncanonical_deal_configuration(bool malformed)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r7-progress-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fixture = await CreatePendingRecoveryFixtureAsync(root, "Averaging progress");
            await fixture.Engine.ReconcileAsync();
            Assert.True(fixture.Status.Snapshot.MutationsAllowed);
            Assert.Equal("POSITION_VERIFIED", (await fixture.Execution.ReadAveragingProgressAsync(fixture.DealId)).State);

            await using (var db = fixture.Factory.CreateDbContext())
            {
                var deal = await db.Deals.SingleAsync(x => x.Id == fixture.DealId);
                deal.ConfigurationSnapshotJson = malformed ? "{broken" : " " + deal.ConfigurationSnapshotJson;
                await db.SaveChangesAsync();
            }

            var progress = await fixture.Execution.ReadAveragingProgressAsync(fixture.DealId);
            Assert.Equal("ORDER_EVIDENCE_UNAVAILABLE", progress.State);
            Assert.Null(progress.PositionQuantity);
            Assert.Null(progress.NextAveragingOrder);
            var response = await fixture.Execution.GetAveragingProgressAsync(fixture.DealId, CancellationToken.None);
            Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(response).StatusCode);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Recovery_preserves_unknown_and_replays_filled_safety_orders(bool fillSafetyOrder,
        bool conflictLaterFill)
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r7-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fixture = await CreatePendingRecoveryFixtureAsync(root, "Safety order recovery");
            await fixture.Engine.ReconcileAsync();
            var scopeKey = Assert.Single(fixture.Journal.ListStoredScopeKeys());
            var entry = Assert.Single(fixture.Journal.FindExistingRecovery(scopeKey)!.Intents);
            var scope = entry.Scope;
            var authority = new SyntheticExecutionAuthority(fixture.AccountId, fixture.AccountId.ToString("N"), "SYNTHETIC");
            var admission = authority.AdmitEntry(scope, "100");
            Assert.True(admission.Admitted);
            var coordinator = new DcaOrderCoordinator(scope, fixture.Journal, new NoopSink(),
                new RejectClosureValidator(), () => DateTimeOffset.UtcNow);
            var current = fixture.Journal.FindExistingRecovery(scopeKey)!;
            var safety = coordinator.CreateIntent(new DcaOrderCommand(scope, coordinator.Version,
                current.Sequence + 1, Guid.NewGuid(), OrderIntentKind.Averaging, 1, 2, admission.BaseQuantity,
                RequestedAmountUnit.VerifiedBaseQuantity, $"r7:{fixture.DealId:N}:averaging:1",
                new DcaNumericEvidence(true, true, admission.BaseQuantity, admission.ObservedAtUtc, "test-averaging-admission"),
                RiskV2: admission.RiskContract));
            Assert.Equal(DcaCoordinatorDecision.Accepted, safety.Decision);
            var safetyId = Assert.IsType<Guid>(safety.IntentId);
            var operationId = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"r3.3-operation|{safetyId:N}")).AsSpan(0, 16));
            if (fillSafetyOrder)
            {
                var projection = new CoordinatorIntentProjection(fixture.Journal, fixture.Factory);
                Assert.Equal(CoordinatorProjectionStatus.Projected, (await projection.ReconcileAsync(scopeKey, safetyId)).Status);
                var bStore = new DurableIntentStore(fixture.Factory);
                var receiptRecovery = new IntentReceiptRecoveryService(bStore, fixture.CStore);
                var workflow = new OfflineBcdWorkflowService(bStore, fixture.CStore, receiptRecovery, enabled: true);
                var capacity = await fixture.CStore.GetSnapshotAsync();
                var durableSafety = coordinator.Intents.Single(x => x.Intent.Id == safetyId);
                var canonicalDInput = $"r3.3|quote-notional-normalization|100|USDT|risk:{admission.RiskContract!.Digest}";
                var dResultJson = JsonSerializer.Serialize(new DResultEnvelopeV1(1, "ExactResult",
                    OfflineDResultAdapter.ComputeInputDigest(canonicalDInput), "100", "1", true));
                var decisionDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(dResultJson))).ToLowerInvariant();
                var request = new BcReservationReceiptRequestV1(new BcReservationReceiptScopeV1(scope.AccountId,
                    scope.Environment, scope.DealId, scope.Generation, scope.Strategy.Version, safetyId,
                    durableSafety.Intent.IdempotencyKey), operationId, "100", "1", capacity.Version,
                    $"r3.3-{admission.SnapshotDigest[..20]}", admission.SnapshotDigest, 1, scope.Strategy.Version,
                    decisionDigest);
                _ = await workflow.ReserveAndBindAsync(safetyId, 1, request, dResultJson, canonicalDInput);
            }
            Assert.Equal(DcaCoordinatorDecision.Accepted, coordinator.ClaimDispatch(safetyId, coordinator.Version).Decision);
            if (fillSafetyOrder)
            {
                var now = DateTimeOffset.UtcNow;
                Assert.Equal(DcaCoordinatorDecision.Accepted, coordinator.ObserveAcknowledgement(scope,
                    DcaObservationSource.LocalSynthetic, now, Guid.NewGuid(), current.Sequence + 2, coordinator.Version,
                    safetyId, "safety-ack").Decision);
                foreach (var index in Enumerable.Range(0, 2))
                    Assert.Equal(DcaCoordinatorDecision.Accepted, coordinator.ApplyFill(new DcaFillObservation(scope,
                        DcaObservationSource.LocalSynthetic, $"safety-fill-{index}", now, Guid.NewGuid(),
                        current.Sequence + 3 + index, coordinator.Version, safetyId, $"venue-safety-fill-{index}", 0.5m,
                        RequestedAmountUnit.VerifiedBaseQuantity, 100m, now, index == 1)).Decision);
            }

            if (conflictLaterFill)
            {
                var bStore = new DurableIntentStore(fixture.Factory);
                var receiptRecovery = new IntentReceiptRecoveryService(bStore, fixture.CStore);
                var workflow = new OfflineBcdWorkflowService(bStore, fixture.CStore, receiptRecovery, enabled: true);
                var integration = new OfflineBcdFinancialIntegrationService(bStore, fixture.CStore, workflow,
                    new FinancialEventStore(fixture.Factory));
                var filledOrder = fixture.Journal.FindExistingRecovery(scopeKey)!.Intents.Single(x =>
                    x.Intent.Id == safetyId);
                var posted = await integration.ReplayFilledAveragingOrdersAsync(fixture.Journal, scope, [filledOrder]);
                Assert.Equal(2, posted.Count);
                await using var corruptDb = fixture.Factory.CreateDbContext();
                await corruptDb.Database.ExecuteSqlRawAsync("DROP TRIGGER TR_financial_events_no_update");
                await corruptDb.Database.ExecuteSqlRawAsync("DROP TRIGGER TR_financial_events_no_delete");
                var first = await corruptDb.FinancialEvents.SingleAsync(x => x.Id == posted[0].EventId);
                var later = await corruptDb.FinancialEvents.SingleAsync(x => x.Id == posted[1].EventId);
                corruptDb.FinancialEvents.Remove(first);
                later.PayloadDigest = new string('0', 64);
                await corruptDb.SaveChangesAsync();
            }

            await fixture.Engine.ReconcileAsync();
            var replayAccepted = fillSafetyOrder && !conflictLaterFill;
            Assert.Equal(replayAccepted ? 1 : 0, fixture.Status.Snapshot.RecoveredCount);
            await fixture.Engine.ReconcileAsync();

            var held = Assert.Single(fixture.Status.Snapshot.Items);
            Assert.Equal(conflictLaterFill ? "INCONSISTENT_QUARANTINED" :
                fillSafetyOrder ? "COMPLETED" : "UNKNOWN_HELD", held.Classification);
            if (!fillSafetyOrder) Assert.Equal(safetyId, held.IntentId);
            Assert.Equal(replayAccepted, fixture.Status.Snapshot.MutationsAllowed);
            Assert.Equal(0, fixture.Status.Snapshot.RecoveredCount);
            await using var db = fixture.Factory.CreateDbContext();
            Assert.Equal(fillSafetyOrder ? 2 : 1, await db.OrderIntents.CountAsync());
            Assert.Equal(!fillSafetyOrder ? 6 : conflictLaterFill ? 7 : 8, await db.FinancialEvents.CountAsync());
            Assert.Empty(await db.FinancialEventConflicts.ToListAsync());
            Assert.Single(await db.FinancialSettlementReceipts.ToListAsync());
            Assert.Equal(fillSafetyOrder ? DcaCoordinatedOrderState.Filled : DcaCoordinatedOrderState.Unknown,
                fixture.Journal.FindExistingRecovery(scopeKey)!.Intents.Single(x => x.Intent.Id == safetyId).State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Host_entry_runs_through_numeric_risk_coordinator_w5_c_b06_settlement_and_restart_readback()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r33-lifecycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "workspace.sqlite"), Pooling = false }.ToString())
                .Options);
            await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
            var accountId = Guid.NewGuid();
            var boundary = new LocalAccountBoundary(accountId, accountId.ToString("D"), "SYNTHETIC");
            var workspace = new ProductWorkspaceService(factory, boundary);
            var bot = await workspace.CreateBotAsync(new BotConfigurationRequest("Lifecycle synthetic", "BTCUSDT",
                "100", "25", 2, "Position", "FixedCoin", "5", "1", "1"));
            var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
            await cStore.InitializeAsync();
            var bStore = new DurableIntentStore(factory);
            var recovery = new IntentReceiptRecoveryService(bStore, cStore);
            var bcdWorkflow = new OfflineBcdWorkflowService(bStore, cStore, recovery, enabled: true);
            var financialStore = new FinancialEventStore(factory);
            var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, bcdWorkflow, financialStore);
            var journalPath = Path.Combine(root, "coordinator.sqlite");
            var journal = new SqliteDcaIntentJournal(journalPath);
            var projection = new CoordinatorIntentProjection(journal, factory);
            var authority = new SyntheticExecutionAuthority(accountId, accountId.ToString("N"), "SYNTHETIC");
            var startupRecovery = new SyntheticStartupReconciliation();
            var recoveryEngine = new SyntheticRecoveryEngine(factory, boundary, authority,
                startupRecovery, journal, bStore, projection, bcdWorkflow, recovery, cStore, integration);
            await recoveryEngine.ReconcileAsync();
            var execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
                journal, projection, bcdWorkflow, cStore, integration, startupRecovery, recoveryEngine);

            var result = await execution.ActivateEntryAsync(bot.Id);
            Assert.True(startupRecovery.Snapshot.MutationsAllowed, string.Join(" | ",
                startupRecovery.Snapshot.Items.Select(x => $"{x.Classification}: {x.Detail}")));

            var averaging1 = await execution.ExecuteAveragingOrderAsync(result.DealId, 1);
            Assert.True(startupRecovery.Snapshot.MutationsAllowed, string.Join(" | ",
                startupRecovery.Snapshot.Items.Select(x => $"{x.Classification}: {x.Detail}")));
            var averaging2 = await execution.ExecuteAveragingOrderAsync(result.DealId, 2);
            Assert.True(startupRecovery.Snapshot.MutationsAllowed, string.Join(" | ",
                startupRecovery.Snapshot.Items.Select(x => $"{x.Classification}: {x.Detail}")));
            var duplicate = await execution.ExecuteAveragingOrderAsync(result.DealId, 2);
            Assert.True(duplicate.Replayed);
            Assert.Equal(averaging2.IntentId, duplicate.IntentId);
            Assert.Equal(averaging2.OperationId, duplicate.OperationId);
            Assert.Equal(averaging2.FillEventIdentity, duplicate.FillEventIdentity);
            Assert.Equal(averaging2.FinancialEventIdentities, duplicate.FinancialEventIdentities);
            Assert.Equal("0.5", averaging1.PositionQuantity);
            Assert.Equal("0.75", averaging2.PositionQuantity);
            Assert.Equal("1141", averaging2.AverageEntryNumerator);
            Assert.Equal("12", averaging2.AverageEntryDenominator);
            Assert.NotEqual(averaging1.IntentId, averaging2.IntentId);
            Assert.NotEqual(averaging1.FillEventIdentity, averaging2.FillEventIdentity);
            Assert.False(string.IsNullOrWhiteSpace(averaging1.RiskContractDigest));
            Assert.False(string.IsNullOrWhiteSpace(averaging2.RiskContractDigest));
            Assert.Equal(2, averaging1.FinancialEventIdentities.Distinct().Count());
            Assert.Equal(2, averaging2.FinancialEventIdentities.Distinct().Count());

            Assert.Equal("Filled", result.CoordinatorState);
            Assert.Equal("Durable", result.IntentState);
            Assert.Equal("HELD", result.ReservationState);
            Assert.Equal("Created", result.SettlementDisposition);
            Assert.Equal(6, result.FinancialEventIdentities.Count);
            Assert.False(string.IsNullOrWhiteSpace(result.RiskContractDigest));
            Assert.False(string.IsNullOrWhiteSpace(result.NumericSnapshotDigest));
            Assert.Equal(10, (await workspace.ListFinancialEventsAsync(result.DealId)).Count);
            Assert.Single(await workspace.ListSettlementsAsync());
            Assert.Equal("reconciled", startupRecovery.Snapshot.State);
            var progress = await execution.GetAveragingProgressAsync(result.DealId, CancellationToken.None);
            Assert.Equal(200, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(progress).StatusCode);
            var payload = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(progress).Value;
            var evidence = JsonSerializer.SerializeToElement(payload);
            Assert.Equal("0.75", evidence.GetProperty("quantity").GetString());
            Assert.Equal("1141", evidence.GetProperty("averageEntry").GetProperty("numerator").GetString());
            Assert.Equal("12", evidence.GetProperty("averageEntry").GetProperty("denominator").GetString());
            Assert.Equal(JsonValueKind.Null, evidence.GetProperty("nextLadderIndex").ValueKind);
            Assert.True(startupRecovery.Snapshot.MutationsAllowed);

            await recoveryEngine.ReconcileAsync();
            Assert.Equal(1, startupRecovery.Snapshot.CompletedCount);
            Assert.Equal(0, startupRecovery.Snapshot.RecoveredCount);
            Assert.True(startupRecovery.Snapshot.MutationsAllowed);

            await using (var db = factory.CreateDbContext())
            {
                var w5Intents = (await db.OrderIntents.ToListAsync()).OrderBy(x => x.CreatedAtUtc).ToList();
                Assert.Equal(3, w5Intents.Count);
                Assert.Equal(result.IntentId, w5Intents[0].Id);
                Assert.Equal(25m, w5Intents[0].RequestedAmount);
                Assert.Equal(23.75m, w5Intents[1].RequestedAmount);
                Assert.Equal(22.5625m, w5Intents[2].RequestedAmount);
                Assert.All(w5Intents, x => Assert.Equal(RequestedAmountUnit.QuoteNotional.ToString(), x.AmountUnit));
                var operations = await db.IntentOperations.ToListAsync();
                Assert.Equal(3, operations.Count);
                Assert.All(operations, x => Assert.Equal("Reconciled", x.State));
                Assert.Equal(3, await db.IntentReceiptBindings.CountAsync());
                var events = await db.FinancialEvents.OrderBy(x => x.Source).ToListAsync();
                Assert.Equal(10, events.Count);
                var entryScope = $"synthetic-deal:{result.DealId:N}:intent:{result.IntentId:N}:operation:{result.OperationId:N}";
                var entryEvents = events.Where(x => x.DealScope == entryScope).ToArray();
                Assert.Equal(6, entryEvents.Length);
                var ack = entryEvents.Single(x => x.Source == FinancialEventSource.Orders.ToString());
                var fill = entryEvents.Single(x => x.Source == FinancialEventSource.Fills.ToString());
                var averagingEvents = events.Where(x => x.DealScope?.StartsWith(
                    $"synthetic-r7-averaging:{result.DealId:N}:", StringComparison.Ordinal) == true).ToArray();
                Assert.Equal(4, averagingEvents.Length);
                Assert.All(averagingEvents, x => Assert.Equal(FinancialEventSource.Fills.ToString(), x.Source));
                Assert.Equal(4, averagingEvents.Select(x => x.EventIdentity).Distinct(StringComparer.Ordinal).Count());
                using var ackPayload = JsonDocument.Parse(ack.CanonicalPayloadJson);
                using var fillPayload = JsonDocument.Parse(fill.CanonicalPayloadJson);
                Assert.True(ackPayload.RootElement.TryGetProperty("coordinatorEvidenceId", out _));
                Assert.Equal("0.25", fillPayload.RootElement.GetProperty("baseQuantity").GetString());
                Assert.Equal("100", fillPayload.RootElement.GetProperty("fillPrice").GetString());
                Assert.Single(await db.FinancialSettlementReceipts.ToListAsync());
                var deal = await db.Deals.SingleAsync(x => x.Id == result.DealId);
                Assert.Equal("SyntheticOpen", deal.State);
            }

            await using (var db = factory.CreateDbContext())
            {
                var marker = await db.DomainEvents.FirstAsync(x => x.EventType == "CoordinatorIntentProjectedV2");
                using var markerPayload = JsonDocument.Parse(marker.PayloadJson);
                var scopeKey = markerPayload.RootElement.GetProperty("ScopeKey").GetString()!;
                var restartedJournal = new SqliteDcaIntentJournal(journalPath);
                var recovered = restartedJournal.LoadRecovery(scopeKey);
                Assert.NotNull(recovered);
                Assert.True(recovered!.Complete);
                Assert.Equal(3, recovered.Intents.Count);
                Assert.All(recovered.Intents, x => Assert.Equal(DcaCoordinatedOrderState.Filled, x.State));
                Assert.Equal(0.75m, recovered.ExposureQuantity);
                Assert.True(recovered.ExposureKnown);
            }

            var cSnapshot = await cStore.ReadDispositionSnapshotAsync(result.OperationId);
            Assert.NotNull(cSnapshot);
            Assert.Equal("HELD", cSnapshot!.CurrentStatus);
            Assert.Null(cSnapshot.LatestDispositionReceipt);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Startup_reconstructs_a_deal_with_no_intent_once_and_replays_financial_effects_exactly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r6-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "workspace.sqlite"), Pooling = false }.ToString())
                .Options);
            await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
            var accountId = Guid.NewGuid();
            var boundary = new LocalAccountBoundary(accountId, accountId.ToString("D"), "SYNTHETIC");
            var workspace = new ProductWorkspaceService(factory, boundary);
            var bot = await workspace.CreateBotAsync(new BotConfigurationRequest("Interrupted before intent", "BTCUSDT",
                "100", "100", 0, "Position", "FixedOrderValue", null, null, null));
            var configJson = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(bot.Configuration,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var dealId = Guid.NewGuid();
            var createdAt = DateTimeOffset.UtcNow;
            await using (var db = factory.CreateDbContext())
            {
                db.Deals.Add(new DealRow
                {
                    Id = dealId, BotId = bot.Id, AccountId = accountId, Environment = "SYNTHETIC",
                    Symbol = bot.Symbol, State = "SyntheticPending", ConfigurationSnapshotJson = configJson,
                    ConfigurationVersion = bot.ConfigurationVersion, Version = 1,
                    CreatedAtUtc = createdAt, UpdatedAtUtc = createdAt
                });
                await db.SaveChangesAsync();
            }

            var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
            await cStore.InitializeAsync();
            var bStore = new DurableIntentStore(factory);
            var receiptRecovery = new IntentReceiptRecoveryService(bStore, cStore);
            var bcd = new OfflineBcdWorkflowService(bStore, cStore, receiptRecovery, enabled: true);
            var financialStore = new FinancialEventStore(factory);
            var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, bcd, financialStore);
            var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
            var projection = new CoordinatorIntentProjection(journal, factory);
            var authority = new SyntheticExecutionAuthority(accountId, accountId.ToString("N"), "SYNTHETIC");
            var status = new SyntheticStartupReconciliation();
            var engine = new SyntheticRecoveryEngine(factory, boundary, authority, status, journal,
                bStore, projection, bcd, receiptRecovery, cStore, integration);

            await engine.ReconcileAsync();
            Assert.True(status.Snapshot.MutationsAllowed, JsonSerializer.Serialize(status.Snapshot));
            Assert.Equal(1, status.Snapshot.RecoveredCount);
            Assert.Equal("COMPLETED", Assert.Single(status.Snapshot.Items).Classification);
            Assert.True(status.Snapshot.Items.Single().AutomaticallyResumed);

            var eventsBefore = await workspace.ListFinancialEventsAsync(dealId);
            var eventEvidenceBefore = eventsBefore.Select(x => (x.Id, x.EventIdentity, x.AmountNumerator,
                x.AmountDenominator, x.PayloadDigest)).OrderBy(x => x.EventIdentity).ToArray();
            var settlementsBefore = await workspace.ListSettlementsAsync();
            var settlementEvidenceBefore = settlementsBefore.Select(x => (x.Id, x.SettlementIdentity,
                x.ReceiptDigest, x.InputEventDigest, x.CoverageDigest, x.TotalsJson)).ToArray();
            var cBefore = await cStore.GetSnapshotAsync();
            Assert.Equal(1, cBefore.ReservedCount);
            Assert.Equal(6, eventsBefore.Count);
            Assert.Single(settlementsBefore);

            await engine.ReconcileAsync();
            await engine.ReconcileAsync();

            var eventsAfter = await workspace.ListFinancialEventsAsync(dealId);
            var eventEvidenceAfter = eventsAfter.Select(x => (x.Id, x.EventIdentity, x.AmountNumerator,
                x.AmountDenominator, x.PayloadDigest)).OrderBy(x => x.EventIdentity).ToArray();
            var settlementsAfter = await workspace.ListSettlementsAsync();
            var settlementEvidenceAfter = settlementsAfter.Select(x => (x.Id, x.SettlementIdentity,
                x.ReceiptDigest, x.InputEventDigest, x.CoverageDigest, x.TotalsJson)).ToArray();
            var cAfter = await cStore.GetSnapshotAsync();
            Assert.Equal(eventEvidenceBefore, eventEvidenceAfter);
            Assert.Equal(settlementEvidenceBefore, settlementEvidenceAfter);
            Assert.Equal(cBefore, cAfter);
            Assert.True(status.Snapshot.CompletedCount == 1, JsonSerializer.Serialize(status.Snapshot));
            Assert.Equal(0, status.Snapshot.RecoveredCount);
            Assert.True(status.Snapshot.MutationsAllowed);
            await using var verify = factory.CreateDbContext();
            Assert.Equal("SyntheticOpen", (await verify.Deals.SingleAsync(x => x.Id == dealId)).State);
            Assert.Single(await verify.OrderIntents.ToListAsync());
            Assert.Single(await verify.IntentOperations.ToListAsync());
            Assert.Single(await verify.IntentReceiptBindings.ToListAsync());
            Assert.Single(await verify.FinancialSettlementReceipts.ToListAsync());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Startup_quarantines_unknown_C_disposition_when_matching_Coordinator_is_filled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r6-c-unknown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(root, "workspace.sqlite"), Pooling = false
                }.ToString()).Options);
            await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
            var accountId = Guid.NewGuid();
            var boundary = new LocalAccountBoundary(accountId, accountId.ToString("D"), "SYNTHETIC");
            var workspace = new ProductWorkspaceService(factory, boundary);
            var bot = await workspace.CreateBotAsync(new BotConfigurationRequest("C UNKNOWN conflict synthetic", "BTCUSDT",
                "100", "100", 0, "Position", "FixedOrderValue", null, null, null));
            var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
            await cStore.InitializeAsync();
            var bStore = new DurableIntentStore(factory);
            var receiptRecovery = new IntentReceiptRecoveryService(bStore, cStore);
            var bcd = new OfflineBcdWorkflowService(bStore, cStore, receiptRecovery, enabled: true);
            var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, bcd,
                new FinancialEventStore(factory));
            var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
            var projection = new CoordinatorIntentProjection(journal, factory);
            var authority = new SyntheticExecutionAuthority(accountId, accountId.ToString("N"), "SYNTHETIC");
            var status = new SyntheticStartupReconciliation();
            var engine = new SyntheticRecoveryEngine(factory, boundary, authority, status, journal,
                bStore, projection, bcd, receiptRecovery, cStore, integration);
            await engine.ReconcileAsync();
            var execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
                journal, projection, bcd, cStore, integration, status, engine);

            var result = await execution.ActivateEntryAsync(bot.Id);
            Assert.Equal("Filled", result.CoordinatorState);
            var cBefore = await cStore.ReadDispositionSnapshotAsync(result.OperationId);
            Assert.NotNull(cBefore);
            Assert.Equal("HELD", cBefore!.CurrentStatus);
            var beforeEvents = (await workspace.ListFinancialEventsAsync(result.DealId))
                .Select(x => (x.Id, x.EventIdentity, x.AmountNumerator, x.AmountDenominator, x.PayloadDigest))
                .OrderBy(x => x.EventIdentity, StringComparer.Ordinal).ToArray();
            var beforeSettlements = (await workspace.ListSettlementsAsync())
                .Select(x => (x.Id, x.SettlementIdentity, x.ReceiptDigest, x.InputEventDigest, x.CoverageDigest))
                .ToArray();
            var cCapacityBefore = await cStore.GetSnapshotAsync();

            var unknown = await cStore.MarkUnknownAsync(result.OperationId,
                cBefore.ReservationReceipt.RequestDigest, cBefore.StateVersion, cBefore.CapacityVersion,
                DateTimeOffset.UtcNow);
            Assert.Equal("UNKNOWN", unknown.NextState);

            await engine.ReconcileAsync();

            Assert.False(status.Snapshot.MutationsAllowed);
            var held = Assert.Single(status.Snapshot.Items);
            Assert.Equal("INCONSISTENT_QUARANTINED", held.Classification);
            Assert.Contains("C current disposition UNKNOWN conflicts with the Coordinator recovery state.",
                held.Detail, StringComparison.Ordinal);
            var cAfter = await cStore.ReadDispositionSnapshotAsync(result.OperationId);
            Assert.Equal("UNKNOWN", cAfter?.CurrentStatus);
            var cCapacityAfter = await cStore.GetSnapshotAsync();
            Assert.Equal((cCapacityBefore.Version + 1, cCapacityBefore.ReservedCount, cCapacityBefore.Holds),
                cCapacityAfter);
            Assert.Equal(beforeEvents, (await workspace.ListFinancialEventsAsync(result.DealId))
                .Select(x => (x.Id, x.EventIdentity, x.AmountNumerator, x.AmountDenominator, x.PayloadDigest))
                .OrderBy(x => x.EventIdentity, StringComparer.Ordinal).ToArray());
            Assert.Equal(beforeSettlements, (await workspace.ListSettlementsAsync())
                .Select(x => (x.Id, x.SettlementIdentity, x.ReceiptDigest, x.InputEventDigest, x.CoverageDigest))
                .ToArray());
            await using var verify = factory.CreateDbContext();
            Assert.Single(await verify.OrderIntents.ToListAsync());
            Assert.Single(await verify.IntentOperations.ToListAsync());
            Assert.Single(await verify.IntentReceiptBindings.ToListAsync());
            Assert.Single(await verify.FinancialSettlementReceipts.ToListAsync());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Startup_quarantines_B06_evidence_without_coordinator_before_creating_a_new_operation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r6-b06-orphan-{Guid.NewGuid():N}");
        var fixture = await CreatePendingRecoveryFixtureAsync(root, "Orphan B06 synthetic");
        try
        {
            var observedAt = DateTimeOffset.UtcNow;
            var canonical = FinancialCanonicalJson.Canonicalize("{\"marker\":\"orphan-b06\"}");
            var identity = "r6-orphan-b06-event";
            var financialEvent = new FinancialEvent(FinancialEventSource.Account,
                fixture.AccountId.ToString("D"), fixture.DealId, "SYNTHETIC",
                FinancialEventCategory.Adjustment, identity, "R6.synthetic.test.v1", identity,
                canonical, FinancialCanonicalJson.Digest(canonical), FinancialDimension.AccountBalance,
                ExactRational.Zero, "USDT", observedAt, observedAt, null, AttributionStatus.Resolved,
                "B06.synthetic.r3.3.fixture.v1");
            var appended = await new FinancialEventStore(fixture.Factory).AppendEventAsync(
                new FinancialEventEvidenceV1(financialEvent, "R6-SYNTHETIC-ORPHAN-TEST", identity,
                    $"synthetic-deal:{fixture.DealId:N}:orphan", 1, true,
                    FinancialCorrectionTreatment.None, null, ["synthetic:r6-orphan-test"]));
            Assert.Equal(FinancialEventAppendDisposition.Added, appended.Disposition);

            await fixture.Engine.ReconcileAsync();

            Assert.False(fixture.Status.Snapshot.MutationsAllowed);
            Assert.Equal("INCONSISTENT_QUARANTINED", Assert.Single(fixture.Status.Snapshot.Items).Classification);
            Assert.Contains("B06 evidence exists without a matching Coordinator intent",
                fixture.Status.Snapshot.Items.Single().Detail, StringComparison.Ordinal);
            Assert.Empty(fixture.Journal.ListStoredScopeKeys());
            Assert.Equal(0, (await fixture.CStore.GetSnapshotAsync()).ReservedCount);
            await using var verify = fixture.Factory.CreateDbContext();
            Assert.Empty(await verify.OrderIntents.ToListAsync());
            Assert.Empty(await verify.IntentOperations.ToListAsync());
            Assert.Equal(identity, (await verify.FinancialEvents.SingleAsync()).EventIdentity);
            Assert.Equal("SyntheticPending", (await verify.Deals.SingleAsync(x => x.Id == fixture.DealId)).State);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Startup_detects_orphan_W5_before_resuming_an_unrelated_pending_deal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r6-w5-orphan-{Guid.NewGuid():N}");
        var fixture = await CreatePendingRecoveryFixtureAsync(root, "Orphan W5 synthetic");
        try
        {
            await using (var db = fixture.Factory.CreateDbContext())
            {
                db.OrderIntents.Add(new OrderIntentRow
                {
                    Id = Guid.NewGuid(), BotId = fixture.BotId, DealId = Guid.NewGuid(),
                    AccountId = fixture.AccountId, Symbol = "BTCUSDT", Kind = OrderIntentKind.Entry.ToString(),
                    State = OrderIntentState.Durable.ToString(), RequestedAmount = 100m,
                    AmountUnit = RequestedAmountUnit.QuoteNotional.ToString(), IdempotencyKey = "r6-orphan-w5",
                    Version = 1, CreatedAtUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }

            await fixture.Engine.ReconcileAsync();

            Assert.False(fixture.Status.Snapshot.MutationsAllowed);
            Assert.Contains(fixture.Status.Snapshot.Items,
                x => x.Classification == "INCONSISTENT_QUARANTINED" && x.DealState == "orphan-w5-intents");
            Assert.Empty(fixture.Journal.ListStoredScopeKeys());
            Assert.Equal(0, (await fixture.CStore.GetSnapshotAsync()).ReservedCount);
            await using var verify = fixture.Factory.CreateDbContext();
            Assert.Single(await verify.OrderIntents.ToListAsync());
            Assert.Empty(await verify.IntentOperations.ToListAsync());
            Assert.Empty(await verify.FinancialEvents.ToListAsync());
            Assert.Equal("SyntheticPending", (await verify.Deals.SingleAsync(x => x.Id == fixture.DealId)).State);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Startup_keeps_unknown_dispatch_held_and_never_creates_a_replacement_operation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-r6-unknown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "workspace.sqlite"), Pooling = false }.ToString())
                .Options);
            await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
            var accountId = Guid.NewGuid();
            var boundary = new LocalAccountBoundary(accountId, accountId.ToString("D"), "SYNTHETIC");
            var workspace = new ProductWorkspaceService(factory, boundary);
            var bot = await workspace.CreateBotAsync(new BotConfigurationRequest("Unknown synthetic", "BTCUSDT",
                "100", "100", 0, "Position", "FixedOrderValue", null, null, null));
            var configJson = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(bot.Configuration,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var dealId = Guid.NewGuid();
            var createdAt = DateTimeOffset.UtcNow;
            await using (var db = factory.CreateDbContext())
            {
                db.Deals.Add(new DealRow
                {
                    Id = dealId, BotId = bot.Id, AccountId = accountId, Environment = "SYNTHETIC",
                    Symbol = bot.Symbol, State = "SyntheticPending", ConfigurationSnapshotJson = configJson,
                    ConfigurationVersion = bot.ConfigurationVersion, Version = 1,
                    CreatedAtUtc = createdAt, UpdatedAtUtc = createdAt
                });
                await db.SaveChangesAsync();
            }
            var strategyId = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"r3.3-strategy|{bot.Id:N}|{bot.ConfigurationVersion}|{FinancialCanonicalJson.Digest(configJson)}")).AsSpan(0, 16));
            var scope = DcaExecutionScope.Create(accountId, "SYNTHETIC", bot.Symbol, bot.Id, dealId, 1,
                StrategyVersion.Create(strategyId, bot.ConfigurationVersion, configJson, createdAt), PositionSide.Long);
            var authority = new SyntheticExecutionAuthority(accountId, accountId.ToString("N"), "SYNTHETIC");
            var admission = authority.AdmitEntry(scope, bot.Configuration.BaseQuoteAmount);
            Assert.True(admission.Admitted);
            var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
            var coordinator = new DcaOrderCoordinator(scope, journal, new NoopSink(),
                new RejectClosureValidator(), () => DateTimeOffset.UtcNow);
            var created = coordinator.CreateIntent(new DcaOrderCommand(scope, coordinator.Version, 1,
                Guid.NewGuid(), OrderIntentKind.Entry, 0, null, admission.BaseQuantity,
                RequestedAmountUnit.VerifiedBaseQuantity, $"r3.3-{dealId:N}-entry",
                new DcaNumericEvidence(true, true, admission.BaseQuantity, admission.ObservedAtUtc,
                    $"session-d:{admission.SnapshotDigest}"), null, null, admission.RiskContract));
            Assert.Equal(DcaCoordinatorDecision.Accepted, created.Decision);
            var claim = coordinator.ClaimDispatch(created.IntentId!.Value, coordinator.Version);
            Assert.Equal(DcaCoordinatorDecision.Accepted, claim.Decision);

            var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
            await cStore.InitializeAsync();
            var bStore = new DurableIntentStore(factory);
            var receiptRecovery = new IntentReceiptRecoveryService(bStore, cStore);
            var bcd = new OfflineBcdWorkflowService(bStore, cStore, receiptRecovery, enabled: true);
            var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, bcd,
                new FinancialEventStore(factory));
            var projection = new CoordinatorIntentProjection(journal, factory);
            var status = new SyntheticStartupReconciliation();
            var engine = new SyntheticRecoveryEngine(factory, boundary, authority, status, journal,
                bStore, projection, bcd, receiptRecovery, cStore, integration);

            await engine.ReconcileAsync();
            await engine.ReconcileAsync();

            Assert.False(status.Snapshot.MutationsAllowed);
            Assert.Equal(1, status.Snapshot.UnknownCount);
            Assert.Equal("UNKNOWN_HELD", Assert.Single(status.Snapshot.Items).Classification);
            Assert.Equal(0, status.Snapshot.RecoveredCount);
            await using var verify = factory.CreateDbContext();
            Assert.Single(await verify.OrderIntents.ToListAsync());
            Assert.Empty(await verify.IntentOperations.ToListAsync());
            Assert.Empty(await verify.FinancialEvents.ToListAsync());
            Assert.Empty(await verify.FinancialSettlementReceipts.ToListAsync());
            Assert.Equal(0, (await cStore.GetSnapshotAsync()).ReservedCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task<RecoveryFixture> CreatePendingRecoveryFixtureAsync(string root, string botName)
    {
        Directory.CreateDirectory(root);
        var factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "workspace.sqlite"), Pooling = false
            }.ToString()).Options);
        await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
        var accountId = Guid.NewGuid();
        var boundary = new LocalAccountBoundary(accountId, accountId.ToString("D"), "SYNTHETIC");
        var workspace = new ProductWorkspaceService(factory, boundary);
        var bot = await workspace.CreateBotAsync(new BotConfigurationRequest(botName, "BTCUSDT",
            "100", "100", 0, "Position", "FixedOrderValue", null, null, null));
        var configJson = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(bot.Configuration,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var dealId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;
        await using (var db = factory.CreateDbContext())
        {
            db.Deals.Add(new DealRow
            {
                Id = dealId, BotId = bot.Id, AccountId = accountId, Environment = "SYNTHETIC",
                Symbol = bot.Symbol, State = "SyntheticPending", ConfigurationSnapshotJson = configJson,
                ConfigurationVersion = bot.ConfigurationVersion, Version = 1,
                CreatedAtUtc = createdAt, UpdatedAtUtc = createdAt
            });
            await db.SaveChangesAsync();
        }
        var cStore = new SqliteSyntheticCReservationStore(Path.Combine(root, "c.sqlite"));
        await cStore.InitializeAsync();
        var bStore = new DurableIntentStore(factory);
        var receiptRecovery = new IntentReceiptRecoveryService(bStore, cStore);
        var bcd = new OfflineBcdWorkflowService(bStore, cStore, receiptRecovery, enabled: true);
        var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
        var projection = new CoordinatorIntentProjection(journal, factory);
        var authority = new SyntheticExecutionAuthority(accountId, accountId.ToString("N"), "SYNTHETIC");
        var status = new SyntheticStartupReconciliation();
        var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, bcd,
            new FinancialEventStore(factory));
        var engine = new SyntheticRecoveryEngine(factory, boundary, authority, status, journal,
            bStore, projection, bcd, receiptRecovery, cStore, integration);
        var execution = new SyntheticExecutionService(factory, workspace, boundary, authority,
            journal, projection, bcd, cStore, integration, status, engine);
        return new RecoveryFixture(factory, accountId, bot.Id, dealId, cStore, journal, status, engine, execution);
    }

    private sealed record RecoveryFixture(Factory Factory, Guid AccountId, Guid BotId, Guid DealId,
        SqliteSyntheticCReservationStore CStore, SqliteDcaIntentJournal Journal,
        SyntheticStartupReconciliation Status, SyntheticRecoveryEngine Engine, SyntheticExecutionService Execution);

    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }

    private sealed class NoopSink : IDcaSyntheticOrderSink { public void Dispatch(DcaScopedIntent intent) { } }
    private sealed class RejectClosureValidator : IDcaSettlementReceiptValidator
    { public bool IsValid(DcaExecutionScope scope, DcaSettlementReceipt receipt) => false; }
}
