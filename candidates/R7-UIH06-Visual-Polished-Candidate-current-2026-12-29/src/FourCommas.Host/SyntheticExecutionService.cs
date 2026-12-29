using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

public sealed record SyntheticExecutionView(Guid BotId, Guid DealId, Guid IntentId, Guid OperationId,
    string CoordinatorState, string IntentState, string ReservationState,
    string SettlementDisposition, IReadOnlyList<string> FinancialEventIdentities,
    string RiskContractDigest, string NumericSnapshotDigest, DateTimeOffset CompletedAtUtc);

public sealed record SyntheticAveragingProgressView(Guid DealId, string State,
    string? PositionQuantity, string? AverageEntryNumerator, string? AverageEntryDenominator,
    int? NextAveragingOrder, string? NextAveragingThreshold);

public sealed record SyntheticAveragingExecutionView(Guid DealId, Guid IntentId, Guid OperationId,
    int LadderIndex, string CoordinatorState, string PositionQuantity,
    string AverageEntryNumerator, string AverageEntryDenominator, string ReservationState,
    string RiskContractDigest, string NumericSnapshotDigest, string FillEventIdentity,
    IReadOnlyList<string> FinancialEventIdentities, bool Replayed);

/// <summary>One local synthetic entry workflow composed from the approved offline product components.</summary>
public sealed partial class SyntheticExecutionService(IDbContextFactory<TradingDbContext> contextFactory,
    ProductWorkspaceService workspace, LocalAccountBoundary accountBoundary,
    SyntheticExecutionAuthority riskAuthority, SqliteDcaIntentJournal coordinatorJournal,
    CoordinatorIntentProjection projection, OfflineBcdWorkflowService bcdWorkflow,
    SqliteSyntheticCReservationStore cStore, OfflineBcdFinancialIntegrationService financialIntegration,
    SyntheticStartupReconciliation recoveryState, SyntheticRecoveryEngine recoveryEngine,
    SyntheticExitFixturePolicy? exitPolicy = null, TimeProvider? exitClock = null, SyntheticHostSettlementService? settlementService = null)
{
    public async Task<SyntheticAveragingProgressView> ReadAveragingProgressAsync(Guid dealId,
        CancellationToken cancellationToken = default)
    {
        await recoveryState.Gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dealId &&
                x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment &&
                x.Environment == "SYNTHETIC", cancellationToken);
            if (deal is null)
                return new SyntheticAveragingProgressView(dealId, "NOT_FOUND", null, null, null, null, null);
            if (deal.State != "SyntheticOpen" || !recoveryState.Snapshot.MutationsAllowed)
                return new SyntheticAveragingProgressView(dealId, "RECONCILIATION_REQUIRED",
                    null, null, null, null, null);

            DcaPlan plan;
            try { (_, plan) = SyntheticDealConfigurationSnapshot.Read(deal); }
            catch (InvalidDataException)
            {
                return new SyntheticAveragingProgressView(dealId, "ORDER_EVIDENCE_UNAVAILABLE",
                    null, null, null, null, null);
            }

            var scope = CreateScope(deal);
            var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key);
            if (snapshot is null || snapshot.Intents.Any(x => x.Scope != scope))
                return new SyntheticAveragingProgressView(dealId, "ORDER_EVIDENCE_UNAVAILABLE",
                    null, null, null, null, null);

            var progress = DcaAveragingProgress.FromSnapshot(plan, snapshot);
            if (progress is null)
                return new SyntheticAveragingProgressView(dealId, "POSITION_UNVERIFIED",
                    null, null, null, null, null);

            return new SyntheticAveragingProgressView(dealId, "POSITION_VERIFIED",
                progress.Quantity.ToCanonicalDecimal(), progress.AverageEntryPrice.Numerator.ToString(),
                progress.AverageEntryPrice.Denominator.ToString(), progress.NextOrder?.Index,
                progress.NextOrder?.Price.ToCanonicalDecimal());
        }
        finally { recoveryState.Gate.Release(); }
    }

    public async Task<IResult> GetAveragingProgressAsync(Guid dealId, CancellationToken cancellationToken)
    {
        var progress = await ReadAveragingProgressAsync(dealId, cancellationToken);
        return progress.State switch
        {
            "NOT_FOUND" => Results.NotFound(new { code = "SYNTHETIC_DEAL_NOT_FOUND" }),
            "POSITION_VERIFIED" => Results.Ok(new
            {
                progress.DealId,
                quantity = progress.PositionQuantity,
                averageEntry = new
                {
                    numerator = progress.AverageEntryNumerator,
                    denominator = progress.AverageEntryDenominator
                },
                nextLadderIndex = progress.NextAveragingOrder,
                nextThreshold = progress.NextAveragingThreshold
            }),
            _ => Results.Conflict(new { code = $"SYNTHETIC_{progress.State}" })
        };
    }

    public async Task<SyntheticExecutionView> ActivateEntryAsync(Guid botId,
        CancellationToken cancellationToken = default)
    {
        SyntheticExecutionView? result = null;
        Exception? failure = null;
        await recoveryState.Gate.WaitAsync(cancellationToken);
        try
        {
            result = await ActivateEntryCoreAsync(botId, cancellationToken);
        }
        catch (Exception ex)
        {
            recoveryState.MarkNeedsReconciliation(Guid.Empty, "activation-interrupted", ex.Message);
            failure = ex;
        }
        finally
        {
            recoveryState.Gate.Release();
        }

        try { await recoveryEngine.ReconcileAsync(cancellationToken); }
        catch when (failure is not null) { }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result!;
    }

    public async Task<SyntheticAveragingExecutionView> ExecuteAveragingOrderAsync(Guid dealId, int ladderIndex,
        CancellationToken cancellationToken = default)
    {
        SyntheticAveragingExecutionView? result = null;
        Exception? failure = null;
        var recoveryRequired = false;
        await recoveryState.Gate.WaitAsync(cancellationToken);
        try
        {
            result = await ExecuteAveragingOrderCoreAsync(dealId, ladderIndex, cancellationToken);
        }
        catch (ProductInputException ex)
        {
            failure = ex;
        }
        catch (Exception ex)
        {
            recoveryState.MarkNeedsReconciliation(dealId, "averaging-interrupted", ex.Message);
            recoveryRequired = true;
            failure = ex;
        }
        finally
        {
            recoveryState.Gate.Release();
        }

        if (recoveryRequired)
        {
            try { await recoveryEngine.ReconcileAsync(cancellationToken); }
            catch { }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

        try { await recoveryEngine.ReconcileAsync(cancellationToken); }
        catch (Exception ex)
        {
            recoveryState.MarkNeedsReconciliation(dealId, "averaging-reconciliation-failed", ex.Message);
            throw;
        }
        return result!;
    }

    private async Task<SyntheticAveragingExecutionView> ExecuteAveragingOrderCoreAsync(Guid dealId,
        int ladderIndex, CancellationToken cancellationToken)
    {
        if (dealId == Guid.Empty || ladderIndex < 1 || !accountBoundary.IsConfigured ||
            accountBoundary.Environment != "SYNTHETIC")
            throw new ProductInputException("dealId", "SYNTHETIC_SCOPE_INVALID",
                "A configured synthetic account and positive averaging index are required.");
        if (!recoveryState.Snapshot.MutationsAllowed)
            throw new ProductInputException("recovery", "SYNTHETIC_RECOVERY_HELD",
                "Averaging is held while interrupted or inconsistent lifecycle records need review.");

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dealId &&
            x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment &&
            x.Environment == "SYNTHETIC", cancellationToken);
        if (deal is null)
            throw new ProductInputException("dealId", "SYNTHETIC_DEAL_NOT_FOUND", "Synthetic deal does not exist in this local account.");
        if (deal.State != "SyntheticOpen")
            throw new ProductInputException("dealId", "SYNTHETIC_DEAL_NOT_OPEN", "Only a reconciled synthetic open deal can advance averaging.");

        BotConfigurationRequest configuration;
        DcaPlan plan;
        try { (configuration, plan) = SyntheticDealConfigurationSnapshot.Read(deal); }
        catch (InvalidDataException ex)
        { throw new ProductInputException("configuration", "SYNTHETIC_CONFIGURATION_INVALID", ex.Message); }
        if (configuration.Side != "Long" || ladderIndex > plan.AveragingOrderCount)
            throw new ProductInputException("ladderIndex", "SYNTHETIC_AO_OUTSIDE_PLAN", "The averaging index is outside the immutable LONG plan.");

        var scope = CreateScope(deal);
        var current = coordinatorJournal.FindExistingRecovery(scope.Key);
        if (current is null || current.Intents.Any(x => x.Scope != scope))
            throw new ProductInputException("recovery", "SYNTHETIC_ORDER_EVIDENCE_UNAVAILABLE", "The complete coordinator order history is unavailable.");

        if (current.Intents.Any(x => x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss))
            throw new ProductInputException("recovery", "SYNTHETIC_EXIT_HELD",
                "An exit intent exists. Further averaging is held for reconciliation.");

        var existing = current.Intents.SingleOrDefault(x => x.Intent.Kind == OrderIntentKind.Averaging &&
            x.LadderIndex == ladderIndex);
        if (existing is not null)
        {
            if (existing.State != DcaCoordinatedOrderState.Filled)
                throw new ProductInputException("ladderIndex", "SYNTHETIC_AO_NOT_TERMINALLY_FILLED",
                    "An existing averaging intent is pending or UNKNOWN and will not be retried.");
            return await ReplayAveragingResultAsync(deal, scope, plan, existing, cancellationToken);
        }

        var progress = DcaAveragingProgress.FromSnapshot(plan, current);
        if (progress?.NextOrder is null || progress.NextOrder.Index != ladderIndex)
            throw new ProductInputException("ladderIndex", "SYNTHETIC_AO_SEQUENCE_INVALID",
                "Only the next unfilled averaging order in the durable plan can be authorized.");
        var plannedOrder = progress.NextOrder;

        var riskSnapshot = await SyntheticO2CommitmentSnapshotBuilder.ReadAsync(contextFactory,
            accountBoundary, coordinatorJournal, cStore, deal.Id, cancellationToken);
        var admission = riskAuthority.AdmitPlan(scope, plan, plannedOrder, riskSnapshot, riskSnapshot.Revision);
        if (!admission.Admitted || admission.RiskContract is null)
            throw new ProductInputException("risk", admission.Code,
                "The complete synthetic O-2 snapshot did not admit this averaging step.");
        if (ExactRational.Parse(admission.BaseQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture)) != plannedOrder.CoinQuantity)
            throw new ProductInputException("quantity", "SYNTHETIC_ORDER_QUANTITY_NOT_EXACT",
                "The controlled numeric adapter cannot represent the planned quantity without rounding.");

        var sink = new RecordingSyntheticSink();
        var coordinator = new DcaOrderCoordinator(scope, coordinatorJournal, sink,
            RejectSyntheticClosureValidator.Instance, () => DateTimeOffset.UtcNow);
        var clientOrderId = $"r7-{deal.Id:N}-ao{ladderIndex}";
        var created = coordinator.CreateIntent(new DcaOrderCommand(scope, coordinator.Version,
            current.Sequence + 1, DeterministicGuid($"r7-coordinator-create|{deal.Id:N}|ao{ladderIndex}"),
            OrderIntentKind.Averaging, ladderIndex, plan.AveragingOrderCount, admission.BaseQuantity,
            RequestedAmountUnit.VerifiedBaseQuantity, clientOrderId,
            new DcaNumericEvidence(true, true, admission.BaseQuantity, admission.ObservedAtUtc,
                $"session-d:{admission.SnapshotDigest}"), null, null, admission.RiskContract));
        if (created.Decision != DcaCoordinatorDecision.Accepted || created.IntentId is null)
            throw new ProductInputException("coordinator", created.Code,
                "The durable Coordinator did not accept the independently authorized averaging step.");
        var intentId = created.IntentId.Value;
        R6SyntheticCrashInjection.Hit("after-coordinator-intent-persisted", deal.Id, intentId, null);
        var scopedIntent = coordinator.Intents.Single(x => x.Intent.Id == intentId);
        var projected = await projection.ReconcileAsync(scope.Key, intentId,
            cancellationToken: cancellationToken);
        if (projected.Status != CoordinatorProjectionStatus.Projected)
            throw new InvalidDataException($"Coordinator-to-W5 averaging projection failed: {projected.Status} {projected.Detail}");
        R6SyntheticCrashInjection.Hit("after-w5-projection", deal.Id, intentId, null);

        var quote = plannedOrder.QuoteNotional;
        var quoteText = quote.ToCanonicalDecimal();
        var quoteNumeric = SyntheticSessionDNumericAdapter.Divide(quoteText, "1");
        if (quoteNumeric.Status != "ExactResult" || quoteNumeric.Value is null ||
            ExactRational.Parse(quoteNumeric.Value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) != quote)
            throw new InvalidDataException("Session D could not preserve the exact averaging quote reservation.");
        var canonicalDInput = $"r3.3|quote-notional-normalization|{quoteText}|USDT|risk:{admission.RiskContract.Digest}";
        var dResultJson = JsonSerializer.Serialize(new DResultEnvelopeV1(1, quoteNumeric.Status,
            OfflineDResultAdapter.ComputeInputDigest(canonicalDInput), quote.Numerator.ToString(),
            quote.Denominator.ToString(), true));
        var decisionDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dResultJson))).ToLowerInvariant();
        var operationId = DeterministicGuid($"r3.3-operation|{intentId:N}");
        var request = new BcReservationReceiptRequestV1(new BcReservationReceiptScopeV1(
                accountBoundary.AccountId, scope.Environment, deal.Id, scope.Generation, scope.Strategy.Version,
                intentId, clientOrderId), operationId, quote.Numerator.ToString(), quote.Denominator.ToString(),
            riskSnapshot.Revision, $"r7-o2-{riskSnapshot.Revision}-{admission.SnapshotDigest[..12]}",
            admission.SnapshotDigest, 1, deal.ConfigurationVersion, decisionDigest);
        var heldReceipt = await bcdWorkflow.ReserveAndBindAsync(intentId, 1, request,
            dResultJson, canonicalDInput, cancellationToken,
            point => R6SyntheticCrashInjection.Hit(point, deal.Id, intentId, operationId));

        var dispatch = coordinator.ClaimDispatch(intentId, coordinator.Version);
        if (dispatch.Decision != DcaCoordinatorDecision.Accepted || !sink.Contains(intentId))
            throw new InvalidDataException($"Synthetic averaging dispatch gate did not complete: {dispatch.Code}.");
        R6SyntheticCrashInjection.Hit("after-dispatch-claim-unknown", deal.Id, intentId, operationId);
        var afterCreate = coordinatorJournal.FindExistingRecovery(scope.Key)
            ?? throw new InvalidDataException("Averaging coordinator snapshot disappeared after dispatch claim.");
        var acknowledgementEventId = DeterministicGuid($"r7-synthetic-ack|{intentId:N}");
        var acknowledgedAt = DateTimeOffset.UtcNow;
        var acknowledgement = coordinator.ObserveAcknowledgement(scope, DcaObservationSource.LocalSynthetic,
            acknowledgedAt, acknowledgementEventId, afterCreate.Sequence + 1, coordinator.Version, intentId,
            $"synthetic-venue-ack:{acknowledgementEventId:N}");
        if (acknowledgement.Decision != DcaCoordinatorDecision.Accepted)
            throw new InvalidDataException($"Coordinator rejected its synthetic averaging acknowledgement: {acknowledgement.Code}.");
        R6SyntheticCrashInjection.Hit("after-acknowledgement-persisted", deal.Id, intentId, operationId);

        var afterAcknowledgement = coordinatorJournal.FindExistingRecovery(scope.Key)
            ?? throw new InvalidDataException("Averaging coordinator snapshot disappeared after acknowledgement.");
        // A bounded local fixture publishes two attributable prefixes when decimal quantity permits.
        // Interrupted partial orders remain held by the existing recovery preflight.
        var fillEventId = DeterministicGuid($"r7-synthetic-fill|{intentId:N}");
        var quantity = admission.BaseQuantity;
        var firstQuantity = quantity / 2m;
        var parts = firstQuantity > 0m && firstQuantity < quantity && firstQuantity + (quantity - firstQuantity) == quantity
            ? new[] { firstQuantity, quantity - firstQuantity } : new[] { quantity };
        var financial = new List<FinancialEventAppendResult>();
        for (var index = 0; index < parts.Length; index++)
        {
            var terminal = index == parts.Length - 1;
            var eventId = terminal ? fillEventId : DeterministicGuid($"r7-synthetic-fill-part|{intentId:N}|{index}");
            var latest = coordinatorJournal.FindExistingRecovery(scope.Key)
                ?? throw new InvalidDataException("Averaging coordinator snapshot disappeared before fill.");
            var filledAt = DateTimeOffset.UtcNow;
            R6SyntheticCrashInjection.Hit(terminal ? "before-averaging-terminal-fill" : "before-averaging-partial-fill",
                deal.Id, intentId, operationId);
            var fill = coordinator.ApplyFill(new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic,
                $"synthetic-venue-fill-evidence:{eventId:N}", filledAt, eventId,
                latest.Sequence + 1, coordinator.Version, intentId,
                $"synthetic-venue-fill:{eventId:N}", parts[index],
                RequestedAmountUnit.VerifiedBaseQuantity,
                decimal.Parse(plannedOrder.Price.ToCanonicalDecimal(), System.Globalization.CultureInfo.InvariantCulture),
                filledAt, terminal));
            if (fill.Decision != DcaCoordinatorDecision.Accepted)
                throw new InvalidDataException($"Coordinator rejected its synthetic averaging fill: {fill.Code}.");
            R6SyntheticCrashInjection.Hit("after-fill-persisted", deal.Id, intentId, operationId);
            R6SyntheticCrashInjection.Hit(terminal ? "before-averaging-terminal-b06" : "before-averaging-partial-b06",
                deal.Id, intentId, operationId);
            financial = (await financialIntegration.PostSyntheticOrderFillProgressAsync(coordinatorJournal,
                scope, intentId, request, cancellationToken,
                point => R6SyntheticCrashInjection.Hit(point, deal.Id, intentId, operationId))).ToList();
            R6SyntheticCrashInjection.Hit(terminal ? "after-averaging-terminal-b06-before-projection" : "after-averaging-partial-b06",
                deal.Id, intentId, operationId);
        }
        var disposition = await cStore.ReadDispositionSnapshotAsync(operationId, cancellationToken);
        if (disposition is null || disposition.ReservationReceipt != heldReceipt || disposition.CurrentStatus != "HELD")
            throw new InvalidDataException("Averaging financial posting completed without the current HELD C reservation.");

        var updated = await db.Deals.Where(x => x.Id == deal.Id && x.AccountId == accountBoundary.AccountId &&
                x.Environment == accountBoundary.Environment && x.State == "SyntheticOpen" && x.Version == deal.Version)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1)
                .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), cancellationToken);
        if (updated != 1)
            throw new DurableIntentConcurrencyException("Synthetic deal changed during averaging execution.");
        R6SyntheticCrashInjection.Hit("after-averaging-deal-version-persisted", deal.Id, intentId, operationId);

        var finalSnapshot = coordinatorJournal.FindExistingRecovery(scope.Key)
            ?? throw new InvalidDataException("Averaging fill has no durable recovery snapshot.");
        var finalProgress = DcaAveragingProgress.FromSnapshot(plan, finalSnapshot)
            ?? throw new InvalidDataException("Averaging fill does not reconcile to exact position quantity and average entry.");
        return BuildAveragingResult(deal.Id, intentId, operationId, ladderIndex, finalProgress,
            disposition.CurrentStatus, admission.RiskContract.Digest, admission.SnapshotDigest,
            fillEventId.ToString("N"), financial.Select(x => x.EventId?.ToString("N") ?? string.Empty).ToArray(), replayed: false);
    }

    private async Task<SyntheticAveragingExecutionView> ReplayAveragingResultAsync(DealRow deal,
        DcaExecutionScope scope, DcaPlan plan, DcaScopedIntent intent, CancellationToken cancellationToken)
    {
        var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key)
            ?? throw new ProductInputException("recovery", "SYNTHETIC_ORDER_EVIDENCE_UNAVAILABLE", "The durable averaging snapshot is missing.");
        var fills = snapshot.Fills.Where(x => x.IntentId == intent.Intent.Id).ToArray();
        if (fills.Length == 0 || !fills.OrderBy(x => x.Sequence).Last().OrderTerminalAfterFill ||
            fills.Count(x => x.OrderTerminalAfterFill) != 1)
            throw new ProductInputException("ladderIndex", "SYNTHETIC_AO_NOT_TERMINALLY_FILLED", "The averaging order has no complete terminal fill evidence.");
        var receipts = await cStore.ListCommittedReceiptsForDealAsync(accountBoundary.AccountId, deal.Id, cancellationToken);
        var receipt = receipts.SingleOrDefault(x => x.Scope.BIntentId == intent.Intent.Id)
            ?? throw new ProductInputException("reservation", "SYNTHETIC_AO_RESERVATION_UNAVAILABLE", "The exact averaging reservation is missing.");
        var disposition = await cStore.ReadDispositionSnapshotAsync(receipt.OperationId, cancellationToken);
        if (disposition is null || disposition.ReservationReceipt != receipt || disposition.CurrentStatus != "HELD")
            throw new ProductInputException("reservation", "SYNTHETIC_AO_RESERVATION_NOT_HELD", "The exact averaging reservation is not held.");
        var request = new BcReservationReceiptRequestV1(receipt.Scope, receipt.OperationId,
            receipt.AmountNumerator, receipt.AmountDenominator, receipt.CapacityVersionBefore,
            receipt.SnapshotId, receipt.SnapshotDigest, receipt.PolicyRevision,
            receipt.ConfigurationRevision, receipt.DecisionDigest);
        var financial = await financialIntegration.PostSyntheticOrderFillProgressAsync(coordinatorJournal,
            scope, intent.Intent.Id, request, cancellationToken);
        var progress = DcaAveragingProgress.FromSnapshot(plan, snapshot)
            ?? throw new ProductInputException("recovery", "SYNTHETIC_POSITION_UNVERIFIED", "The filled averaging position does not reconcile.");
        var riskDigest = intent.DispatchBinding?.RiskV2?.Digest
            ?? throw new ProductInputException("risk", "SYNTHETIC_RISK_EVIDENCE_UNAVAILABLE", "The durable risk contract is missing.");
        var fillEventIdentity = fills.OrderBy(x => x.Sequence).Last().EventId.ToString("N");
        return BuildAveragingResult(deal.Id, intent.Intent.Id, receipt.OperationId, intent.LadderIndex,
            progress, disposition.CurrentStatus, riskDigest,
            intent.DispatchBinding.RiskV2.Provenance.Split(':').Last(), fillEventIdentity,
            financial.Select(x => x.EventId?.ToString("N") ?? string.Empty).ToArray(), replayed: true);
    }

    private static SyntheticAveragingExecutionView BuildAveragingResult(Guid dealId, Guid intentId,
        Guid operationId, int ladderIndex, DcaAveragingProgress progress, string reservationState,
        string riskDigest, string snapshotDigest, string fillEventIdentity,
        IReadOnlyList<string> financialEventIdentities, bool replayed) => new(dealId, intentId,
        operationId, ladderIndex, DcaCoordinatedOrderState.Filled.ToString(),
        progress.Quantity.ToCanonicalDecimal(), progress.AverageEntryPrice.Numerator.ToString(),
        progress.AverageEntryPrice.Denominator.ToString(), reservationState, riskDigest,
        snapshotDigest, fillEventIdentity, financialEventIdentities, replayed);

    private async Task<SyntheticExecutionView> ActivateEntryCoreAsync(Guid botId,
        CancellationToken cancellationToken)
    {
        if (botId == Guid.Empty || !accountBoundary.IsConfigured || accountBoundary.Environment != "SYNTHETIC")
            throw new ProductInputException("botId", "SYNTHETIC_SCOPE_INVALID", "A configured synthetic account and bot are required.");
        if (!recoveryState.Snapshot.MutationsAllowed)
            throw new ProductInputException("recovery", "SYNTHETIC_RECOVERY_HELD",
                "Synthetic activation is held while interrupted or inconsistent lifecycle records need review.");
        var bot = await workspace.GetBotAsync(botId, cancellationToken)
            ?? throw new ProductInputException("botId", "BOT_NOT_FOUND", "Bot does not exist in this local account.");
        if (bot.Configuration.Side != "Long")
            throw new ProductInputException("side", "SYNTHETIC_LONG_ONLY", "The R3.3 synthetic workflow supports LONG entry only.");
        if (ExactRational.Parse(bot.Configuration.InitialPrice) != ExactRational.Parse(riskAuthority.ReferencePriceValue))
            throw new ProductInputException("initialPrice", "SYNTHETIC_PRICE_PROFILE_MISMATCH",
                "The configured reference price must match the Host-controlled synthetic price profile.");

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.Deals.AsNoTracking().AnyAsync(x => x.BotId == botId &&
            x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment,
            cancellationToken);
        if (existing)
            throw new ProductInputException("botId", "SYNTHETIC_DEAL_ALREADY_EXISTS",
                "This bot already has a deal. A second entry is blocked until recovery or closure is implemented.");

        var now = DateTimeOffset.UtcNow;
        var configurationJson = CanonicalJson(bot.Configuration);
        var dealId = Guid.NewGuid();
        var row = new DealRow
        {
            Id = dealId, BotId = bot.Id, AccountId = accountBoundary.AccountId,
            Environment = accountBoundary.Environment, Symbol = bot.Symbol,
            State = "SyntheticPending", ConfigurationSnapshotJson = configurationJson,
            ConfigurationVersion = bot.ConfigurationVersion, Version = 1,
            CreatedAtUtc = now, UpdatedAtUtc = now
        };
        var scope = CreateScope(row);
        var (_, plan) = ProductWorkspaceService.ValidateAndCalculate(bot.Configuration);
        var riskSnapshot = await SyntheticO2CommitmentSnapshotBuilder.ReadAsync(contextFactory,
            accountBoundary, coordinatorJournal, cStore, dealId, cancellationToken);
        var admission = riskAuthority.AdmitPlan(scope, plan, plan.Orders[0], riskSnapshot,
            riskSnapshot.Revision);
        if (!admission.Admitted || admission.RiskContract is null)
            throw new ProductInputException("risk", admission.Code,
                "The Host-controlled synthetic risk authority did not admit this configuration.");

        db.Deals.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        R6SyntheticCrashInjection.Hit("after-deal-persisted", dealId, null, null);

        var sink = new RecordingSyntheticSink();
        var coordinator = new DcaOrderCoordinator(scope, coordinatorJournal, sink,
            RejectSyntheticClosureValidator.Instance, () => DateTimeOffset.UtcNow);
        var clientOrderId = $"r3.3-{dealId:N}-entry";
        var creationEventId = Guid.NewGuid();
        var command = new DcaOrderCommand(scope, coordinator.Version, 1, creationEventId,
            OrderIntentKind.Entry, 0, null, admission.BaseQuantity,
            RequestedAmountUnit.VerifiedBaseQuantity,
            clientOrderId,
            new DcaNumericEvidence(true, true, admission.BaseQuantity, admission.ObservedAtUtc,
                $"session-d:{admission.SnapshotDigest}"),
            null, null, admission.RiskContract);
        var created = coordinator.CreateIntent(command);
        if (created.Decision != DcaCoordinatorDecision.Accepted || created.IntentId is null)
            throw new InvalidDataException($"Coordinator rejected the synthetic entry intent: {created.Code}.");
        var intentId = created.IntentId.Value;
        R6SyntheticCrashInjection.Hit("after-coordinator-intent-persisted", dealId, intentId, null);

        var projected = await projection.ReconcileAsync(scope.Key, intentId,
            cancellationToken: cancellationToken);
        if (projected.Status != CoordinatorProjectionStatus.Projected)
            throw new InvalidDataException($"Coordinator-to-W5 projection failed: {projected.Status} {projected.Detail}");
        R6SyntheticCrashInjection.Hit("after-w5-projection", dealId, intentId, null);

        var quote = plan.Orders[0].QuoteNotional;
        var quoteText = quote.ToCanonicalDecimal();
        var quoteNumeric = SyntheticSessionDNumericAdapter.Divide(quoteText, "1");
        if (quoteNumeric.Status != "ExactResult" || quoteNumeric.Value is null ||
            ExactRational.Parse(quoteNumeric.Value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) != quote)
            throw new InvalidDataException("Session D could not preserve the exact quote-notional reservation amount.");
        var canonicalDInput = $"r3.3|quote-notional-normalization|{quote.ToCanonicalDecimal()}|USDT|risk:{admission.RiskContract.Digest}";
        var dResultJson = JsonSerializer.Serialize(new DResultEnvelopeV1(1, quoteNumeric.Status,
            OfflineDResultAdapter.ComputeInputDigest(canonicalDInput), quote.Numerator.ToString(),
            quote.Denominator.ToString(), true));
        var dDecisionDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dResultJson))).ToLowerInvariant();

        var operationId = DeterministicGuid($"r3.3-operation|{intentId:N}");
        var request = new BcReservationReceiptRequestV1(new BcReservationReceiptScopeV1(
                accountBoundary.AccountId, scope.Environment, dealId, scope.Generation, scope.Strategy.Version,
                intentId, clientOrderId), operationId, quote.Numerator.ToString(), quote.Denominator.ToString(),
            riskSnapshot.Revision, $"r7-o2-{riskSnapshot.Revision}-{admission.SnapshotDigest[..12]}", admission.SnapshotDigest,
            1, bot.ConfigurationVersion, dDecisionDigest);
        var heldReceipt = await bcdWorkflow.ReserveAndBindAsync(intentId, 1, request,
            dResultJson, canonicalDInput, cancellationToken,
            point => R6SyntheticCrashInjection.Hit(point, dealId, intentId, operationId));

        var dispatch = coordinator.ClaimDispatch(intentId, coordinator.Version);
        if (dispatch.Decision != DcaCoordinatorDecision.Accepted || !sink.Contains(intentId))
            throw new InvalidDataException($"Synthetic coordinator dispatch gate did not complete: {dispatch.Code}.");
        R6SyntheticCrashInjection.Hit("after-dispatch-claim-unknown", dealId, intentId, operationId);
        var acknowledgementEventId = DeterministicGuid($"r6-synthetic-ack|{intentId:N}");
        var acknowledgementEvidenceId = $"synthetic-venue-ack:{acknowledgementEventId:N}";
        var acknowledgedAt = DateTimeOffset.UtcNow;
        var acknowledgement = coordinator.ObserveAcknowledgement(scope, DcaObservationSource.LocalSynthetic,
            acknowledgedAt, acknowledgementEventId, 2, coordinator.Version, intentId, acknowledgementEvidenceId);
        if (acknowledgement.Decision != DcaCoordinatorDecision.Accepted)
            throw new InvalidDataException($"Coordinator rejected its synthetic venue acknowledgement: {acknowledgement.Code}.");
        R6SyntheticCrashInjection.Hit("after-acknowledgement-persisted", dealId, intentId, operationId);

        var fillEventId = DeterministicGuid($"r6-synthetic-fill|{intentId:N}");
        var venueFillId = $"synthetic-venue-fill:{fillEventId:N}";
        var filledAt = DateTimeOffset.UtcNow;
        var fillEvidenceId = $"synthetic-venue-fill-evidence:{fillEventId:N}";
        var fill = coordinator.ApplyFill(new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic,
            fillEvidenceId, filledAt, fillEventId, 3, coordinator.Version, intentId, venueFillId,
            admission.BaseQuantity, RequestedAmountUnit.VerifiedBaseQuantity,
            decimal.Parse(riskAuthority.ReferencePriceValue, System.Globalization.CultureInfo.InvariantCulture),
            filledAt, true));
        if (fill.Decision != DcaCoordinatorDecision.Accepted)
            throw new InvalidDataException($"Coordinator rejected its synthetic full fill: {fill.Code}.");
        R6SyntheticCrashInjection.Hit("after-fill-persisted", dealId, intentId, operationId);

        var venueEvidence = new SyntheticCoordinatorVenueEvidenceV1(intentId, scope,
            acknowledgementEventId.ToString("N"), acknowledgementEvidenceId,
            fillEventId.ToString("N"), fillEvidenceId, venueFillId, admission.BaseQuantity,
            decimal.Parse(riskAuthority.ReferencePriceValue, System.Globalization.CultureInfo.InvariantCulture),
            acknowledgedAt, filledAt, true);
        var b06 = await financialIntegration.RunSyntheticAsync(intentId, 1, request,
            dResultJson, canonicalDInput, venueEvidence, cancellationToken,
            point => R6SyntheticCrashInjection.Hit(point, dealId, intentId, operationId));

        row.State = "SyntheticOpen";
        row.Version++;
        row.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        R6SyntheticCrashInjection.Hit("after-deal-open-persisted", dealId, intentId, operationId);
        return new SyntheticExecutionView(bot.Id, dealId, intentId, operationId,
            DcaCoordinatedOrderState.Filled.ToString(), OrderIntentState.Durable.ToString(),
            b06.ReservationDisposition?.CurrentStatus ?? heldReceipt.ReservationStatus,
            b06.SettlementResult.Disposition.ToString(), b06.FinancialEventIdentities,
            admission.RiskContract.Digest, admission.SnapshotDigest, DateTimeOffset.UtcNow);
    }

    internal static DcaExecutionScope CreateScope(DealRow deal)
    {
        var digest = FinancialCanonicalJson.Digest(deal.ConfigurationSnapshotJson);
        var strategyId = DeterministicGuid($"r3.3-strategy|{deal.BotId:N}|{deal.ConfigurationVersion}|{digest}");
        var strategy = StrategyVersion.Create(strategyId, deal.ConfigurationVersion,
            deal.ConfigurationSnapshotJson, deal.CreatedAtUtc);
        var environment = deal.Environment ?? throw new InvalidDataException("Synthetic deal environment is missing.");
        return DcaExecutionScope.Create(deal.AccountId, environment, deal.Symbol,
            deal.BotId, deal.Id, 1, strategy, PositionSide.Long);
    }

    private static string CanonicalJson(object value) => FinancialCanonicalJson.Canonicalize(
        JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private sealed class RecordingSyntheticSink : IDcaSyntheticOrderSink
    {
        private readonly HashSet<Guid> dispatched = [];
        public void Dispatch(DcaScopedIntent intent) => dispatched.Add(intent.Intent.Id);
        public bool Contains(Guid intentId) => dispatched.Contains(intentId);
    }

    private sealed class RejectSyntheticClosureValidator : IDcaSettlementReceiptValidator
    {
        public static RejectSyntheticClosureValidator Instance { get; } = new();
        public bool IsValid(DcaExecutionScope scope, DcaSettlementReceipt receipt) => false;
    }
}
