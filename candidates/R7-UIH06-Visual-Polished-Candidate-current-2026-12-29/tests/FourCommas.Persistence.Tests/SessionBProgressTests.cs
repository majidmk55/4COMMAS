using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence.Tests;

public sealed class SessionBProgressTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-bcd-b06-{Guid.NewGuid():N}");
    private string BPath => Path.Combine(root, "b.sqlite");
    private string CPath => Path.Combine(root, "c.sqlite");

    [Fact]
    public async Task Averaging_fills_post_individually_and_replay_through_sqlite_without_deal_settlement()
    {
        var fixture = await NewFixtureAsync("averaging-post", OrderIntentKind.Averaging);
        var intent = fixture.Intent;
        var time = intent.CreatedAtUtc;
        var scope = DcaExecutionScope.Create(intent.AccountId, "SYNTHETIC", intent.Symbol, intent.BotId,
            intent.DealId, 1, new StrategyVersion(Guid.NewGuid(), 1, "{}", time), PositionSide.Long);
        var journal = new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite"));
        var coordinatorIntent = OrderIntent.Rehydrate(intent.Id, intent.BotId, intent.DealId, intent.AccountId,
            intent.Symbol, intent.Kind, 2m, RequestedAmountUnit.VerifiedBaseQuantity,
            time, intent.IdempotencyKey, OrderIntentState.Durable);
        var order = new DcaScopedIntent(scope, coordinatorIntent, 1, 2, 4, 1, Guid.NewGuid(),
            DcaCoordinatedOrderState.Filled, "test-command") { ExecutedQuantity = 2m };
        var ack = new DcaAcknowledgementObservation(scope, DcaObservationSource.LocalSynthetic,
            time, Guid.NewGuid(), 2, 0, intent.Id, "ack");
        var first = new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic, "fill-a",
            time.AddSeconds(1), Guid.NewGuid(), 3, 0, intent.Id, "venue-a", 1m,
            RequestedAmountUnit.VerifiedBaseQuantity, 40m, time.AddSeconds(1), false);
        var second = first with
        {
            EvidenceId = "fill-b", EventId = Guid.NewGuid(), Sequence = 4,
            VenueFillId = "venue-b", Price = 60m, OrderTerminalAfterFill = true
        };
        var ackPayload = new
        {
            Scope = scope.Key, ack.IntentId, ack.Source, ack.ObservedAtUtc, ack.EventId,
            ack.Sequence, ack.ExpectedVersion, ack.EvidenceId
        };
        var fingerprints = new Dictionary<Guid, string>
        {
            [order.CreationEventId] = order.CommandFingerprint,
            [ack.EventId] = "ACK|" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ackPayload))),
            [first.EventId] = "a", [second.EventId] = "b"
        };
        Assert.NotNull(journal.LoadRecovery(scope.Key));
        Assert.True(journal.PersistRecovery(new DcaRecoverySnapshot(scope.Key, true, 1, 4, [order],
            fingerprints, [first, second], 2m, true, false, false, null, false, 2, [ack]), 0).Written);

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Integration.PostSyntheticAveragingFillsAsync(
            journal, scope, intent.Id, fixture.Request));
        var bStore = new DurableIntentStore(fixture.Factory);
        var workflow = new OfflineBcdWorkflowService(bStore, fixture.CStore,
            new IntentReceiptRecoveryService(bStore, fixture.CStore), enabled: true);
        await workflow.ReserveAndBindAsync(intent.Id, 1, fixture.Request, fixture.DResultJson, fixture.CanonicalDInput);
        var posted = await fixture.Integration.PostSyntheticAveragingFillsAsync(journal, scope, intent.Id, fixture.Request);
        Assert.All(posted, result => Assert.Equal(FinancialEventAppendDisposition.Added, result.Disposition));
        var replay = await fixture.Integration.PostSyntheticAveragingFillsAsync(
            new SqliteDcaIntentJournal(Path.Combine(root, "coordinator.sqlite")), scope, intent.Id, fixture.Request);
        Assert.All(replay, result => Assert.Equal(FinancialEventAppendDisposition.ExactReplay, result.Disposition));
        Assert.Equal(posted.Select(x => x.EventId), replay.Select(x => x.EventId));

        await using var verify = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.FinancialEvents.CountAsync());
        Assert.Empty(await verify.FinancialSettlementReceipts.ToListAsync());
        Assert.Equal("HELD", (await fixture.CStore.ReadDispositionSnapshotAsync(fixture.Request.OperationId))?.CurrentStatus);
    }

    [Theory]
    [InlineData(OrderIntentKind.Entry)]
    [InlineData(OrderIntentKind.Averaging)]
    public async Task Partial_fill_prefix_is_posted_and_reconciled_when_the_order_completes(OrderIntentKind kind)
    {
        var fixture = await NewFixtureAsync("partial-prefix", kind);
        var intent = fixture.Intent;
        var time = intent.CreatedAtUtc;
        var scope = DcaExecutionScope.Create(intent.AccountId, "SYNTHETIC", intent.Symbol, intent.BotId,
            intent.DealId, 1, new StrategyVersion(Guid.NewGuid(), 1, "{}", time), PositionSide.Long);
        var coordinatorIntent = OrderIntent.Rehydrate(intent.Id, intent.BotId, intent.DealId, intent.AccountId,
            intent.Symbol, intent.Kind, 2m, RequestedAmountUnit.VerifiedBaseQuantity,
            time, intent.IdempotencyKey, OrderIntentState.Durable);
        var order = new DcaScopedIntent(scope, coordinatorIntent, 1, 2, 4, 1, Guid.NewGuid(),
            DcaCoordinatedOrderState.PartiallyFilled, "test-command") { ExecutedQuantity = 1m };
        var ack = new DcaAcknowledgementObservation(scope, DcaObservationSource.LocalSynthetic,
            time, Guid.NewGuid(), 2, 0, intent.Id, "ack");
        var first = new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic, "fill-a",
            time.AddSeconds(1), Guid.NewGuid(), 3, 0, intent.Id, "venue-a", 1m,
            RequestedAmountUnit.VerifiedBaseQuantity, 40m, time.AddSeconds(1), false);
        var fingerprints = new Dictionary<Guid, string>
        {
            [order.CreationEventId] = order.CommandFingerprint,
            [ack.EventId] = "ack", [first.EventId] = "fill-a"
        };
        var journal = new SnapshotJournal(new DcaRecoverySnapshot(scope.Key, true, 1, 3, [order],
            fingerprints, [first], 1m, true, false, false, null, false, 2, [ack]));
        var bStore = new DurableIntentStore(fixture.Factory);
        var workflow = new OfflineBcdWorkflowService(bStore, fixture.CStore,
            new IntentReceiptRecoveryService(bStore, fixture.CStore), enabled: true);
        await workflow.ReserveAndBindAsync(intent.Id, 1, fixture.Request, fixture.DResultJson, fixture.CanonicalDInput);

        var partial = await fixture.Integration.PostSyntheticOrderFillProgressAsync(journal, scope, intent.Id, fixture.Request);
        Assert.Single(partial);
        Assert.Equal(FinancialEventAppendDisposition.Added, partial[0].Disposition);

        var second = first with
        {
            EvidenceId = "fill-b", EventId = Guid.NewGuid(), Sequence = 4, VenueFillId = "venue-b",
            Price = 60m, FilledAtUtc = time.AddSeconds(2), OrderTerminalAfterFill = true
        };
        var completedOrder = order with { State = DcaCoordinatedOrderState.Filled, ExecutedQuantity = 2m };
        fingerprints[second.EventId] = "fill-b";
        journal.Snapshot = new DcaRecoverySnapshot(scope.Key, true, 2, 4, [completedOrder],
            new Dictionary<Guid, string>(fingerprints), [second, first], 2m, true, false, false, null, false, 2, [ack]);

        var completed = await fixture.Integration.PostSyntheticOrderFillProgressAsync(journal, scope, intent.Id, fixture.Request);
        Assert.Collection(completed,
            result => Assert.Equal(FinancialEventAppendDisposition.ExactReplay, result.Disposition),
            result => Assert.Equal(FinancialEventAppendDisposition.Added, result.Disposition));
        var replay = await fixture.Integration.PostSyntheticOrderFillProgressAsync(journal, scope, intent.Id, fixture.Request);
        Assert.All(replay, result => Assert.Equal(FinancialEventAppendDisposition.ExactReplay, result.Disposition));
        Assert.Equal(completed.Select(x => x.EventId), replay.Select(x => x.EventId));

        await using var verify = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.FinancialEvents.CountAsync());
        Assert.Empty(await verify.FinancialSettlementReceipts.ToListAsync());
        Assert.Equal("HELD", (await fixture.CStore.ReadDispositionSnapshotAsync(fixture.Request.OperationId))?.CurrentStatus);
    }

    [Theory]
    [InlineData(OrderIntentKind.TakeProfit)]
    [InlineData(OrderIntentKind.StopLoss)]
    public async Task Partial_and_final_exit_fills_are_applied_with_role_and_exact_replay(OrderIntentKind kind)
    {
        var fixture = await NewFixtureAsync("exit-progress", kind);
        var intent = fixture.Intent;
        var time = intent.CreatedAtUtc;
        var scope = DcaExecutionScope.Create(intent.AccountId, "SYNTHETIC", intent.Symbol, intent.BotId,
            intent.DealId, 1, new StrategyVersion(Guid.NewGuid(), 1, "{}", time), PositionSide.Long);
        var snapshots = CreateExitSnapshots(scope, intent, time, exitQuantity: 2m, exitPrice: 50m);
        var journal = new SnapshotJournal(snapshots.Partial);
        var bStore = new DurableIntentStore(fixture.Factory);
        var workflow = new OfflineBcdWorkflowService(bStore, fixture.CStore,
            new IntentReceiptRecoveryService(bStore, fixture.CStore), enabled: true);
        await workflow.ReserveAndBindAsync(intent.Id, 1, fixture.Request, fixture.DResultJson, fixture.CanonicalDInput);

        var partial = await fixture.Integration.PostSyntheticOrderFillProgressAsync(journal, scope, intent.Id, fixture.Request);
        Assert.Single(partial);
        Assert.Equal(FinancialEventAppendDisposition.Added, partial[0].Disposition);

        journal.Snapshot = snapshots.Completed;
        var final = await fixture.Integration.PostSyntheticOrderFillProgressAsync(journal, scope, intent.Id, fixture.Request);
        Assert.Collection(final,
            result => Assert.Equal(FinancialEventAppendDisposition.ExactReplay, result.Disposition),
            result => Assert.Equal(FinancialEventAppendDisposition.Added, result.Disposition));

        await using var verify = await fixture.Factory.CreateDbContextAsync();
        var events = await verify.FinancialEvents.AsNoTracking().ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.All(events, row =>
        {
            Assert.StartsWith("synthetic-coordinator-exit-fill:", row.EventIdentity, StringComparison.Ordinal);
            Assert.Contains($"\"orderRole\":\"{kind}\"", row.CanonicalPayloadJson, StringComparison.Ordinal);
        });
        Assert.Empty(await verify.FinancialSettlementReceipts.ToListAsync());
        Assert.Equal("HELD", (await fixture.CStore.ReadDispositionSnapshotAsync(fixture.Request.OperationId))?.CurrentStatus);
    }

    [Fact]
    public async Task Exit_financial_boundary_rejects_quantity_above_reconstructed_position()
    {
        var fixture = await NewFixtureAsync("exit-overfill", OrderIntentKind.TakeProfit);
        var intent = fixture.Intent;
        var time = intent.CreatedAtUtc;
        var scope = DcaExecutionScope.Create(intent.AccountId, "SYNTHETIC", intent.Symbol, intent.BotId,
            intent.DealId, 1, new StrategyVersion(Guid.NewGuid(), 1, "{}", time), PositionSide.Long);
        var snapshots = CreateExitSnapshots(scope, intent, time, exitQuantity: 3m, exitPrice: 30m);

        var error = Assert.Throws<InvalidDataException>(() =>
            OfflineBcdFinancialIntegrationService.ReadValidatedSyntheticOrderProgress(
                new SnapshotJournal(snapshots.Completed), scope, intent, fixture.Request));
        Assert.Contains("Exit fill exceeds the position", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("duplicate-fill")]
    [InlineData("missing-durable-claim")]
    [InlineData("over-reservation")]
    [InlineData("early-terminal")]
    public async Task Order_fill_evidence_requires_a_complete_attributable_execution(string scenario)
    {
        var fixture = await NewFixtureAsync("split-order");
        var intent = fixture.Intent;
        var time = intent.CreatedAtUtc;
        var scope = DcaExecutionScope.Create(intent.AccountId, "SYNTHETIC", intent.Symbol, intent.BotId,
            intent.DealId, 1, new StrategyVersion(Guid.NewGuid(), 1, "{}", time), PositionSide.Long);
        var coordinatorIntent = OrderIntent.Rehydrate(intent.Id, intent.BotId, intent.DealId, intent.AccountId,
            intent.Symbol, intent.Kind, 2m, RequestedAmountUnit.VerifiedBaseQuantity,
            time, intent.IdempotencyKey, OrderIntentState.Durable);
        var order = new DcaScopedIntent(scope, coordinatorIntent, 0, null, 4, 5, Guid.NewGuid(),
            DcaCoordinatedOrderState.Filled, "test-command") { ExecutedQuantity = 2m };
        var ack = new DcaAcknowledgementObservation(scope, DcaObservationSource.LocalSynthetic,
            time, Guid.NewGuid(), 2, 2, intent.Id, "ack");
        var first = new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic, "fill-a",
            time.AddSeconds(1), Guid.NewGuid(), 3, 3, intent.Id, "venue-a", 1m,
            RequestedAmountUnit.VerifiedBaseQuantity, 40m, time.AddSeconds(1), scenario == "early-terminal");
        var second = first with
        {
            EvidenceId = "fill-b", EventId = Guid.NewGuid(), Sequence = 4, ExpectedVersion = 4,
            VenueFillId = scenario == "duplicate-fill" ? first.VenueFillId : "venue-b",
            Price = scenario == "over-reservation" ? 61m : 60m,
            OrderTerminalAfterFill = true
        };
        var fingerprints = new Dictionary<Guid, string> { [ack.EventId] = "ack", [first.EventId] = "a" };
        if (scenario != "missing-durable-claim") fingerprints.Add(second.EventId, "b");
        var snapshot = new DcaRecoverySnapshot(scope.Key, true, 5, 4, [order], fingerprints,
            [second, first], 2m, true, false, false, null, false, null, [ack]);
        var journal = new SnapshotJournal(snapshot);
        if (scenario == "valid")
        {
            var result = OfflineBcdFinancialIntegrationService.ReadValidatedSyntheticOrderFills(
                journal, scope, intent, fixture.Request);
            Assert.Equal(new[] { first, second }, result.Fills);
            Assert.Equal(ExactRational.Parse("100"), result.QuoteNotional);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() =>
                OfflineBcdFinancialIntegrationService.ReadValidatedSyntheticOrderFills(journal, scope, intent, fixture.Request));
        }
    }

    private sealed class SnapshotJournal(DcaRecoverySnapshot snapshot) : IDcaIntentJournal
    {
        public DcaRecoverySnapshot Snapshot { get; set; } = snapshot;
        public DcaRecoverySnapshot? LoadRecovery(string scopeKey) => scopeKey == Snapshot.ScopeKey ? Snapshot : null;
        public DcaJournalResult PersistIntent(DcaScopedIntent intent) => throw new NotSupportedException();
        public DcaJournalResult MarkUnknownBeforeEffect(Guid intentId, string scopeKey, long expectedAggregateVersion) =>
            throw new NotSupportedException();
        public DcaJournalResult PersistObservation(DcaRecoverySnapshot state, Guid eventId, string fingerprint,
            long expectedAggregateVersion) => throw new NotSupportedException();
        public IReadOnlyList<DcaScopedIntent> LoadScope(string scopeKey) => throw new NotSupportedException();
        public IReadOnlyDictionary<Guid, string> LoadEventFingerprints(string scopeKey) => throw new NotSupportedException();
    }

    private static (DcaRecoverySnapshot Partial, DcaRecoverySnapshot Completed) CreateExitSnapshots(
        DcaExecutionScope scope, OrderIntent durableExitIntent, DateTimeOffset time,
        decimal exitQuantity, decimal exitPrice)
    {
        var entryIntent = OrderIntent.Rehydrate(Guid.NewGuid(), durableExitIntent.BotId, durableExitIntent.DealId,
            durableExitIntent.AccountId, durableExitIntent.Symbol, OrderIntentKind.Entry, 2m,
            RequestedAmountUnit.VerifiedBaseQuantity, time, $"entry:{durableExitIntent.Id:N}", OrderIntentState.Durable);
        var exitIntent = OrderIntent.Rehydrate(durableExitIntent.Id, durableExitIntent.BotId, durableExitIntent.DealId,
            durableExitIntent.AccountId, durableExitIntent.Symbol, durableExitIntent.Kind, exitQuantity,
            RequestedAmountUnit.VerifiedBaseQuantity, time, durableExitIntent.IdempotencyKey, OrderIntentState.Durable);
        var entryOrder = new DcaScopedIntent(scope, entryIntent, 0, null, 1, 1, Guid.NewGuid(),
            DcaCoordinatedOrderState.Filled, "entry-command") { ExecutedQuantity = 2m };
        var exitOrder = new DcaScopedIntent(scope, exitIntent, 0, null, 4, 2, Guid.NewGuid(),
            DcaCoordinatedOrderState.PartiallyFilled, "exit-command") { ExecutedQuantity = 1m };
        var entryAck = new DcaAcknowledgementObservation(scope, DcaObservationSource.LocalSynthetic,
            time, Guid.NewGuid(), 2, 1, entryIntent.Id, "entry-ack");
        var exitAck = new DcaAcknowledgementObservation(scope, DcaObservationSource.LocalSynthetic,
            time.AddTicks(1), Guid.NewGuid(), 5, 2, exitIntent.Id, "exit-ack");
        var entryFill = new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic, "entry-fill",
            time.AddSeconds(1), Guid.NewGuid(), 3, 2, entryIntent.Id, "entry-venue-fill", 2m,
            RequestedAmountUnit.VerifiedBaseQuantity, 50m, time.AddSeconds(1), true);
        var firstExitFill = new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic, "exit-fill-a",
            time.AddSeconds(2), Guid.NewGuid(), 6, 3, exitIntent.Id, "exit-venue-a", 1m,
            RequestedAmountUnit.VerifiedBaseQuantity, exitPrice, time.AddSeconds(2), false);
        var secondExitFill = firstExitFill with
        {
            EvidenceId = "exit-fill-b", EventId = Guid.NewGuid(), Sequence = 7, ExpectedVersion = 4,
            VenueFillId = "exit-venue-b", Quantity = exitQuantity - 1m,
            FilledAtUtc = time.AddSeconds(3), OrderTerminalAfterFill = true
        };
        var fingerprints = new Dictionary<Guid, string>
        {
            [entryOrder.CreationEventId] = entryOrder.CommandFingerprint,
            [exitOrder.CreationEventId] = exitOrder.CommandFingerprint,
            [entryAck.EventId] = "entry-ack", [exitAck.EventId] = "exit-ack",
            [entryFill.EventId] = "entry-fill", [firstExitFill.EventId] = "exit-fill-a",
            [secondExitFill.EventId] = "exit-fill-b"
        };
        var partialExit = exitOrder with { State = DcaCoordinatedOrderState.PartiallyFilled, ExecutedQuantity = 1m };
        var partial = new DcaRecoverySnapshot(scope.Key, true, 1, 6, [entryOrder, partialExit], fingerprints,
            [entryFill, firstExitFill], 1m, true, false, false, null, false, null, [entryAck, exitAck]);
        var completedExit = exitOrder with { State = DcaCoordinatedOrderState.Filled, ExecutedQuantity = exitQuantity };
        var completedExposure = Math.Max(0m, 2m - exitQuantity);
        var completed = new DcaRecoverySnapshot(scope.Key, true, 2, 7, [entryOrder, completedExit], fingerprints,
            [entryFill, secondExitFill, firstExitFill], completedExposure, true, false, false, null, false, null,
            [entryAck, exitAck]);
        return (partial, completed);
    }

    [Fact]
    public async Task Missing_coordinator_evidence_is_rejected_before_B06_mutation()
    {
        var fixture = await NewFixtureAsync("integration-missing-coordinator-evidence");

        await Assert.ThrowsAsync<ArgumentNullException>(() => fixture.Integration.RunSyntheticAsync(
            fixture.Intent.Id, 1, fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, null!));

        await using var verify = await fixture.Factory.CreateDbContextAsync();
        Assert.Empty(await verify.FinancialEvents.ToListAsync());
        Assert.Empty(await verify.FinancialHistoryCoverages.ToListAsync());
        Assert.Equal((1, 0, 0), await fixture.CStore.GetSnapshotAsync());
    }

    [Fact]
    public async Task Synthetic_ack_fill_and_b06_settlement_are_correlated_and_durably_read_back()
    {
        var fixture = await NewFixtureAsync("integration-success");
        var result = await fixture.Integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));

        Assert.Equal(FinancialSettlementDisposition.Created, result.SettlementResult.Disposition);
        Assert.Equal(result.SettlementResult.ReceiptDigest, result.SettlementReceipt.ReceiptDigest);
        Assert.Equal(fixture.Request.OperationId, result.ReservationReceipt.OperationId);
        Assert.Equal("HELD", result.ReservationReceipt.ReservationStatus);
        Assert.Equal(6, result.FinancialEventIdentities.Count);
        Assert.Equal(6, result.CoverageIds.Count);
        Assert.Equal("HELD", result.ReservationDisposition?.CurrentStatus);
        Assert.Null(result.DispositionReceipt);

        await using var verify = await fixture.Factory.CreateDbContextAsync();
        var persistedIntent = await verify.OrderIntents.AsNoTracking().SingleAsync(x => x.Id == fixture.Intent.Id);
        var operation = await verify.IntentOperations.AsNoTracking().SingleAsync(x => x.IntentId == fixture.Intent.Id);
        var binding = await verify.IntentReceiptBindings.AsNoTracking().SingleAsync(x => x.IntentId == fixture.Intent.Id);
        var events = await verify.FinancialEvents.AsNoTracking().OrderBy(x => x.Source).ToListAsync();
        var coverages = await verify.FinancialHistoryCoverages.AsNoTracking().OrderBy(x => x.Source).ToListAsync();
        var settlement = await verify.FinancialSettlementReceipts.AsNoTracking().SingleAsync();

        Assert.Equal(OrderIntentState.Durable.ToString(), persistedIntent.State);
        Assert.Equal("Reconciled", operation.State);
        Assert.Equal("Validated", binding.BindingState);
        Assert.Equal(result.ReservationReceipt.ReceiptId.ToString("D"), binding.ReceiptId);
        Assert.Equal(6, events.Count);
        Assert.Equal(Enum.GetValues<FinancialEventSource>().Select(x => x.ToString()).Order().ToArray(),
            events.Select(x => x.Source).Order().ToArray());
        Assert.Equal(6, coverages.Count);
        Assert.All(coverages, coverage =>
        {
            Assert.True(coverage.RecordsComplete);
            Assert.False(coverage.Saturated);
            Assert.False(coverage.PaginationAmbiguous);
            Assert.Equal(0L, coverage.SequenceGapCount);
        });
        Assert.Equal(result.SettlementReceipt.ReceiptDigest, settlement.ReceiptDigest);
        Assert.Equal(result.SettlementReceipt.InputEventDigest, settlement.InputEventDigest);
        Assert.Equal(result.SettlementReceipt.CoverageDigest, settlement.CoverageDigest);
        Assert.Equal(6, await verify.FinancialSettlementReceiptEvents.CountAsync());
        Assert.Equal(6, await verify.FinancialSettlementReceiptCoverages.CountAsync());
        Assert.Equal((2, 1, 1), await fixture.CStore.GetSnapshotAsync());

        var acknowledgement = events.Single(x => x.EventIdentity == result.AcknowledgementEventIdentity);
        var fill = events.Single(x => x.EventIdentity == result.FillEventIdentity);
        Assert.Equal("Orders", acknowledgement.Source);
        Assert.Equal("PendingOrderCommitment", acknowledgement.Dimension);
        Assert.Equal("100", acknowledgement.AmountNumerator);
        Assert.Equal("Fills", fill.Source);
        Assert.Equal("QuoteNotional", fill.Dimension);
        Assert.Equal("100", fill.AmountNumerator);
        AssertCorrelatedPayload(acknowledgement.CanonicalPayloadJson, fixture.Intent.Id,
            fixture.Request.OperationId, result.ReservationReceipt, "ACKNOWLEDGED");
        AssertCorrelatedPayload(fill.CanonicalPayloadJson, fixture.Intent.Id,
            fixture.Request.OperationId, result.ReservationReceipt, "SYNTHETIC_COORDINATOR_BASE_FILL_CONVERTED_TO_QUOTE");
    }

    [Fact]
    public async Task Retry_replays_events_coverage_and_settlement_without_duplicate_effects()
    {
        var fixture = await NewFixtureAsync("integration-replay");
        var first = await fixture.Integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));
        var replay = await fixture.Integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));

        Assert.Equal(FinancialSettlementDisposition.Created, first.SettlementResult.Disposition);
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, replay.SettlementResult.Disposition);
        Assert.Equal(first.FinancialEventIdentities, replay.FinancialEventIdentities);
        Assert.Equal(first.CoverageIds, replay.CoverageIds);
        Assert.Equal(first.SettlementReceipt.ReceiptDigest, replay.SettlementReceipt.ReceiptDigest);
        Assert.Equal(first.SettlementReceipt.InputEventDigest, replay.SettlementReceipt.InputEventDigest);
        Assert.Equal(first.SettlementReceipt.CoverageDigest, replay.SettlementReceipt.CoverageDigest);
        Assert.Equal((2, 1, 1), await fixture.CStore.GetSnapshotAsync());

        await using var verify = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(6, await verify.FinancialEvents.CountAsync());
        Assert.Equal(6, await verify.FinancialHistoryCoverages.CountAsync());
        Assert.Equal(1, await verify.FinancialSettlementReceipts.CountAsync());
        Assert.Equal(6, await verify.FinancialSettlementReceiptEvents.CountAsync());
        Assert.Equal(6, await verify.FinancialSettlementReceiptCoverages.CountAsync());
        Assert.Equal(1, await verify.IntentReceiptBindings.CountAsync());
    }

    [Fact]
    public async Task Independent_complete_authority_releases_once_and_restart_replays_the_C_receipt()
    {
        var fixture = await NewFixtureAsync("integration-release");
        var authority = new TestSyntheticAuthority();
        var integration = CreateIntegration(fixture, authority);
        var first = await integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));

        Assert.Equal("RELEASED", first.ReservationDisposition?.CurrentStatus);
        Assert.Equal("RELEASE", first.DispositionReceipt?.DispositionKind);
        Assert.Equal("HELD", first.DispositionReceipt?.PreviousState);
        Assert.Equal("RELEASED", first.DispositionReceipt?.NextState);
        Assert.Equal(1, first.DispositionReceipt?.PreviousStateVersion);
        Assert.Equal(2, first.DispositionReceipt?.NextStateVersion);
        Assert.Equal(2, first.DispositionReceipt?.PreviousCapacityVersion);
        Assert.Equal(3, first.DispositionReceipt?.NextCapacityVersion);
        Assert.Equal(1, first.DispositionReceipt?.ReservedCountBefore);
        Assert.Equal(0, first.DispositionReceipt?.ReservedCountAfter);
        Assert.Equal((3, 0, 0), await fixture.CStore.GetSnapshotAsync());

        var restartedCStore = new SqliteSyntheticCReservationStore(CPath);
        await restartedCStore.InitializeAsync();
        var durableStore = new DurableIntentStore(fixture.Factory);
        var recovery = new IntentReceiptRecoveryService(durableStore, restartedCStore);
        var restartedWorkflow = new OfflineBcdWorkflowService(durableStore, restartedCStore, recovery, enabled: true);
        var noSecondAuthorityCall = new TestSyntheticAuthority();
        var restartedIntegration = new OfflineBcdFinancialIntegrationService(durableStore, restartedCStore,
            restartedWorkflow, new FinancialEventStore(fixture.Factory), noSecondAuthorityCall);
        var replay = await restartedIntegration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));

        Assert.Equal(FinancialSettlementDisposition.ExactReplay, replay.SettlementResult.Disposition);
        Assert.Equal(first.DispositionReceipt?.ReceiptDigest, replay.DispositionReceipt?.ReceiptDigest);
        Assert.Equal("RELEASED", replay.ReservationDisposition?.CurrentStatus);
        Assert.Equal((3, 0, 0), await restartedCStore.GetSnapshotAsync());
        Assert.Equal(0, noSecondAuthorityCall.Calls);
    }

    [Theory]
    [InlineData("account-scope")]
    [InlineData("invalid-environment")]
    [InlineData("missing-source")]
    [InlineData("orders-open")]
    [InlineData("open-orders-count")]
    [InlineData("fills-unstable")]
    [InlineData("fill-notional-mismatch")]
    [InlineData("nonzero-position")]
    [InlineData("fees-incomplete")]
    [InlineData("conflicting-history")]
    [InlineData("unresolved-correction")]
    [InlineData("unstable-source-ids")]
    [InlineData("unreconciled-evidence")]
    [InlineData("settlement-mismatch")]
    [InlineData("stale-state-version")]
    public async Task Incomplete_conflicting_or_stale_evidence_keeps_C_capacity_reserved(string failure)
    {
        var fixture = await NewFixtureAsync($"integration-evidence-{failure}");
        var authority = new TestSyntheticAuthority(evidence => CorruptEvidence(evidence, failure));
        var integration = CreateIntegration(fixture, authority);

        await Assert.ThrowsAsync<InvalidDataException>(() => integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture)));

        var state = await fixture.CStore.ReadDispositionSnapshotAsync(fixture.Request.OperationId);
        Assert.Equal("HELD", state?.CurrentStatus);
        Assert.Equal(1, state?.StateVersion);
        Assert.Equal((2, 1, 1), await fixture.CStore.GetSnapshotAsync());
    }

    [Fact]
    public async Task UNKNOWN_remains_reserved_until_complete_independent_evidence_recovers_it()
    {
        var fixture = await NewFixtureAsync("integration-unknown-recovery");
        var first = await fixture.Integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));
        var held = await fixture.CStore.ReadDispositionSnapshotAsync(fixture.Request.OperationId)
            ?? throw new InvalidDataException("C reservation disappeared before UNKNOWN transition.");
        var unknown = await fixture.CStore.MarkUnknownAsync(fixture.Request.OperationId,
            first.ReservationReceipt.RequestDigest, held.StateVersion, held.CapacityVersion,
            first.SettlementReceipt.CreatedAtUtc);
        var unknownReplay = await fixture.CStore.MarkUnknownAsync(fixture.Request.OperationId,
            first.ReservationReceipt.RequestDigest, held.StateVersion, held.CapacityVersion,
            first.SettlementReceipt.CreatedAtUtc);

        Assert.Equal(unknown.ReceiptDigest, unknownReplay.ReceiptDigest);
        Assert.Equal("UNKNOWN", unknown.NextState);
        Assert.Equal(1, unknown.ReservedCountAfter);
        Assert.Equal((3, 1, 1), await fixture.CStore.GetSnapshotAsync());

        var releaseIntegration = CreateIntegration(fixture, new TestSyntheticAuthority());
        var released = await releaseIntegration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));
        Assert.Equal("UNKNOWN", released.DispositionReceipt?.PreviousState);
        Assert.Equal("RELEASED", released.ReservationDisposition?.CurrentStatus);
        Assert.Equal((4, 0, 0), await fixture.CStore.GetSnapshotAsync());
    }

    [Fact]
    public async Task Missing_independent_authority_leaves_fixture_settlement_HELD()
    {
        var fixture = await NewFixtureAsync("integration-no-authority");
        var result = await fixture.Integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));

        Assert.Equal(FinancialSettlementDisposition.Created, result.SettlementResult.Disposition);
        Assert.Equal("HELD", result.ReservationDisposition?.CurrentStatus);
        Assert.Null(result.DispositionReceipt);
        Assert.Equal((2, 1, 1), await fixture.CStore.GetSnapshotAsync());
    }

    [Fact]
    public async Task Interrupted_after_settlement_commit_recovers_by_exact_replay_before_C_release()
    {
        var fixture = await NewFixtureAsync("integration-interrupted-settlement");
        var interruptedStore = new ThrowAfterSettlementCommitStore(new FinancialEventStore(fixture.Factory));
        var interruptedIntegration = CreateIntegration(fixture, new TestSyntheticAuthority(), interruptedStore);

        await Assert.ThrowsAsync<IOException>(() => interruptedIntegration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture)));
        Assert.Equal((2, 1, 1), await fixture.CStore.GetSnapshotAsync());

        var recovered = await CreateIntegration(fixture, new TestSyntheticAuthority()).RunSyntheticAsync(
            fixture.Intent.Id, 1, fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, recovered.SettlementResult.Disposition);
        Assert.Equal("RELEASED", recovered.ReservationDisposition?.CurrentStatus);
        Assert.Equal((3, 0, 0), await fixture.CStore.GetSnapshotAsync());
        await using var verify = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.FinancialSettlementReceipts.CountAsync());
    }

    [Fact]
    public async Task Missing_settlement_receipt_readback_cannot_release_C()
    {
        var fixture = await NewFixtureAsync("integration-missing-settlement-readback");
        var missingReadbackStore = new MissingSettlementReadbackStore(new FinancialEventStore(fixture.Factory));
        var integration = CreateIntegration(fixture, new TestSyntheticAuthority(), missingReadbackStore);

        await Assert.ThrowsAsync<InvalidDataException>(() => integration.RunSyntheticAsync(fixture.Intent.Id, 1,
            fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture)));
        Assert.Equal((2, 1, 1), await fixture.CStore.GetSnapshotAsync());

        var recovered = await CreateIntegration(fixture, new TestSyntheticAuthority()).RunSyntheticAsync(
            fixture.Intent.Id, 1, fixture.Request, fixture.DResultJson, fixture.CanonicalDInput, CoordinatorEvidence(fixture));
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, recovered.SettlementResult.Disposition);
        Assert.Equal("RELEASED", recovered.ReservationDisposition?.CurrentStatus);
    }

    private async Task<TestFixture> NewFixtureAsync(string idempotencyKey, OrderIntentKind kind = OrderIntentKind.Entry)
    {
        Directory.CreateDirectory(root);
        var factory = CreateFactory(BPath);
        await using (var context = await factory.CreateDbContextAsync())
            await context.Database.MigrateAsync();

        var bStore = new DurableIntentStore(factory);
        var createdAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        var intent = await bStore.PersistBeforeDispatchAsync(OrderIntent.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BTCUSDT", kind,
            100m, RequestedAmountUnit.QuoteNotional, createdAt, idempotencyKey));

        var cStore = new SqliteSyntheticCReservationStore(CPath);
        await cStore.InitializeAsync();
        var recovery = new IntentReceiptRecoveryService(bStore, cStore);
        var workflow = new OfflineBcdWorkflowService(bStore, cStore, recovery, enabled: true);
        var integration = new OfflineBcdFinancialIntegrationService(bStore, cStore, workflow,
            new FinancialEventStore(factory));

        var canonicalDInput = $"synthetic-d-input|{intent.Id:D}|100/1";
        var inputDigest = OfflineDResultAdapter.ComputeInputDigest(canonicalDInput);
        var dResultJson = JsonSerializer.Serialize(new DResultEnvelopeV1(1, "ExactResult", inputDigest, "100", "1", true));
        var decisionDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dResultJson))).ToLowerInvariant();
        var request = new BcReservationReceiptRequestV1(new BcReservationReceiptScopeV1(
                intent.AccountId, "SYNTHETIC", intent.DealId, 1, 1, intent.Id, intent.IdempotencyKey),
            Guid.NewGuid(), "100", "1", 1, "snapshot-synthetic-1", new string('a', 64), 1, 1, decisionDigest);

        return new TestFixture(factory, intent, cStore, integration, request, dResultJson, canonicalDInput);
    }

    private static void AssertCorrelatedPayload(string payload, Guid intentId, Guid operationId,
        BcReservationReceiptV1 receipt, string expectedSyntheticStatus)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        Assert.Equal(intentId.ToString("D"), root.GetProperty("intentId").GetString());
        Assert.Equal(operationId.ToString("D"), root.GetProperty("operationId").GetString());
        Assert.Equal(receipt.ReceiptId.ToString("D"), root.GetProperty("receiptId").GetString());
        Assert.Equal(receipt.ReceiptDigest, root.GetProperty("receiptDigest").GetString());
        Assert.Equal(expectedSyntheticStatus, root.GetProperty("syntheticStatus").GetString());
    }

    private OfflineBcdFinancialIntegrationService CreateIntegration(TestFixture fixture,
        ISyntheticCDispositionEvidenceAuthority? authority, IFinancialEventStore? financialEventStore = null)
    {
        var bStore = new DurableIntentStore(fixture.Factory);
        var recovery = new IntentReceiptRecoveryService(bStore, fixture.CStore);
        var workflow = new OfflineBcdWorkflowService(bStore, fixture.CStore, recovery, enabled: true);
        return new OfflineBcdFinancialIntegrationService(bStore, fixture.CStore, workflow,
            financialEventStore ?? new FinancialEventStore(fixture.Factory), authority);
    }

    private static SyntheticCReleaseEvidenceV1 CorruptEvidence(SyntheticCReleaseEvidenceV1 evidence, string failure)
    {
        var sources = evidence.IndependentSources.ToArray();
        var result = failure switch
        {
            "account-scope" => evidence with { Scope = evidence.Scope with { AccountId = Guid.NewGuid() } },
            "invalid-environment" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.Position
                ? x with { Environment = "PRODUCTION" } : x).ToArray() },
            "missing-source" => evidence with { IndependentSources = sources.Take(sources.Length - 1).ToArray() },
            "orders-open" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.Orders
                ? x with { AllOrdersTerminal = false } : x).ToArray() },
            "open-orders-count" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.Orders
                ? x with { OpenOrderCount = 1 } : x).ToArray() },
            "fills-unstable" => evidence with { AllFillsStableAndAttributed = false },
            "fill-notional-mismatch" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.Fills
                ? x with { QuoteNotionalNumerator = "99" } : x).ToArray() },
            "nonzero-position" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.Position
                ? x with { PositionNumerator = "1" } : x).ToArray(), ExactZeroPosition = false },
            "fees-incomplete" => evidence with { FeeFundingAndSettlementHistoryComplete = false },
            "conflicting-history" => evidence with { NoConflictsOrUnresolvedCorrections = false,
                IndependentSources = sources.Select(x => x.Source == FinancialEventSource.History
                    ? x with { ConflictCount = 1 } : x).ToArray() },
            "unresolved-correction" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.History
                ? x with { UnresolvedCorrectionCount = 1 } : x).ToArray() },
            "unstable-source-ids" => evidence with { IndependentSources = sources.Select(x => x.Source == FinancialEventSource.Fills
                ? x with { StableRecordIdCount = 0 } : x).ToArray() },
            "unreconciled-evidence" => evidence with { AllEvidenceReconciled = false },
            "settlement-mismatch" => evidence with { SettlementReceiptDigest = new string('b', 64) },
            "stale-state-version" => evidence with { ExpectedStateVersion = evidence.ExpectedStateVersion + 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var unsigned = result with { EvidenceDigest = string.Empty };
        return unsigned with { EvidenceDigest = SyntheticCDispositionEvidenceCodec.ComputeEvidenceDigest(unsigned) };
    }

    private static SyntheticCoordinatorVenueEvidenceV1 CoordinatorEvidence(TestFixture fixture)
    {
        var now = fixture.Intent.CreatedAtUtc;
        var strategy = StrategyVersion.Create(fixture.Intent.Id, fixture.Request.Scope.StrategyRevision, "{}", now);
        var scope = DcaExecutionScope.Create(fixture.Intent.AccountId, fixture.Request.Scope.Environment,
            fixture.Intent.Symbol, fixture.Intent.BotId, fixture.Intent.DealId,
            fixture.Request.Scope.DealGeneration, strategy, PositionSide.Long);
        var fillEvent = $"test-fill:{fixture.Intent.Id:N}";
        return new SyntheticCoordinatorVenueEvidenceV1(fixture.Intent.Id, scope,
            $"test-ack-event:{fixture.Intent.Id:N}", $"test-ack:{fixture.Intent.Id:N}", fillEvent,
            $"test-fill:{fillEvent}", $"test-venue-fill:{fillEvent}",
            fixture.Intent.RequestedAmount / 100m, 100m, now, now.AddTicks(1), true);
    }

    private static IDbContextFactory<TradingDbContext> CreateFactory(string path)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
                LocalDatabaseOptions.CreateConnectionString(path)) { Pooling = false }.ToString())
            .Options;
        return new TestDbContextFactory(options);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed record TestFixture(IDbContextFactory<TradingDbContext> Factory, OrderIntent Intent,
        SqliteSyntheticCReservationStore CStore, OfflineBcdFinancialIntegrationService Integration,
        BcReservationReceiptRequestV1 Request, string DResultJson, string CanonicalDInput);

    private sealed class TestSyntheticAuthority(
        Func<SyntheticCReleaseEvidenceV1, SyntheticCReleaseEvidenceV1>? transform = null)
        : ISyntheticCDispositionEvidenceAuthority
    {
        public int Calls { get; private set; }

        public Task<SyntheticCReleaseEvidenceV1?> CollectCompleteEvidenceAsync(
            SyntheticCReleaseEvidenceRequestV1 request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            var reservation = request.ReservationReceipt;
            var settlement = request.SettlementReceipt;
            var sources = Enum.GetValues<FinancialEventSource>().OrderBy(x => x).Select(source =>
                new SyntheticCIndependentSourceEvidenceV1(source,
                    $"HOST-SYNTHETIC-INDEPENDENT-{source.ToString().ToUpperInvariant()}",
                    reservation.Scope.AccountId.ToString("D"), reservation.Scope.DealId,
                    reservation.Scope.Environment, reservation.Scope.DealGeneration, reservation.Scope.StrategyRevision,
                    "host-synthetic-revision-1", Digest($"independent-events|{reservation.OperationId:N}|{source}"),
                    Digest($"independent-coverage|{reservation.OperationId:N}|{source}"),
                    settlement.CreatedAtUtc.AddMinutes(-1), settlement.CreatedAtUtc,
                    settlement.CreatedAtUtc, 1, true, true, true, true,
                    source == FinancialEventSource.Orders, source == FinancialEventSource.Fills,
                    source == FinancialEventSource.Position ? "0" : null,
                    source == FinancialEventSource.Position ? "1" : null,
                    source is FinancialEventSource.Costs or FinancialEventSource.History, 0, 0,
                    1, source == FinancialEventSource.Fills ? 1 : 0,
                    source == FinancialEventSource.Orders ? 0 : null,
                    source == FinancialEventSource.Fills ? reservation.AmountNumerator : null,
                    source == FinancialEventSource.Fills ? reservation.AmountDenominator : null,
                    source == FinancialEventSource.Fills ? reservation.AmountUnit : null)).ToArray();
            var events = request.B06Events.ToArray();
            var coverages = request.B06Coverages.ToArray();
            var evidence = new SyntheticCReleaseEvidenceV1(1,
                SyntheticCDispositionEvidenceCodec.AuthorityId, "host-synthetic-authority-revision-1",
                Guid.NewGuid(),
                reservation.OperationId, reservation.Scope.BIntentId, reservation.ReservationId,
                reservation.ReceiptId, reservation.RequestDigest, reservation.ReceiptDigest, reservation.Scope,
                request.CurrentDisposition.StateVersion, request.CurrentDisposition.CapacityVersion,
                settlement.SettlementIdentity, settlement.Revision, settlement.ReceiptDigest,
                settlement.InputEventDigest, settlement.CoverageDigest, events, coverages,
                SyntheticCDispositionEvidenceCodec.ComputeEventReferenceDigest(events),
                SyntheticCDispositionEvidenceCodec.ComputeCoverageReferenceDigest(coverages),
                true, true, true, true, true, true, true, sources, settlement.CreatedAtUtc, string.Empty);
            if (transform is not null) evidence = transform(evidence);
            evidence = evidence with { EvidenceDigest = string.Empty };
            evidence = evidence with
            { EvidenceDigest = SyntheticCDispositionEvidenceCodec.ComputeEvidenceDigest(evidence) };
            return Task.FromResult<SyntheticCReleaseEvidenceV1?>(evidence);
        }

        private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private abstract class ForwardingFinancialEventStore(IFinancialEventStore inner) : IFinancialEventStore
    {
        public Task<IReadOnlyList<FinancialEventAppendResult>> AppendFillBatchAtomicallyAsync(
            IReadOnlyList<FinancialEventEvidenceV1> inputs, CancellationToken cancellationToken = default) =>
            inner.AppendFillBatchAtomicallyAsync(inputs, cancellationToken);
        public Task<FinancialEventAppendResult> AppendEventAsync(FinancialEventEvidenceV1 input,
            CancellationToken cancellationToken = default) => inner.AppendEventAsync(input, cancellationToken);

        public Task<FinancialHistoryCoverageResult> RecordHistoryCoverageAsync(FinancialHistoryCoverageV1 input,
            CancellationToken cancellationToken = default) => inner.RecordHistoryCoverageAsync(input, cancellationToken);

        public virtual Task<FinancialSettlementResult> CreateSettlementAsync(FinancialSettlementRequestV1 request,
            CancellationToken cancellationToken = default) => inner.CreateSettlementAsync(request, cancellationToken);

        public virtual Task<FinancialSettlementReceipt?> ReadSettlementAsync(string settlementIdentity, int revision,
            CancellationToken cancellationToken = default) => inner.ReadSettlementAsync(settlementIdentity, revision, cancellationToken);

        public virtual Task<FinancialSettlementReceipt?> ReadSettlementAsync(FinancialSettlementRequestV1 expectedRequest,
            CancellationToken cancellationToken = default) => inner.ReadSettlementAsync(expectedRequest, cancellationToken);
    }

    private sealed class ThrowAfterSettlementCommitStore(IFinancialEventStore inner) : ForwardingFinancialEventStore(inner)
    {
        private bool throwOnce = true;

        public override async Task<FinancialSettlementResult> CreateSettlementAsync(FinancialSettlementRequestV1 request,
            CancellationToken cancellationToken = default)
        {
            var result = await base.CreateSettlementAsync(request, cancellationToken);
            if (throwOnce && result.Disposition == FinancialSettlementDisposition.Created)
            {
                throwOnce = false;
                throw new IOException("Injected interruption after durable B06 settlement commit.");
            }
            return result;
        }
    }

    private sealed class MissingSettlementReadbackStore(IFinancialEventStore inner) : ForwardingFinancialEventStore(inner)
    {
        public override Task<FinancialSettlementReceipt?> ReadSettlementAsync(FinancialSettlementRequestV1 expectedRequest,
            CancellationToken cancellationToken = default) => Task.FromResult<FinancialSettlementReceipt?>(null);
    }

    private sealed class TestDbContextFactory(DbContextOptions<TradingDbContext> options)
        : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}
