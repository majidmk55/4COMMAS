using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class DcaOrderCoordinatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Acknowledgement_does_not_change_exposure_and_distinct_partial_fills_do()
    {
        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(intent, 1);
        var ack = f.Sut.ObserveAcknowledgement(f.Scope, DcaObservationSource.LocalSynthetic, Now,
            Guid.NewGuid(), 2, 2, intent, "ack-1");
        Assert.Equal("ACK_IS_NOT_FILL", ack.Code);
        Assert.Equal(0m, ack.ExposureQuantity);

        var first = f.Fill(intent, 3, 3, "fill-1", .4m, terminal: false);
        var second = f.Fill(intent, 4, 4, "fill-2", .6m, terminal: true);
        Assert.Equal(DcaCoordinatorDecision.Accepted, first.Decision);
        Assert.Equal(1m, second.ExposureQuantity);
    }

    [Fact]
    public void Duplicate_fill_is_ignored_but_conflicting_event_identity_quarantines()
    {
        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(intent, 1);
        var eventId = Guid.NewGuid();
        var fill = new DcaFillObservation(f.Scope, DcaObservationSource.LocalSynthetic, "synthetic-fill", Now,
            eventId, 2, 2, intent, "fill-1", .5m,
            RequestedAmountUnit.VerifiedBaseQuantity, 100m, Now, false);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Sut.ApplyFill(fill).Decision);
        Assert.Equal(DcaCoordinatorDecision.Duplicate, f.Sut.ApplyFill(fill).Decision);
        var conflict = fill with { Quantity = .7m };
        Assert.Equal(DcaCoordinatorDecision.Quarantined, f.Sut.ApplyFill(conflict).Decision);
        Assert.True(f.Sut.IsQuarantined);
    }

    [Fact]
    public void Stale_version_and_scope_mismatch_do_not_mutate_state()
    {
        var f = new Fixture();
        var cmd = f.Command(OrderIntentKind.Entry, 1, 0);
        var mismatch = cmd with { Scope = Fixture.MakeScope(account: Guid.NewGuid()) };
        Assert.Equal("SCOPE_MISMATCH", f.Sut.CreateIntent(mismatch).Code);
        var staleRevision = cmd with { Scope = cmd.Scope with { Strategy = cmd.Scope.Strategy with { Version = 2 } } };
        Assert.Equal("STALE_STRATEGY_REVISION", f.Sut.CreateIntent(staleRevision).Code);
        Assert.Equal("INVALID_SEQUENCE_OR_IDENTITY", f.Sut.CreateIntent(cmd with { Sequence = 3 }).Code);
        Assert.Equal(0, f.Sut.Version);
        Assert.Equal(DcaCoordinatorDecision.Rejected, f.Sut.CreateIntent(cmd with { ExpectedVersion = 4 }).Decision);
        Assert.Equal(0, f.Sut.Version);
    }

    [Fact]
    public void Intent_is_not_claimable_when_durable_write_receipt_is_missing()
    {
        var f = new Fixture();
        f.Journal.RejectPersist = true;
        var result = f.Sut.CreateIntent(f.Command(OrderIntentKind.Entry, 1, 0));
        Assert.Equal("DURABLE_INTENT_NOT_CONFIRMED", result.Code);
        Assert.Equal(0, f.Sut.Version);
        Assert.Empty(f.Journal.Records);
        Assert.Equal(0, f.Sink.Calls);
    }

    [Fact]
    public void Unverified_venue_quantity_unit_is_blocked_before_intent_persistence()
    {
        var f = new Fixture();
        var result = f.Sut.CreateIntent(f.Command(OrderIntentKind.Entry, 1, 0) with
        { AmountUnit = RequestedAmountUnit.QuoteNotional });
        Assert.Equal("AMOUNT_UNIT_NOT_VERIFIED_FOR_DISPATCH", result.Code);
        Assert.Empty(f.Journal.Records);
    }

    [Fact]
    public void Reused_fill_id_with_conflicting_payload_quarantines()
    {
        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(intent, 1);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Fill(intent, 2, 2, "venue-fill", .5m, terminal: false).Decision);
        var conflicting = new DcaFillObservation(f.Scope, DcaObservationSource.LocalSynthetic, "synthetic-fill",
            Now, Guid.NewGuid(), 3, 3, intent, "venue-fill", .6m,
            RequestedAmountUnit.VerifiedBaseQuantity, 100m, Now, false);
        Assert.Equal("CONFLICTING_FILL_ID", f.Sut.ApplyFill(conflicting).Code);
        Assert.True(f.Sut.IsQuarantined);
    }

    [Fact]
    public void Unknown_is_persisted_before_effect_and_no_dispatch_retry_occurs_after_restart()
    {
        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Sink.ThrowOnDispatch = true;
        Assert.Equal("DISPATCH_RESULT_UNKNOWN_NO_RETRY", f.Sut.ClaimDispatch(intent, 1).Code);
        Assert.Equal(DcaCoordinatedOrderState.Unknown, f.Journal.Records.Single().State);
        Assert.Equal(1, f.Sink.Calls);

        var restarted = new DcaOrderCoordinator(f.Scope, f.Journal, f.Sink, f.Validator, () => Now);
        Assert.Equal(DcaCoordinatorDecision.Blocked, restarted.ClaimDispatch(intent, restarted.Version).Decision);
        Assert.Equal(1, f.Sink.Calls);
        Assert.Equal(DcaCoordinatorDecision.Blocked,
            restarted.CreateIntent(f.Command(OrderIntentKind.Averaging, 2, restarted.Version, risk: f.Risk())).Decision);
    }

    [Fact]
    public void Averaging_requires_bounded_ladder_fresh_risk_and_exact_numeric_result()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "ao-base", 1m, terminal: true);
        var unknownBound = f.Sut.CreateIntent(f.Command(OrderIntentKind.Averaging, 3, 3, risk: f.Risk()) with { ApprovedAveragingOrderLimit = null });
        Assert.Equal("AO_BOUND_UNKNOWN_OR_EXCEEDED", unknownBound.Code);
        var unknownRisk = f.Sut.CreateIntent(f.Command(OrderIntentKind.Averaging, 3, 3) with { RiskV2 = null });
        Assert.Equal("RISK_V2_INVALID_OR_LEGACY_UNSUPPORTED", unknownRisk.Code);
        var staleRisk = f.Risk() with { ObservedAtUtc = Now.AddMinutes(-2) };
        Assert.Equal("RISK_V2_INVALID_OR_LEGACY_UNSUPPORTED",
            f.Sut.CreateIntent(f.Command(OrderIntentKind.Averaging, 3, 3, risk: staleRisk)).Code);
        var insufficientRisk = f.Risk() with { ExactAllowance = 5m };
        Assert.Equal("RISK_V2_INVALID_OR_LEGACY_UNSUPPORTED",
            f.Sut.CreateIntent(f.Command(OrderIntentKind.Averaging, 3, 3, risk: insufficientRisk)).Code);
        var valid = f.Sut.CreateIntent(f.Command(OrderIntentKind.Averaging, 3, 3, risk: f.Risk()));
        Assert.Equal(DcaCoordinatorDecision.Accepted, valid.Decision);
    }

    [Fact]
    public void Restart_before_dispatch_claim_can_claim_once_from_durable_intent()
    {
        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        var restarted = new DcaOrderCoordinator(f.Scope, f.Journal, f.Sink, f.Validator, () => Now);
        Assert.Equal("UNKNOWN_BEFORE_SYNTHETIC_EFFECT", restarted.ClaimDispatch(intent, restarted.Version).Code);
        Assert.Equal(1, f.Sink.Calls);
    }

    [Fact]
    public void Ladder_exhaustion_does_not_close_or_release_exposure()
    {
        var f = new Fixture();
        var baseOrder = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(baseOrder, 1);
        f.Fill(baseOrder, 2, 2, "fill-base", 1m, terminal: true);
        var ao = f.Command(OrderIntentKind.Averaging, 3, 3, risk: f.Risk()) with { ApprovedAveragingOrderLimit = 1 };
        var aoResult = f.Sut.CreateIntent(ao);
        Assert.Equal(DcaCoordinatorDecision.Accepted, aoResult.Decision);
        f.Dispatch(aoResult.IntentId!.Value, 4);
        f.Fill(aoResult.IntentId.Value, 4, 5, "fill-ao1", 1m, terminal: true);
        var evidence = new DcaLadderExhaustionEvidence(f.Scope, DcaObservationSource.RestSnapshot,
            "beyond-deepest-1", Now, 1, new HashSet<int> { 1 }, true);
        Assert.Equal("LADDER_EXHAUSTED_DEAL_REMAINS_OPEN", f.Sut.MarkLadderExhausted(evidence).Code);
        Assert.True(f.Sut.IsLadderExhausted);
        Assert.False(f.Sut.IsQuarantined);
        Assert.Equal(2m, f.Sut.ExposureQuantity);
    }

    [Fact]
    public void Take_profit_replacement_waits_for_prior_exit_terminal_evidence()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "tp-base", 1m, terminal: true);
        var tp = f.Create(OrderIntentKind.TakeProfit, 3, 3);
        f.Dispatch(tp, 4);
        Assert.Equal("PRIOR_EXIT_NOT_TERMINAL", f.Sut.CreateIntent(f.Command(OrderIntentKind.TakeProfit, 4, 5)).Code);
        var terminal = new DcaTerminalOrderObservation(f.Scope, DcaObservationSource.LocalSynthetic,
            "cancel-readback", Now, Guid.NewGuid(), 4, 5, tp, OrderRecordStatus.Cancelled);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Sut.ObserveTerminalOrder(terminal).Decision);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Sut.CreateIntent(f.Command(OrderIntentKind.TakeProfit, 5, 6)).Decision);
    }

    [Fact]
    public void Stop_new_deals_and_unapproved_stop_averaging_are_blocked_without_closing()
    {
        var f = new Fixture();
        Assert.Equal("BOT_STOPPED_NEW_DEALS_BLOCKED", f.Sut.StopBot(0).Code);
        Assert.Equal(DcaCoordinatorDecision.Blocked,
            f.Sut.CheckNewDeal(Fixture.MakeScope(f.Scope.AccountId, f.Scope.BotId, Guid.NewGuid())).Decision);
        Assert.Equal("STOP_AO_POLICY_UNAPPROVED",
            f.Sut.CreateIntent(f.Command(OrderIntentKind.Averaging, 1, 1, risk: f.Risk())).Code);
        Assert.False(f.Sut.IsQuarantined);

        var claimAfterStop = new Fixture();
        var durableEntry = claimAfterStop.Create(OrderIntentKind.Entry, 1, 0);
        Assert.Equal(DcaCoordinatorDecision.Accepted, claimAfterStop.Sut.StopBot(1).Decision);
        Assert.Equal("BOT_STOPPED_NEW_DEALS_BLOCKED", claimAfterStop.Sut.ClaimDispatch(durableEntry, 2).Code);
        Assert.Equal(0, claimAfterStop.Sink.Calls);
    }

    [Fact]
    public void Websocket_hint_cannot_reconcile_and_external_position_mismatch_quarantines()
    {
        var f = new Fixture();
        var hint = f.Reconciliation(DcaObservationSource.WebSocketHint, 0m);
        Assert.Equal("WEBSOCKET_HINT_CANNOT_AUTHORIZE_ACTION", f.Sut.Reconcile(hint).Code);
        var mismatch = f.Reconciliation(DcaObservationSource.RestSnapshot, 1m);
        Assert.Equal("EXTERNAL_POSITION_OR_FILL_MISMATCH", f.Sut.Reconcile(mismatch).Code);
        Assert.True(f.Sut.IsQuarantined);
    }

    [Fact]
    public void Liquidation_evidence_quarantines_the_scope()
    {
        var f = new Fixture();
        var evidence = f.Reconciliation(DcaObservationSource.RestSnapshot, 0m) with { LiquidationConfirmed = true };
        Assert.Equal("LIQUIDATION_QUARANTINE", f.Sut.Reconcile(evidence).Code);
        Assert.True(f.Sut.IsQuarantined);
    }

    [Fact]
    public void Closure_is_only_a_candidate_and_requires_flat_terminal_fills_and_valid_settlement()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "fill-entry", 1m, terminal: true);
        var tp = f.Create(OrderIntentKind.TakeProfit, 3, 3);
        f.Dispatch(tp, 4);
        f.Fill(tp, 4, 5, "fill-exit", 1m, terminal: true);
        var incomplete = f.Closure(new[] { entry, tp }, validSettlement: true) with { ReconciledFillIds = new HashSet<string>() };
        Assert.Equal("FILLS_NOT_RECONCILED", f.Sut.RequestClosure(incomplete).Code);
        var invalidSettlement = f.Closure(new[] { entry, tp }, validSettlement: false) with
        { SettlementReceipt = new DcaSettlementReceipt("wrong", f.Scope.Key, "unverified", Now) };
        Assert.Equal("SETTLEMENT_RECEIPT_INVALID", f.Sut.RequestClosure(invalidSettlement).Code);
        var valid = f.Sut.RequestClosure(f.Closure(new[] { entry, tp }, validSettlement: true));
        Assert.Equal("CANDIDATE_CLOSURE_REQUEST_ONLY", valid.Code);
        Assert.NotNull(valid.ClosureRequest);
        Assert.DoesNotContain("Closed", f.Sut.GetType().GetProperties().Select(p => p.Name));
    }

    [Fact]
    public void Independent_flat_observation_contradicting_attributed_exposure_quarantines()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "fill-open", 1m, terminal: true);
        var contradiction = f.Closure(new[] { entry }, validSettlement: true);
        Assert.Equal("FLAT_OBSERVATION_CONTRADICTS_ATTRIBUTED_EXPOSURE", f.Sut.RequestClosure(contradiction).Code);
        Assert.True(f.Sut.IsQuarantined);
    }

    [Fact]
    public void Unknown_numeric_tp_result_blocks_exit_intent()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "numeric-tp-base", 1m, terminal: true);
        var cmd = f.Command(OrderIntentKind.TakeProfit, 1, 0) with
        { Sequence = 3, ExpectedVersion = 3, Numeric = new DcaNumericEvidence(false, false, null, Now, "unknown") };
        Assert.Equal("NUMERIC_RESULT_UNKNOWN_OR_STALE", f.Sut.CreateIntent(cmd).Code);
    }

    [Fact]
    public void Restart_reconstructs_entry_partial_ao_and_partial_exit_exposure()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0, amount: 2m);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "restart-entry", 2m, terminal: true);
        var ao = f.Command(OrderIntentKind.Averaging, 3, 3, f.Risk(), 10m);
        var aoResult = f.Sut.CreateIntent(ao);
        Assert.Equal(DcaCoordinatorDecision.Accepted, aoResult.Decision);
        f.Dispatch(aoResult.IntentId!.Value, 4);
        f.Fill(aoResult.IntentId.Value, 4, 5, "restart-ao-partial", 3m, terminal: false);
        var tp = f.Command(OrderIntentKind.TakeProfit, 5, 6, amount: 1m);
        var tpResult = f.Sut.CreateIntent(tp);
        Assert.Equal(DcaCoordinatorDecision.Accepted, tpResult.Decision);
        f.Dispatch(tpResult.IntentId!.Value, 7);
        f.Fill(tpResult.IntentId.Value, 6, 8, "restart-exit-partial", .5m, terminal: false);

        var restarted = f.Restart();
        Assert.False(restarted.IsRecoveryBlocked);
        Assert.Equal(4.5m, restarted.ExposureQuantity);
        Assert.Equal(3m, restarted.Intents.Single(x => x.Intent.Id == aoResult.IntentId).ExecutedQuantity);
        Assert.Equal(7m, restarted.Intents.Single(x => x.Intent.Id == aoResult.IntentId).RemainingQuantity);
        Assert.Equal(.5m, restarted.Intents.Single(x => x.Intent.Id == tpResult.IntentId).ExecutedQuantity);
    }

    [Fact]
    public void Restart_preserves_stop_unknown_and_quarantine_restrictions()
    {
        var stopped = new Fixture();
        Assert.Equal("BOT_STOPPED_NEW_DEALS_BLOCKED", stopped.Sut.StopBot(0).Code);
        Assert.True(stopped.Restart().IsBotStopped);

        var unknown = new Fixture();
        var unknownIntent = unknown.Create(OrderIntentKind.Entry, 1, 0);
        Assert.Equal("UNKNOWN_BEFORE_SYNTHETIC_EFFECT", unknown.Sut.ClaimDispatch(unknownIntent, 1).Code);
        Assert.Equal(DcaCoordinatedOrderState.Unknown, unknown.Restart().Intents.Single().State);

        var quarantined = new Fixture();
        var intent = quarantined.Create(OrderIntentKind.Entry, 1, 0);
        quarantined.Dispatch(intent, 1);
        var first = quarantined.Fill(intent, 2, 2, "quarantine-fill", .5m, false);
        Assert.Equal(DcaCoordinatorDecision.Accepted, first.Decision);
        var fill = quarantined.Journal.Recovery!.Fills.Single();
        var conflict = fill with { Quantity = .7m };
        Assert.Equal(DcaCoordinatorDecision.Quarantined, quarantined.Sut.ApplyFill(conflict).Decision);
        Assert.True(quarantined.Restart().IsQuarantined);
    }

    [Fact]
    public void Missing_or_contradictory_recovery_is_explicitly_fail_closed()
    {
        var missing = new Fixture();
        missing.Journal.ReturnMissingRecovery = true;
        var blocked = missing.Restart();
        Assert.True(blocked.IsRecoveryBlocked);
        Assert.Equal("RECOVERY_EVIDENCE_INCOMPLETE", blocked.QuarantineReason);
        Assert.Equal(DcaCoordinatorDecision.Quarantined, blocked.ClaimDispatch(Guid.NewGuid(), 0).Decision);

        var contradictory = new Fixture();
        var entry = contradictory.Create(OrderIntentKind.Entry, 1, 0);
        contradictory.Dispatch(entry, 1);
        contradictory.Fill(entry, 2, 2, "contradiction-fill", 1m, true);
        contradictory.Journal.CorruptExposure = true;
        var restart = contradictory.Restart();
        Assert.True(restart.IsRecoveryBlocked);
        Assert.Equal("RECOVERY_EVIDENCE_CONTRADICTORY", restart.QuarantineReason);
    }

    [Fact]
    public async Task Dispatch_revalidates_freshness_and_competing_claims_authorize_one_effect()
    {
        var stale = new Fixture();
        var staleIntent = stale.Create(OrderIntentKind.Entry, 1, 0);
        stale.CurrentTime = Now.AddMinutes(1);
        Assert.Equal("DISPATCH_EVIDENCE_STALE_OR_MISMATCHED", stale.Sut.ClaimDispatch(staleIntent, 1).Code);
        Assert.Equal(0, stale.Sink.Calls);

        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        using var barrier = new Barrier(2);
        var first = Task.Run(() => { barrier.SignalAndWait(); return f.Sut.ClaimDispatch(intent, 1); });
        var second = Task.Run(() => { barrier.SignalAndWait(); return f.Sut.ClaimDispatch(intent, 1); });
        var results = await Task.WhenAll(first, second);
        Assert.Single(results, x => x.Decision == DcaCoordinatorDecision.Accepted);
        Assert.Equal(1, f.Sink.Calls);

        var multi = new Fixture();
        var sharedIntent = multi.Create(OrderIntentKind.Entry, 1, 0);
        var coordinatorA = multi.Restart();
        var coordinatorB = multi.Restart();
        var sharedStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Task.Run(async () => { await sharedStart.Task; return coordinatorA.ClaimDispatch(sharedIntent, 1); });
        var b = Task.Run(async () => { await sharedStart.Task; return coordinatorB.ClaimDispatch(sharedIntent, 1); });
        sharedStart.SetResult();
        var competingInstanceResults = await Task.WhenAll(a, b);
        Assert.Single(competingInstanceResults, x => x.Decision == DcaCoordinatorDecision.Accepted);
        Assert.Equal(1, multi.Sink.Calls);
    }

    [Fact]
    public void Event_fingerprint_binds_quantity_and_evidence_fields()
    {
        var f = new Fixture();
        var command = f.Command(OrderIntentKind.Entry, 1, 0);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Sut.CreateIntent(command).Decision);
        Assert.Equal(DcaCoordinatorDecision.Duplicate, f.Sut.CreateIntent(command).Decision);
        var changedEvidence = command with { Numeric = command.Numeric with { EvidenceId = "different-numeric-receipt" } };
        Assert.Equal("CONFLICTING_EVENT_ID", f.Sut.CreateIntent(changedEvidence).Code);
        Assert.True(f.Sut.IsQuarantined);
    }

    [Fact]
    public void Cumulative_overfill_is_retained_and_quarantined()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0, amount: 10m);
        f.Dispatch(entry, 1);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Fill(entry, 2, 2, "overfill-a", 6m, false).Decision);
        var overfill = f.Fill(entry, 3, 3, "overfill-b", 5m, true);
        Assert.Equal(DcaCoordinatorDecision.Quarantined, overfill.Decision);
        Assert.Equal("CUMULATIVE_ORDER_OVERFILL_RECORDED_RECOVERY_REQUIRED", overfill.Code);
        Assert.Equal(overfill.Code, f.Sut.QuarantineReason);
        Assert.Equal(overfill.Code, f.Journal.Recovery!.QuarantineReason);
        var restarted = f.Restart();
        Assert.True(restarted.IsQuarantined);
        Assert.Equal(overfill.Code, restarted.QuarantineReason);
        Assert.Equal(11m, restarted.ExposureQuantity);
        Assert.Equal(11m, f.Sut.ExposureQuantity);
        Assert.Equal(2, f.Journal.Recovery!.Fills.Count);
        Assert.Equal(0m, f.Sut.Intents.Single().RemainingQuantity);
    }

    [Fact]
    public void Averaging_progress_uses_durable_fills_and_holds_pending_steps()
    {
        var f = new Fixture();
        var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long,
            DcaAveragingMode.Position, DcaSizingMethod.FixedCoin, "25", "10", "1", 2, "1"));
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "entry", 1m, true);

        var entered = DcaAveragingProgress.FromSnapshot(plan, f.Journal.Recovery!);
        Assert.NotNull(entered);
        Assert.Equal(ExactRational.Parse("100"), entered.AverageEntryPrice);
        Assert.False(entered.CanTrigger(ExactRational.Parse("90.01")));
        Assert.True(entered.CanTrigger(ExactRational.Parse("90")));

        var averaging = f.Create(OrderIntentKind.Averaging, 3, 3);
        f.Dispatch(averaging, 4);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Fill(averaging, 4, 5, "partial", .25m, false).Decision);
        var partial = DcaAveragingProgress.FromSnapshot(plan, f.Journal.Recovery!);
        Assert.NotNull(partial);
        Assert.Equal(ExactRational.Parse("1.25"), partial.Quantity);
        Assert.Null(partial.NextOrder);

        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Fill(averaging, 5, 6, "final", .75m, true).Decision);
        var finished = DcaAveragingProgress.FromSnapshot(plan, f.Journal.Recovery!);
        Assert.NotNull(finished);
        Assert.Equal(2, finished.NextOrder?.Index);
        Assert.Equal(ExactRational.Parse("81"), finished.NextOrder?.Price);
        Assert.Null(DcaAveragingProgress.FromSnapshot(plan, f.Journal.Recovery! with { ExposureQuantity = 3m }));
        var durable = f.Journal.Recovery!;
        var duplicated = durable.Fills.Select((fill, index) => index == 1
            ? fill with { VenueFillId = durable.Fills[0].VenueFillId }
            : fill).ToArray();
        Assert.Null(DcaAveragingProgress.FromSnapshot(plan, durable with { Fills = duplicated }));
    }

    [Fact]
    public void Partial_fill_survives_cancel_and_late_fill_is_recorded_then_quarantined()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "cancel-partial", .4m, false);
        var terminal = new DcaTerminalOrderObservation(f.Scope, DcaObservationSource.LocalSynthetic,
            "cancel-evidence", Now, Guid.NewGuid(), 3, 3, entry, OrderRecordStatus.Cancelled);
        Assert.Equal(DcaCoordinatorDecision.Accepted, f.Sut.ObserveTerminalOrder(terminal).Decision);
        Assert.Equal(.4m, f.Restart().ExposureQuantity);
        var late = f.Fill(entry, 4, 4, "late-after-cancel", .2m, false);
        Assert.Equal("FILL_AFTER_TERMINAL_ORDER_RECORDED_RECONCILIATION_REQUIRED", late.Code);
        Assert.Equal(.6m, f.Sut.ExposureQuantity);
        Assert.Equal(2, f.Journal.Recovery!.Fills.Count);
        Assert.True(f.Restart().IsQuarantined);
    }

    [Fact]
    public void Exit_quantity_is_bounded_and_exit_orders_remain_serial()
    {
        var f = new Fixture();
        var entry = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Dispatch(entry, 1);
        f.Fill(entry, 2, 2, "exit-base", 1m, true);
        Assert.Equal("EXIT_QUANTITY_EXCEEDS_ESTABLISHED_EXPOSURE",
            f.Sut.CreateIntent(f.Command(OrderIntentKind.TakeProfit, 3, 3, amount: 1.1m)).Code);
        var tp = f.Create(OrderIntentKind.TakeProfit, 3, 3, amount: .5m);
        Assert.Equal("PRIOR_EXIT_NOT_TERMINAL", f.Sut.CreateIntent(f.Command(OrderIntentKind.StopLoss, 4, 4, amount: .5m)).Code);
        Assert.Equal(.5m, f.Sut.Intents.Single(x => x.Intent.Id == tp).RemainingQuantity);
    }

    [Fact]
    public void Failed_recovery_write_blocks_external_dispatch()
    {
        var f = new Fixture();
        var intent = f.Create(OrderIntentKind.Entry, 1, 0);
        f.Journal.RejectRecovery = true;
        Assert.Equal("RECOVERY_STATE_NOT_DURABLE", f.Sut.ClaimDispatch(intent, 1).Code);
        Assert.Equal(0, f.Sink.Calls);
        Assert.True(f.Sut.IsRecoveryBlocked);
    }

    private sealed class Fixture
    {
        public readonly DcaExecutionScope Scope = MakeScope();
        public readonly FakeJournal Journal = new();
        public readonly FakeSink Sink = new();
        public readonly FakeSettlementValidator Validator = new();
        public DateTimeOffset CurrentTime = Now;
        public readonly DcaOrderCoordinator Sut;
        public Fixture() => Sut = new DcaOrderCoordinator(Scope, Journal, Sink, Validator, () => CurrentTime);
        public DcaOrderCoordinator Restart() => new(Scope, Journal, Sink, Validator, () => CurrentTime);

        public DcaOrderCommand Command(OrderIntentKind kind, long sequence, long version, DcaRiskEvidence? risk = null, decimal? amount = null)
        {
            var requested = amount ?? (kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss
                ? Math.Min(1m, Sut.ExposureQuantity) : 1m);
            return new(Scope, version, sequence, Guid.NewGuid(), kind,
                kind == OrderIntentKind.Averaging ? 1 : 0, 3, requested, RequestedAmountUnit.VerifiedBaseQuantity,
                "client-" + Guid.NewGuid().ToString("N"), new DcaNumericEvidence(true, true, requested, CurrentTime, "num-1"),
                null, null, kind is OrderIntentKind.Entry or OrderIntentKind.Averaging ? RiskV2(risk ?? Risk(), requested) : null);
        }
        public Guid Create(OrderIntentKind kind, long sequence, long version, DcaRiskEvidence? risk = null, decimal? amount = null)
        {
            var result = Sut.CreateIntent(Command(kind, sequence, version, risk, amount));
            Assert.Equal(DcaCoordinatorDecision.Accepted, result.Decision);
            return result.IntentId!.Value;
        }
        public void Dispatch(Guid id, long version) => Assert.Contains("UNKNOWN_BEFORE_SYNTHETIC_EFFECT", Sut.ClaimDispatch(id, version).Code);
        public DcaCoordinatorResult Fill(Guid id, long sequence, long version, string fillId, decimal quantity, bool terminal)
        {
            var result = Sut.ApplyFill(new DcaFillObservation(Scope, DcaObservationSource.LocalSynthetic, "synthetic-fill",
                Now, Guid.NewGuid(), sequence, version, id, fillId, quantity,
                RequestedAmountUnit.VerifiedBaseQuantity, 100m, Now, terminal));
            if (result.Decision == DcaCoordinatorDecision.Accepted) Journal.Fills.Add(fillId);
            return result;
        }
        public DcaRiskEvidence Risk() => new(true, true, 200m, CurrentTime, "risk-1", Scope.Key);
        private DcaRiskContractV2 RiskV2(DcaRiskEvidence old, decimal baseQuantity)
        {
            var values = Enum.GetValues<DcaRiskDimension>().Select(d => new DcaRiskValue(d, d switch
            {
                DcaRiskDimension.ManagedBudget => "1000", DcaRiskDimension.PlannedQuoteNotional => baseQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DcaRiskDimension.CandidateModeledLoss => old.ExactAllowance < 10m ? "11" : "10",
                DcaRiskDimension.RemainingO2LossCapacity => old.ExactAllowance < 10m ? "5" : "50",
                DcaRiskDimension.RequiredMargin => "20", DcaRiskDimension.AvailableMargin => "100",
                DcaRiskDimension.ProtectedFloor => "100", DcaRiskDimension.ReferencePrice => "1", _ => "0"
            }, d == DcaRiskDimension.ReferencePrice ? "USDT_PER_BASE" : "USDT", "USDT")).ToArray();
            var result = new DcaRiskContractV2(2, "fixture", Scope.AccountId.ToString("N"), Scope.Environment,
                old.ScopeKey, old.EvidenceId, 1, old.ObservedAtUtc, old.ObservedAtUtc.AddSeconds(30), "synthetic", values, "");
            return result with { Digest = DcaRiskContractV2.ComputeDigest(result) };
        }
        public DcaReconciliationEvidence Reconciliation(DcaObservationSource source, decimal quantity) =>
            new(Scope, source, "recon-1", Now, true, true, quantity,
                Journal.Records.SelectMany(_ => Array.Empty<string>()).ToHashSet(StringComparer.Ordinal));
        public DcaClosureEvidence Closure(Guid[] ids, bool validSettlement) =>
            new(new DcaReconciliationEvidence(Scope, DcaObservationSource.RestSnapshot, "flat-1", Now, true, true, 0m,
                    Journal.Fills.ToHashSet(StringComparer.Ordinal)),
                ids.ToHashSet(), Journal.Fills.ToHashSet(StringComparer.Ordinal),
                new DcaSettlementReceipt("settle-1", Scope.Key, "settlement-proof", Now));
        public static DcaExecutionScope MakeScope(Guid? account = null, Guid? bot = null, Guid? deal = null) =>
            DcaExecutionScope.Create(account ?? Guid.NewGuid(), "Synthetic", "BTCUSDT", bot ?? Guid.NewGuid(), deal ?? Guid.NewGuid(), 1,
                StrategyVersion.Create(Guid.NewGuid(), 1, "{}", Now), PositionSide.Long);
    }

    private sealed class FakeJournal : IDcaIntentJournal
    {
        private readonly object _gate = new();
        private DcaRecoverySnapshot? _recovery;
        public List<DcaScopedIntent> Records { get; } = [];
        public List<string> Fills { get; } = [];
        public Dictionary<Guid, string> Events { get; } = [];
        public bool RejectPersist { get; set; }
        public bool RejectRecovery { get; set; }
        public bool ReturnMissingRecovery { get; set; }
        public bool CorruptExposure { get; set; }
        public DcaRecoverySnapshot? Recovery => _recovery;
        public DcaJournalResult PersistIntent(DcaScopedIntent intent)
        {
            lock (_gate)
            {
                if (RejectPersist || (_recovery?.Version ?? 0) != intent.AggregateVersion - 1) return new(false, "");
                Records.Add(intent); Events[intent.CreationEventId] = intent.CommandFingerprint;
                return new(true, "memory-write");
            }
        }
        public DcaJournalResult MarkUnknownBeforeEffect(Guid intentId, string scopeKey, long expectedAggregateVersion)
        {
            lock (_gate)
            {
            if ((_recovery?.Version ?? 0) != expectedAggregateVersion) return new(false, "stale-version");
            var index = Records.FindIndex(x => x.Intent.Id == intentId);
            if (index < 0 || Records[index].Scope.Key != scopeKey) return new(false, "");
            var claimed = Records[index] with { State = DcaCoordinatedOrderState.Unknown,
                AggregateVersion = expectedAggregateVersion + 1 };
            Records[index] = claimed;
            if (_recovery is not null)
            {
                var intents = _recovery.Intents.Select(x => x.Intent.Id == intentId ? claimed : x).ToArray();
                _recovery = _recovery with { Version = expectedAggregateVersion + 1, Intents = intents };
            }
            return new(true, "memory-unknown-write");
            }
        }
        public DcaJournalResult PersistObservation(DcaRecoverySnapshot snapshot, Guid eventId, string fingerprint,
            long expectedAggregateVersion)
        {
            lock (_gate)
            {
                if ((_recovery?.Version ?? 0) != expectedAggregateVersion) return new(false, "stale-version");
                if (snapshot.Version != expectedAggregateVersion + 1 ||
                    !snapshot.EventFingerprints.TryGetValue(eventId, out var stored) || stored != fingerprint)
                    return new(false, "invalid-snapshot");
                _recovery = snapshot;
                Records.Clear(); Records.AddRange(snapshot.Intents);
                Events.Clear(); foreach (var item in snapshot.EventFingerprints) Events[item.Key] = item.Value;
                Fills.Clear(); Fills.AddRange(snapshot.Fills.Select(x => x.VenueFillId));
                return new(true, "memory-observation-write");
            }
        }
        public IReadOnlyList<DcaScopedIntent> LoadScope(string scopeKey)
        { lock (_gate) return Records.Where(x => x.Scope.Key == scopeKey).ToArray(); }
        public IReadOnlyDictionary<Guid, string> LoadEventFingerprints(string scopeKey)
        { lock (_gate) return Records.Any(x => x.Scope.Key == scopeKey) ? new Dictionary<Guid, string>(Events) : new Dictionary<Guid, string>(); }
        public DcaRecoverySnapshot? LoadRecovery(string scopeKey)
        {
            lock (_gate)
            {
                if (ReturnMissingRecovery) return null;
                var snapshot = _recovery ?? new DcaRecoverySnapshot(scopeKey, true, 0, 0, Array.Empty<DcaScopedIntent>(),
                    new Dictionary<Guid, string>(), Array.Empty<DcaFillObservation>(), 0m, true, false, false, null, false, null);
                return CorruptExposure ? snapshot with { ExposureQuantity = snapshot.ExposureQuantity + 1m } : snapshot;
            }
        }
        public DcaJournalResult PersistRecovery(DcaRecoverySnapshot snapshot, long expectedAggregateVersion)
        {
            lock (_gate)
            {
                if (RejectRecovery) return new(false, "rejected");
                if ((_recovery?.Version ?? 0) != expectedAggregateVersion &&
                    (_recovery?.Version ?? -1) != snapshot.Version)
                    return new(false, "stale-version");
                _recovery = snapshot;
                Records.Clear(); Records.AddRange(snapshot.Intents);
                Events.Clear(); foreach (var item in snapshot.EventFingerprints) Events[item.Key] = item.Value;
                Fills.Clear(); Fills.AddRange(snapshot.Fills.Select(x => x.VenueFillId));
                return new(true, "memory-recovery-write");
            }
        }
    }
    private sealed class FakeSink : IDcaSyntheticOrderSink
    {
        public int Calls { get; private set; }
        public bool ThrowOnDispatch { get; set; }
        public void Dispatch(DcaScopedIntent intent) { Calls++; if (ThrowOnDispatch) throw new IOException("synthetic lost acknowledgement"); }
    }
    private sealed class FakeSettlementValidator : IDcaSettlementReceiptValidator
    {
        public bool IsValid(DcaExecutionScope scope, DcaSettlementReceipt receipt) =>
            receipt.ScopeKey == scope.Key && receipt.ReceiptId == "settle-1";
    }
}
