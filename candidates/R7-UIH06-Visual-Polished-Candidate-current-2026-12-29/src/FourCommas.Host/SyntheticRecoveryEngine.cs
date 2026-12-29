using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

/// <summary>Reconciles the local synthetic lifecycle using the persisted coordinator, W5, C and B06 contracts.</summary>
public sealed class SyntheticRecoveryEngine(
    IDbContextFactory<TradingDbContext> contextFactory,
    LocalAccountBoundary accountBoundary,
    SyntheticExecutionAuthority riskAuthority,
    SyntheticStartupReconciliation state,
    SqliteDcaIntentJournal coordinatorJournal,
    IDurableIntentStore durableStore,
    CoordinatorIntentProjection projection,
    OfflineBcdWorkflowService bcdWorkflow,
    IntentReceiptRecoveryService receiptRecovery,
    SqliteSyntheticCReservationStore cStore,
    OfflineBcdFinancialIntegrationService financialIntegration, SyntheticHostSettlementService? settlementService = null)
{
    private const string RecoveryGuidance = "Keep the operation paused. Preserve UNKNOWN identities and reservations, then reconcile the exact durable evidence before further action.";

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            state.Publish(new SyntheticRecoveryStatus("reconciling", DateTimeOffset.UtcNow,
                0, 0, 0, 0, 0, 0, []));
            if (!accountBoundary.IsConfigured || accountBoundary.Environment != "SYNTHETIC")
            {
                state.Publish(new SyntheticRecoveryStatus("blocked", DateTimeOffset.UtcNow,
                    0, 0, 1, 1, 0, 0, [new SyntheticRecoveryItem(Guid.Empty, "BLOCKED", "unknown",
                        "Configure the authorized local SYNTHETIC account boundary before recovery.")]));
                return;
            }

            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var deals = (await db.Deals.AsNoTracking().Where(x => x.AccountId == accountBoundary.AccountId &&
                x.Environment == accountBoundary.Environment).ToListAsync(cancellationToken))
                .OrderBy(x => x.CreatedAtUtc).ToList();
            var items = new List<SyntheticRecoveryItem>();
            var snapshotsByDeal = new Dictionary<Guid, List<(DcaRecoverySnapshot Snapshot, DcaScopedIntent Intent)>>();
            var invalidScopes = new List<string>();

            foreach (var scopeKey in coordinatorJournal.ListStoredScopeKeys())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var segments = scopeKey.Split('|');
                if (segments.Length < 2 || !Guid.TryParseExact(segments[0], "N", out var scopeAccount))
                {
                    invalidScopes.Add("unparseable-scope");
                    continue;
                }
                if (scopeAccount != accountBoundary.AccountId || segments[1] != accountBoundary.Environment) continue;
                var snapshot = coordinatorJournal.FindExistingRecovery(scopeKey);
                if (snapshot is null || snapshot.ScopeKey != scopeKey)
                {
                    invalidScopes.Add(scopeKey);
                    continue;
                }
                foreach (var intent in snapshot.Intents)
                {
                    if (!snapshotsByDeal.TryGetValue(intent.Intent.DealId, out var matches))
                    {
                        matches = [];
                        snapshotsByDeal.Add(intent.Intent.DealId, matches);
                    }
                    matches.Add((snapshot, intent));
                }
            }

            var dealIds = deals.Select(x => x.Id).ToHashSet();
            foreach (var orphan in snapshotsByDeal.Keys.Where(x => !dealIds.Contains(x)))
                items.Add(new SyntheticRecoveryItem(orphan, "INCONSISTENT_QUARANTINED", "missing-deal",
                    RecoveryGuidance, Detail: "A coordinator intent has no matching account-scoped deal."));
            if (invalidScopes.Count > 0)
                items.Add(new SyntheticRecoveryItem(Guid.Empty, "INCONSISTENT_QUARANTINED", "invalid-coordinator-scope",
                    RecoveryGuidance, Detail: $"{invalidScopes.Count} persisted coordinator scope(s) could not be integrity-validated."));

            // Read every recovery boundary before the first repair write. A damaged or orphaned record in one
            // store must not be discovered only after another store has already created a replacement operation.
            var accountScope = accountBoundary.AccountId.ToString("D");
            var w5Rows = await db.OrderIntents.AsNoTracking().Where(x => x.AccountId == accountBoundary.AccountId)
                .ToListAsync(cancellationToken);
            var orphanW5Count = w5Rows.Count(x => !dealIds.Contains(x.DealId));
            if (orphanW5Count > 0)
                items.Add(new SyntheticRecoveryItem(Guid.Empty, "INCONSISTENT_QUARANTINED", "orphan-w5-intents",
                    RecoveryGuidance, Detail: $"{orphanW5Count} W5 intent(s) have no matching account-scoped deal."));

            var b06Events = await db.FinancialEvents.AsNoTracking().Where(x =>
                x.AccountScope == accountScope && x.Environment == accountBoundary.Environment)
                .ToListAsync(cancellationToken);
            var b06Coverage = await db.FinancialHistoryCoverages.AsNoTracking().Where(x =>
                x.AccountScope == accountScope && x.Environment == accountBoundary.Environment)
                .ToListAsync(cancellationToken);
            var b06Settlements = await db.FinancialSettlementReceipts.AsNoTracking().Where(x =>
                x.AccountScope == accountScope && x.Environment == accountBoundary.Environment)
                .ToListAsync(cancellationToken);
            var hasB06EventConflicts = await db.FinancialEventConflicts.AsNoTracking().AnyAsync(x =>
                x.AccountScope == accountScope && x.Environment == accountBoundary.Environment, cancellationToken);
            var hasB06CoverageConflicts = await db.FinancialHistoryCoverageConflicts.AsNoTracking().AnyAsync(conflict =>
                db.FinancialHistoryCoverages.Any(coverage => coverage.CoverageId == conflict.OriginalCoverageId &&
                    coverage.AccountScope == accountScope && coverage.Environment == accountBoundary.Environment),
                cancellationToken);
            var accountCReceipts = (await cStore.ListCommittedReceiptsForAccountAsync(accountBoundary.AccountId,
                cancellationToken)).Where(x => x.Scope.Environment == accountBoundary.Environment).ToList();

            foreach (var orphanDealId in b06Events.Select(x => x.DealId)
                         .Concat(b06Coverage.Select(x => x.DealId))
                         .Concat(b06Settlements.Select(x => x.DealId))
                         .Concat(accountCReceipts.Select(x => x.Scope.DealId))
                         .Distinct().Where(x => !dealIds.Contains(x)))
                items.Add(new SyntheticRecoveryItem(orphanDealId, "INCONSISTENT_QUARANTINED", "missing-deal",
                    RecoveryGuidance, Detail: "Financial or C reservation evidence has no matching account-scoped deal."));
            if (hasB06EventConflicts)
                items.Add(new SyntheticRecoveryItem(Guid.Empty, "INCONSISTENT_QUARANTINED", "b06-event-conflict",
                    RecoveryGuidance, Detail: "B06 contains a conflicting event for this account and environment."));
            if (hasB06CoverageConflicts)
                items.Add(new SyntheticRecoveryItem(Guid.Empty, "INCONSISTENT_QUARANTINED", "b06-coverage-conflict",
                    RecoveryGuidance, Detail: "B06 contains a conflicting history-coverage record for this account and environment."));

            if (items.Count > 0)
            {
                state.Publish(new SyntheticRecoveryStatus("reconciled-with-holds", DateTimeOffset.UtcNow,
                    0, 0, items.Count, items.Count, 0, items.Count,
                    items.OrderBy(x => x.DealId).ThenBy(x => x.Classification).ToArray()));
                return;
            }

            var b06PreflightIssues = new Dictionary<Guid, string>();
            var multiOrderHolds = new Dictionary<Guid, SyntheticRecoveryItem>();
            var replayAveragingByDeal = new Dictionary<Guid, DcaScopedIntent[]>();
            var replayExitByDeal = new Dictionary<Guid, (DcaExecutionScope Scope, Guid IntentId, BcReservationReceiptRequestV1 Request, IReadOnlySet<Guid> VerifiedHostReceipts)>();
            foreach (var deal in deals)
            {
                var dealEvents = b06Events.Where(x => x.DealId == deal.Id).ToArray();
                var dealCoverage = b06Coverage.Where(x => x.DealId == deal.Id).ToArray();
                var dealSettlements = b06Settlements.Where(x => x.DealId == deal.Id).ToArray();
                var hasB06Evidence = dealEvents.Length > 0 || dealCoverage.Length > 0 || dealSettlements.Length > 0;

                snapshotsByDeal.TryGetValue(deal.Id, out var matches);
                matches ??= [];
                var dealW5Rows = w5Rows.Where(x => x.DealId == deal.Id).ToArray();
                var dealCReceipts = accountCReceipts.Where(x => x.Scope.DealId == deal.Id).ToArray();
                if (matches.Count == 0)
                {
                    if (hasB06Evidence)
                        b06PreflightIssues[deal.Id] = "B06 evidence exists without a matching Coordinator intent.";
                    else if (dealW5Rows.Length > 0)
                        b06PreflightIssues[deal.Id] = "W5 intent exists without a matching Coordinator intent.";
                    else if (dealCReceipts.Length > 0)
                        b06PreflightIssues[deal.Id] = "C reservation exists without a matching Coordinator intent.";
                    continue;
                }
                if (matches.Any(x => x.Intent.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss))
                {
                    var issue = ValidateMultiOrderStructure(deal, matches);
                    var exits = matches.Where(x => x.Intent.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss).ToArray();
                    var entries = matches.Where(x => x.Intent.Intent.Kind == OrderIntentKind.Entry).ToArray();
                    if (issue is not null || exits.Length != 1 || entries.Length != 1 ||
                        deal.State != "SyntheticOpen" ||
                        matches.Any(x => x.Intent.State == DcaCoordinatedOrderState.Unknown))
                    {
                        multiOrderHolds[deal.Id] = new SyntheticRecoveryItem(deal.Id, "UNKNOWN_HELD", deal.State,
                            RecoveryGuidance, Detail: issue ?? "Exit dispatch or scope remains unresolved.");
                        continue;
                    }
                    var exit = exits[0].Intent;
                    if (exit.State is not (DcaCoordinatedOrderState.PartiallyFilled or DcaCoordinatedOrderState.Filled) ||
                        !dealW5Rows.Any(x => x.Id == exit.Intent.Id))
                    {
                        multiOrderHolds[deal.Id] = new SyntheticRecoveryItem(deal.Id, "RECONCILIATION_REQUIRED",
                            deal.State, RecoveryGuidance, exit.Intent.Id, Detail: "Exit has no attributable durable fill.");
                        continue;
                    }
                    var entryId = entries[0].Intent.Intent.Id;
                    var receipt = dealCReceipts.SingleOrDefault(x => x.Scope.BIntentId == entryId);
                    try
                    {
                        if (receipt is null || dealCReceipts.Any(x => !matches.Any(m => m.Intent.Intent.Id == x.Scope.BIntentId)) ||
                            dealW5Rows.Any(x => !matches.Any(m => m.Intent.Intent.Id == x.Id)) ||
                            dealSettlements.Count(x => x.SourceContractRevision != "4COMMAS.HostSyntheticSettlement.v1") != 1)
                            throw new InvalidDataException("Exit position evidence is incomplete.");
                        var legacy = dealSettlements.Single(x => x.SourceContractRevision != "4COMMAS.HostSyntheticSettlement.v1");
                        var legacyScope = $"synthetic-deal:{deal.Id:N}:intent:{entryId:N}:operation:{receipt.OperationId:N}";
                        if (legacy.SettlementIdentity != $"synthetic-r3.3:{entryId:N}:{receipt.OperationId:N}" ||
                            legacy.Revision != 1 || legacy.DealScope != legacyScope ||
                            dealCoverage.Any(x => x.DealScope != legacyScope))
                            throw new InvalidDataException("Legacy exit position settlement scope is invalid.");
                        var legacyReceipt = await new FinancialEventStore(contextFactory)
                            .ReadSettlementAsync(legacy.SettlementIdentity, legacy.Revision, cancellationToken);
                        if (legacyReceipt?.ReceiptDigest != legacy.ReceiptDigest)
                            throw new InvalidDataException("Legacy exit position settlement integrity is invalid.");
                        var coverageLinks = await db.FinancialSettlementReceiptCoverages.AsNoTracking()
                            .Where(x => x.ReceiptId == legacy.Id).Select(x => x.CoverageId).ToListAsync(cancellationToken);
                        if (!coverageLinks.ToHashSet().SetEquals(dealCoverage.Select(x => x.CoverageId)))
                            throw new InvalidDataException("Legacy exit position coverage set is invalid.");
                        var hostReceipts = dealSettlements.Where(x => x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1").ToArray();
                        if (hostReceipts.Length > 0)
                        {
                            var verified = settlementService is null ? null :
                                await settlementService.ValidateRecoveryPrefixAsync(exit.Scope, cancellationToken);
                            if (verified?.Disposition != FinancialSettlementDisposition.ExactReplay ||
                                verified.ReceiptId != hostReceipts.OrderByDescending(x => x.Revision).First().Id ||
                                hostReceipts.Select(x => x.SettlementIdentity).Distinct().Count() != 1)
                                throw new InvalidDataException("Host exit settlement integrity is unresolved.");
                        }
                        var request = new BcReservationReceiptRequestV1(receipt.Scope, receipt.OperationId,
                            receipt.AmountNumerator, receipt.AmountDenominator, receipt.CapacityVersionBefore,
                            receipt.SnapshotId, receipt.SnapshotDigest, receipt.PolicyRevision,
                            receipt.ConfigurationRevision, receipt.DecisionDigest);
                        foreach (var held in dealCReceipts)
                        {
                            var op = await durableStore.FindOperationAsync(held.Scope.BIntentId, cancellationToken);
                            var heldBinding = await durableStore.FindReceiptBindingAsync(held.Scope.BIntentId, cancellationToken);
                            var disposition = await cStore.ReadDispositionSnapshotAsync(held.OperationId, cancellationToken);
                            if (op?.State != "Reconciled" || op.OperationId != held.OperationId ||
                                heldBinding?.OperationId != op.OperationId || heldBinding.RequestDigest != op.RequestDigest ||
                                heldBinding.ReceiptId != held.ReceiptId.ToString("D") ||
                                disposition?.CurrentStatus != "HELD" || disposition.ReservationReceipt != held)
                                throw new InvalidDataException("Exit position reservation binding is unresolved.");
                        }
                        var exitSnapshot = coordinatorJournal.FindExistingRecovery(exit.Scope.Key)
                            ?? throw new InvalidDataException("Exit snapshot missing.");
                        foreach (var fill in exitSnapshot.Fills.Where(x => x.IntentId == exit.Intent.Id))
                            await SyntheticExitProjectionCommit.ValidateAsync(contextFactory, exit.Scope, exit.Intent.Id, fill, cancellationToken);
                        await financialIntegration.PreflightSyntheticExitGrossFillsAsync(coordinatorJournal,
                            exit.Scope, exit.Intent.Id, request, cancellationToken, hostReceipts.Select(x => x.Id).ToHashSet());
                        replayExitByDeal[deal.Id] = (exit.Scope, exit.Intent.Id, request, hostReceipts.Select(x => x.Id).ToHashSet());
                    }
                    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
                        FinancialLedgerContractException or ArgumentException or FormatException or OverflowException)
                    {
                        b06PreflightIssues[deal.Id] = $"Exit preflight held: {ex.Message}";
                    }
                    continue;
                }
                if (matches.Count != 1)
                {
                    var issue = ValidateMultiOrderStructure(deal, matches);
                    var intentIds = matches.Select(x => x.Intent.Intent.Id).ToHashSet();
                    if (issue is null && (dealW5Rows.Any(x => !intentIds.Contains(x.Id)) ||
                        dealCReceipts.Any(x => !intentIds.Contains(x.Scope.BIntentId) ||
                            x.OperationId != DeterministicGuid($"r3.3-operation|{x.Scope.BIntentId:N}") ||
                            !dealW5Rows.Any(w => w.Id == x.Scope.BIntentId))))
                        issue = "An order projection or reservation does not match its Coordinator intent and operation.";
                    var financialScopes = dealCReceipts.Select(receipt => matches.Any(x =>
                            x.Intent.Intent.Id == receipt.Scope.BIntentId && x.Intent.Intent.Kind == OrderIntentKind.Averaging)
                        ? AveragingFinancialScope(deal.Id, receipt.Scope.BIntentId, receipt.OperationId)
                        : $"synthetic-deal:{deal.Id:N}:intent:{receipt.Scope.BIntentId:N}:operation:{receipt.OperationId:N}")
                        .ToHashSet(StringComparer.Ordinal);
                    if (issue is null && (dealEvents.Any(x => x.DealScope is null || !financialScopes.Contains(x.DealScope)) ||
                        dealCoverage.Any(x => x.DealScope is null || !financialScopes.Contains(x.DealScope)) ||
                        dealSettlements.Any(x => x.DealScope is null || !financialScopes.Contains(x.DealScope))))
                        issue = "Financial evidence is outside the known order scopes for this deal.";
                    if (issue is not null)
                    {
                        b06PreflightIssues[deal.Id] = issue;
                        continue;
                    }

                    var unresolved = matches.FirstOrDefault(x => x.Intent.State == DcaCoordinatedOrderState.Unknown).Intent;
                    if (unresolved is not null || deal.State != "SyntheticOpen" ||
                        matches.Any(x => x.Intent.State != DcaCoordinatedOrderState.Filled ||
                            x.Intent.Intent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging)))
                    {
                        multiOrderHolds[deal.Id] = new SyntheticRecoveryItem(deal.Id,
                            unresolved is null ? "RECONCILIATION_REQUIRED" : "UNKNOWN_HELD", deal.State, RecoveryGuidance,
                            unresolved?.Intent.Id, Detail: "An order is unresolved or outside the supported averaging replay boundary.");
                        continue;
                    }

                    var (multiSnapshot, _) = matches[0];
                    var entryOrder = matches.Single(x => x.Intent.Intent.Kind == OrderIntentKind.Entry).Intent;
                    var averagingOrders = matches.Where(x => x.Intent.Intent.Kind == OrderIntentKind.Averaging)
                        .Select(x => x.Intent).OrderBy(x => x.LadderIndex).ToArray();
                    foreach (var (_, order) in matches)
                    {
                        var id = order.Intent.Id;
                        var orderOperation = await durableStore.FindOperationAsync(id, cancellationToken);
                        var orderBinding = await durableStore.FindReceiptBindingAsync(id, cancellationToken);
                        var receipts = dealCReceipts.Where(x => x.Scope.BIntentId == id).ToArray();
                        if (receipts.Length != 1 || orderOperation is null || orderOperation.State != "Reconciled" ||
                            orderOperation.OperationId != receipts[0].OperationId || orderBinding is null ||
                            orderBinding.OperationId != orderOperation.OperationId || orderBinding.RequestDigest != orderOperation.RequestDigest ||
                            orderBinding.ReceiptId != receipts[0].ReceiptId.ToString("D") ||
                            receipts[0].Scope.ClientOrderId != order.Intent.IdempotencyKey ||
                            receipts[0].Scope.StrategyRevision != deal.ConfigurationVersion)
                        {
                            issue = "A filled order is missing its exact reconciled W5 operation and C receipt binding.";
                            break;
                        }
                        var disposition = await cStore.ReadDispositionSnapshotAsync(orderOperation.OperationId, cancellationToken);
                        if (disposition?.CurrentStatus != "HELD" || disposition.ReservationReceipt != receipts[0])
                        {
                            issue = "A filled order does not have the same current held C reservation.";
                            break;
                        }
                        if (order.Intent.Kind != OrderIntentKind.Averaging) continue;

                        var averagingScope = AveragingFinancialScope(deal.Id, id, orderOperation.OperationId);
                        var expectedIds = multiSnapshot.Fills.Where(x => x.IntentId == id)
                            .Select(x => $"synthetic-coordinator-fill:{x.EventId:N}").ToHashSet(StringComparer.Ordinal);
                        if (dealEvents.Any(x => x.DealScope == averagingScope &&
                                (x.Source != FinancialEventSource.Fills.ToString() || !expectedIds.Contains(x.EventIdentity))) ||
                            dealCoverage.Any(x => x.DealScope == averagingScope) ||
                            dealSettlements.Any(x => x.DealScope == averagingScope))
                        {
                            issue = "Averaging B06 evidence includes unsupported financial records or unknown fill identities.";
                            break;
                        }
                    }
                    if (issue is not null)
                    {
                        b06PreflightIssues[deal.Id] = issue;
                        continue;
                    }

                    var entryOperationId = DeterministicGuid($"r3.3-operation|{entryOrder.Intent.Id:N}");
                    var legacySettlementId = $"synthetic-r3.3:{entryOrder.Intent.Id:N}:{entryOperationId:N}";
                    try
                    {
                        var legacyReceipt = await new FinancialEventStore(contextFactory)
                            .ReadSettlementAsync(legacySettlementId, 1, cancellationToken);
                        if (legacyReceipt is null || dealSettlements.Length != 1 ||
                            dealSettlements[0].SettlementIdentity != legacySettlementId)
                        {
                            b06PreflightIssues[deal.Id] = "Averaging requires the verified historical entry financial receipt.";
                            continue;
                        }
                    }
                    catch (FinancialLedgerContractException ex)
                    {
                        b06PreflightIssues[deal.Id] = $"Historical entry financial integrity failed: {ex.Code}.";
                        continue;
                    }
                    try
                    {
                        await financialIntegration.PreflightFilledAveragingOrdersAsync(coordinatorJournal,
                            entryOrder.Scope, averagingOrders, cancellationToken);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or FinancialLedgerContractException or
                                                InvalidOperationException or ArgumentException or FormatException or
                                                OverflowException or KeyNotFoundException)
                    {
                        b06PreflightIssues[deal.Id] = $"Averaging B06 replay preflight failed: {ex.Message}";
                        continue;
                    }
                    replayAveragingByDeal[deal.Id] = averagingOrders;
                    continue;
                }

                var (snapshot, scopedIntent) = matches[0];
                var intentId = scopedIntent.Intent.Id;
                var operationId = DeterministicGuid($"r3.3-operation|{intentId:N}");
                if (dealW5Rows.Length > 1 || dealW5Rows.Any(x => x.Id != intentId))
                {
                    b06PreflightIssues[deal.Id] = "W5 intent identity conflicts with the Coordinator intent.";
                    continue;
                }
                if (dealCReceipts.Length > 0 && dealW5Rows.Length != 1)
                {
                    b06PreflightIssues[deal.Id] = "C reservation exists without its exact persisted W5 intent.";
                    continue;
                }
                if (dealCReceipts.Length > 1 || dealCReceipts.Any(x => x.Scope.BIntentId != intentId ||
                        x.OperationId != operationId))
                {
                    b06PreflightIssues[deal.Id] = "C reservation identity conflicts with the Coordinator operation.";
                    continue;
                }
                foreach (var cReceipt in dealCReceipts)
                {
                    var cDisposition = await cStore.ReadDispositionSnapshotAsync(cReceipt.OperationId,
                        cancellationToken);
                    if (cDisposition is null)
                    {
                        b06PreflightIssues[deal.Id] = "C receipt exists without a readable current disposition snapshot.";
                        break;
                    }
                    var consistentUnknown = cDisposition.CurrentStatus == "UNKNOWN" &&
                        scopedIntent.State == DcaCoordinatedOrderState.Unknown;
                    if (cDisposition.CurrentStatus != "HELD" && !consistentUnknown)
                    {
                        b06PreflightIssues[deal.Id] = $"C current disposition {cDisposition.CurrentStatus} conflicts with the Coordinator recovery state.";
                        break;
                    }
                }
                if (b06PreflightIssues.ContainsKey(deal.Id)) continue;
                if (!hasB06Evidence) continue;
                if (dealW5Rows.Length != 1 || dealW5Rows[0].Id != intentId || dealCReceipts.Length != 1)
                {
                    b06PreflightIssues[deal.Id] = "B06 evidence exists without one exact W5 intent and C receipt.";
                    continue;
                }

                var operation = await durableStore.FindOperationAsync(intentId, cancellationToken);
                var binding = await durableStore.FindReceiptBindingAsync(intentId, cancellationToken);
                var cReceipts = dealCReceipts.Where(x => x.Scope.BIntentId == intentId &&
                    x.OperationId == operationId && x.ReservationStatus == "HELD").ToArray();
                if (operation is null || operation.OperationId != operationId || operation.State != "Reconciled")
                {
                    b06PreflightIssues[deal.Id] = "B06 evidence exists without its exact reconciled W5 operation.";
                    continue;
                }
                if (binding is null || binding.OperationId != operationId || binding.ReceiptId.Length == 0)
                {
                    b06PreflightIssues[deal.Id] = "B06 evidence exists without its exact W5 receipt binding.";
                    continue;
                }
                if (cReceipts.Length != 1)
                {
                    b06PreflightIssues[deal.Id] = "B06 evidence exists without exactly one held C receipt.";
                    continue;
                }
                if (binding.ReceiptId != cReceipts[0].ReceiptId.ToString("D"))
                {
                    b06PreflightIssues[deal.Id] = "B06 evidence W5 binding identity differs from its held C receipt.";
                    continue;
                }

                var acknowledgements = (snapshot.Acknowledgements ?? []).Where(x => x.IntentId == intentId).ToArray();
                var fills = snapshot.Fills.Where(x => x.IntentId == intentId).ToArray();
                if (!snapshot.Complete || scopedIntent.State != DcaCoordinatedOrderState.Filled ||
                    acknowledgements.Length != 1 || fills.Length != 1 || !snapshot.ExposureKnown || snapshot.Quarantined)
                {
                    b06PreflightIssues[deal.Id] = "B06 evidence exists without one complete, terminal Coordinator fill.";
                    continue;
                }

                var dealScope = $"synthetic-deal:{deal.Id:N}:intent:{intentId:N}:operation:{operationId:N}";
                var expectedEvents = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [acknowledgements[0].EventId.ToString("N")] = FinancialEventSource.Orders.ToString(),
                    [fills[0].EventId.ToString("N")] = FinancialEventSource.Fills.ToString()
                };
                foreach (var source in Enum.GetValues<FinancialEventSource>().Where(x =>
                             x is not (FinancialEventSource.Orders or FinancialEventSource.Fills)))
                {
                    var kind = source switch
                    {
                        FinancialEventSource.Account => "account-marker",
                        FinancialEventSource.Position => "position-marker",
                        FinancialEventSource.Costs => "costs-marker",
                        FinancialEventSource.History => "history-marker",
                        _ => throw new InvalidDataException($"Unsupported synthetic B06 source {source}.")
                    };
                    expectedEvents[$"r33:{operationId:N}:{source.ToString().ToLowerInvariant()}:{kind}"] = source.ToString();
                }
                if (dealEvents.Any(x => x.DealScope != dealScope ||
                        !expectedEvents.TryGetValue(x.EventIdentity, out var expectedSource) || x.Source != expectedSource))
                {
                    b06PreflightIssues[deal.Id] = "B06 contains an event identity or deal scope that differs from the active Coordinator operation.";
                    continue;
                }

                var expectedCoverageIds = Enum.GetValues<FinancialEventSource>().Select(source =>
                    DeterministicGuid($"r33-coverage|{intentId:N}|{operationId:N}|{source}")).ToHashSet();
                if (dealCoverage.Any(x => x.DealScope != dealScope || !expectedCoverageIds.Contains(x.CoverageId)) ||
                    dealSettlements.Any(x => x.DealScope != dealScope ||
                        x.SettlementIdentity != $"synthetic-r3.3:{intentId:N}:{operationId:N}" || x.Revision != 1) ||
                    dealSettlements.Length > 1)
                {
                    b06PreflightIssues[deal.Id] = "B06 coverage or settlement identity differs from the active Coordinator operation.";
                }
            }

            var recoveredDealIds = new HashSet<Guid>();
            foreach (var deal in deals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (b06PreflightIssues.TryGetValue(deal.Id, out var preflightIssue))
                {
                    items.Add(new SyntheticRecoveryItem(deal.Id, "INCONSISTENT_QUARANTINED", deal.State,
                        RecoveryGuidance, Detail: preflightIssue));
                    continue;
                }
                if (multiOrderHolds.TryGetValue(deal.Id, out var multiOrderHold))
                {
                    items.Add(multiOrderHold);
                    continue;
                }
                snapshotsByDeal.TryGetValue(deal.Id, out var matches);
                matches ??= [];
                try
                {
                    if (replayExitByDeal.TryGetValue(deal.Id, out var exitReplay))
                    {
                        var results = await financialIntegration.PostSyntheticExitGrossFillsAsync(coordinatorJournal,
                            exitReplay.Scope, exitReplay.IntentId, exitReplay.Request, cancellationToken, exitReplay.VerifiedHostReceipts);
                        if (settlementService is not null)
                        {
                            var settled = await settlementService.SettleConfiguredAsync(exitReplay.Scope, cancellationToken);
                            if (settled is not null && settled.Disposition is not
                                (FinancialSettlementDisposition.Created or FinancialSettlementDisposition.ExactReplay))
                                throw new InvalidDataException("Synthetic settlement remains held.");
                        }
                        var exitSnapshot = coordinatorJournal.FindExistingRecovery(exitReplay.Scope.Key)
                            ?? throw new InvalidDataException("Exit snapshot missing.");
                        foreach (var fill in exitSnapshot.Fills.Where(x => x.IntentId == exitReplay.IntentId))
                            await SyntheticExitProjectionCommit.ApplyAsync(contextFactory, exitReplay.Scope, exitReplay.IntentId,
                                fill.EventId, fill.Quantity, fill.Price, cancellationToken);
                        if (results.Any(x => x.Disposition == FinancialEventAppendDisposition.Added)) recoveredDealIds.Add(deal.Id);
                        items.Add(new SyntheticRecoveryItem(deal.Id, "RECONCILIATION_REQUIRED", deal.State,
                            RecoveryGuidance, exitReplay.IntentId, Detail: "Validated gross exit fills replayed; reservation remains held."));
                        continue;
                    }
                    if (replayAveragingByDeal.TryGetValue(deal.Id, out var averagingOrders))
                    {
                        var results = await financialIntegration.ReplayFilledAveragingOrdersAsync(
                            coordinatorJournal, averagingOrders[0].Scope, averagingOrders, cancellationToken);
                        var posted = results.Any(x => x.Disposition == FinancialEventAppendDisposition.Added);
                        if (posted) recoveredDealIds.Add(deal.Id);
                        items.Add(new SyntheticRecoveryItem(deal.Id, "COMPLETED", deal.State,
                            "Verified filled averaging orders and their B06 fill evidence. Reservations remain held.",
                            AutomaticallyResumed: posted));
                        continue;
                    }
                    var item = await ReconcileDealAsync(deal, matches, cancellationToken);
                    items.Add(item);
                    if (item.AutomaticallyResumed) recoveredDealIds.Add(deal.Id);
                }
                catch (RecoveryHoldException ex)
                {
                    items.Add(new SyntheticRecoveryItem(deal.Id, ex.Classification, deal.State,
                        ex.OperatorAction ?? RecoveryGuidance, ex.IntentId, ex.OperationId, ex.Message));
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
                                            ArgumentException or JsonException or KeyNotFoundException or
                                            FormatException or OverflowException or DbUpdateConcurrencyException)
                {
                    items.Add(new SyntheticRecoveryItem(deal.Id, "INCONSISTENT_QUARANTINED", deal.State,
                        RecoveryGuidance, Detail: $"{ex.GetType().Name}: {ex.Message}"));
                }
            }

            var unknownCount = items.Count(x => x.Classification == "UNKNOWN_HELD");
            var quarantineCount = items.Count(x => x.Classification == "INCONSISTENT_QUARANTINED");
            var heldCount = items.Count(x => x.Classification is "UNKNOWN_HELD" or "RECONCILIATION_REQUIRED" or "BLOCKED");
            var reviewCount = heldCount + quarantineCount;
            var completedCount = items.Count(x => x.Classification == "COMPLETED");
            var status = reviewCount == 0 ? "reconciled" : "reconciled-with-holds";
            state.Publish(new SyntheticRecoveryStatus(status, DateTimeOffset.UtcNow,
                recoveredDealIds.Count, completedCount, heldCount, reviewCount, unknownCount,
                quarantineCount, items.OrderBy(x => x.DealId).ThenBy(x => x.Classification).ToArray()));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            state.Publish(new SyntheticRecoveryStatus("blocked", DateTimeOffset.UtcNow,
                0, 0, 1, 1, 0, 0, [new SyntheticRecoveryItem(Guid.Empty, "BLOCKED", "reconciling",
                    RecoveryGuidance, Detail: "Startup reconciliation was cancelled before it completed.")]));
            throw;
        }
        catch (Exception ex)
        {
            state.Publish(new SyntheticRecoveryStatus("blocked", DateTimeOffset.UtcNow,
                0, 0, 1, 1, 0, 1, [new SyntheticRecoveryItem(Guid.Empty, "INCONSISTENT_QUARANTINED", "recovery-error",
                    RecoveryGuidance, Detail: $"{ex.GetType().Name}: {ex.Message}")]));
            throw;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<SyntheticRecoveryItem> ReconcileDealAsync(DealRow deal,
        List<(DcaRecoverySnapshot Snapshot, DcaScopedIntent Intent)> matches,
        CancellationToken cancellationToken)
    {
        if (deal.State is not ("SyntheticPending" or "SyntheticOpen"))
            throw Hold("INCONSISTENT_QUARANTINED", deal, null, null,
                $"Deal state '{deal.State}' is outside the R3.3 synthetic lifecycle.");
        var configuration = ReadDealConfiguration(deal);
        var matchingW5 = await ReadDealW5IntentsAsync(deal, cancellationToken);

        if (matches.Count == 0)
        {
            if (matchingW5.Count != 0)
                throw Hold("INCONSISTENT_QUARANTINED", deal, matchingW5[0].Id, null,
                    "W5 contains a deal intent but the coordinator has no matching durable scope.");
            var cReceipts = await cStore.ListCommittedReceiptsForDealAsync(deal.AccountId, deal.Id, cancellationToken);
            if (cReceipts.Count != 0)
                throw Hold("INCONSISTENT_QUARANTINED", deal, cReceipts[0].Scope.BIntentId,
                    cReceipts[0].OperationId, "C has a committed reservation without a matching coordinator intent.");
            if (deal.State == "SyntheticOpen")
                throw Hold("INCONSISTENT_QUARANTINED", deal, null, null,
                    "SyntheticOpen has no coordinator, W5, C or B06 completion evidence.");
            var created = await CreateDurableSyntheticIntentAsync(deal, configuration, cancellationToken);
            matches = [(created.Snapshot, created.Intent)];
            R6SyntheticCrashInjection.Hit("after-coordinator-intent-persisted", deal.Id,
                created.Intent.Intent.Id, null);
        }

        if (matches.Count != 1)
            throw Hold("INCONSISTENT_QUARANTINED", deal,
                matches.FirstOrDefault().Intent?.Intent.Id, null,
                $"Expected one coordinator intent for this deal and found {matches.Count}.");

        var (snapshot, scopedIntent) = matches[0];
        ValidateCoordinatorIdentity(deal, configuration, snapshot, scopedIntent);
        var intentId = scopedIntent.Intent.Id;
        var operationId = DeterministicGuid($"r3.3-operation|{intentId:N}");
        if (matchingW5.Count > 1 || matchingW5.Any(x => x.Id != intentId))
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Additional W5 intent rows exist for the deal without a matching coordinator intent.");

        if (snapshot.Quarantined || !snapshot.ExposureKnown || snapshot.BotStopped)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Coordinator recovery is quarantined, exposure is unknown, or the bot is stopped.");

        if (scopedIntent.State == DcaCoordinatedOrderState.Unknown)
        {
            var projectionResult = await projection.ReconcileAsync(scopedIntent.Scope.Key, intentId,
                cancellationToken: cancellationToken);
            if (projectionResult.Status is not (CoordinatorProjectionStatus.UnknownRetained or CoordinatorProjectionStatus.Replayed))
                throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                    $"UNKNOWN coordinator projection could not be integrity-verified: {projectionResult.Status}.");
            throw Hold("UNKNOWN_HELD", deal, intentId, operationId,
                "Coordinator recorded UNKNOWN before its synthetic effect. No replacement submission was attempted.");
        }

        if (scopedIntent.State is DcaCoordinatedOrderState.PartiallyFilled or
            DcaCoordinatedOrderState.Cancelled or DcaCoordinatedOrderState.Rejected)
            throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                $"Coordinator state {scopedIntent.State} is not eligible for full-entry synthetic B06 settlement.");

        var risk = scopedIntent.DispatchBinding?.RiskV2
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Versioned risk contract is missing from the durable coordinator intent.");
        var (quote, snapshotDigest, canonicalDInput, dResultJson, decisionDigest) = ValidateRiskAndD(deal,
            configuration, scopedIntent, risk);

        var bcd = await EnsureBoundReservationAsync(deal, scopedIntent, risk, quote, snapshotDigest,
            canonicalDInput, dResultJson, decisionDigest, cancellationToken);

        var sink = new RecordingSyntheticSink();
        var coordinator = new DcaOrderCoordinator(scopedIntent.Scope, coordinatorJournal, sink,
            RejectSyntheticClosureValidator.Instance, () => DateTimeOffset.UtcNow);
        if (scopedIntent.State == DcaCoordinatedOrderState.Durable)
        {
            var dispatch = coordinator.ClaimDispatch(intentId, coordinator.Version);
            if (dispatch.Decision != DcaCoordinatorDecision.Accepted || !sink.Contains(intentId))
                throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                    $"Durable intent did not pass the fail-closed synthetic dispatch gate: {dispatch.Code}; quarantined={coordinator.IsQuarantined}; blocked={coordinator.IsRecoveryBlocked}; reason={coordinator.QuarantineReason ?? "none"}.");
            R6SyntheticCrashInjection.Hit("after-dispatch-claim-unknown", deal.Id, intentId, operationId);
        }

        var currentSnapshot = coordinatorJournal.FindExistingRecovery(scopedIntent.Scope.Key)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Coordinator snapshot disappeared during recovery.");
        var acknowledgements = (currentSnapshot.Acknowledgements ?? []).Where(x => x.IntentId == intentId).ToArray();
        var fills = currentSnapshot.Fills.Where(x => x.IntentId == intentId).ToArray();

        if (scopedIntent.State is DcaCoordinatedOrderState.Durable or DcaCoordinatedOrderState.Acknowledged)
        {
            if (scopedIntent.State == DcaCoordinatedOrderState.Acknowledged &&
                (acknowledgements.Length != 1 || acknowledgements[0].Source != DcaObservationSource.LocalSynthetic))
                throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                    "Acknowledgement details are missing, ambiguous, or are not from the bounded local synthetic source.");
            if (fills.Length != 0)
                throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                    "Fill evidence exists while coordinator state is not terminally filled.");
            if (acknowledgements.Length == 0)
            {
                var acknowledgementEventId = DeterministicGuid($"r6-synthetic-ack|{intentId:N}");
                var acknowledgedAt = DateTimeOffset.UtcNow;
                var ack = coordinator.ObserveAcknowledgement(scopedIntent.Scope,
                    DcaObservationSource.LocalSynthetic, acknowledgedAt, acknowledgementEventId,
                    currentSnapshot.Sequence + 1, coordinator.Version, intentId,
                    $"synthetic-venue-ack:{acknowledgementEventId:N}");
                if (ack.Decision != DcaCoordinatorDecision.Accepted)
                    throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                        $"Synthetic acknowledgement was not durably recorded: {ack.Code}.");
                R6SyntheticCrashInjection.Hit("after-acknowledgement-persisted", deal.Id, intentId, operationId);
            }
        }

        currentSnapshot = coordinatorJournal.FindExistingRecovery(scopedIntent.Scope.Key)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Coordinator snapshot disappeared after acknowledgement recovery.");
        acknowledgements = (currentSnapshot.Acknowledgements ?? []).Where(x => x.IntentId == intentId).ToArray();
        fills = currentSnapshot.Fills.Where(x => x.IntentId == intentId).ToArray();
        if (fills.Length == 0 && acknowledgements.Length == 1 &&
            coordinator.Intents.Single(x => x.Intent.Id == intentId).State == DcaCoordinatedOrderState.Acknowledged)
        {
            var baseQuantity = scopedIntent.Intent.RequestedAmount;
            var referencePrice = decimal.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.ReferencePrice).ExactAmount,
                CultureInfo.InvariantCulture);
            var fillEventId = DeterministicGuid($"r6-synthetic-fill|{intentId:N}");
            var filledAt = DateTimeOffset.UtcNow;
            var fill = coordinator.ApplyFill(new DcaFillObservation(scopedIntent.Scope,
                DcaObservationSource.LocalSynthetic, $"synthetic-venue-fill-evidence:{fillEventId:N}",
                filledAt, fillEventId, currentSnapshot.Sequence + 1, coordinator.Version, intentId,
                $"synthetic-venue-fill:{fillEventId:N}", baseQuantity,
                RequestedAmountUnit.VerifiedBaseQuantity, referencePrice, filledAt, true));
            if (fill.Decision != DcaCoordinatorDecision.Accepted)
                throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                    $"Synthetic fill was not durably recorded: {fill.Code}.");
            R6SyntheticCrashInjection.Hit("after-fill-persisted", deal.Id, intentId, operationId);
        }

        currentSnapshot = coordinatorJournal.FindExistingRecovery(scopedIntent.Scope.Key)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Coordinator snapshot disappeared before B06 verification.");
        var terminalIntent = currentSnapshot.Intents.SingleOrDefault(x => x.Intent.Id == intentId)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Coordinator intent disappeared before B06 verification.");
        acknowledgements = (currentSnapshot.Acknowledgements ?? []).Where(x => x.IntentId == intentId).ToArray();
        fills = currentSnapshot.Fills.Where(x => x.IntentId == intentId).ToArray();
        if (terminalIntent.State != DcaCoordinatedOrderState.Filled || acknowledgements.Length != 1 || fills.Length != 1)
            throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                "A single durable local-synthetic acknowledgement and complete fill are required before B06 recovery.");

        var acknowledgement = acknowledgements[0];
        var fillObservation = fills[0];
        ValidateTerminalSyntheticEvidence(terminalIntent, currentSnapshot, acknowledgement, fillObservation,
            risk, deal, operationId);
        var venueEvidence = new SyntheticCoordinatorVenueEvidenceV1(intentId, scopedIntent.Scope,
            acknowledgement.EventId.ToString("N"), acknowledgement.EvidenceId,
            fillObservation.EventId.ToString("N"), fillObservation.EvidenceId,
            fillObservation.VenueFillId, fillObservation.Quantity, fillObservation.Price,
            acknowledgement.ObservedAtUtc, fillObservation.FilledAtUtc, fillObservation.OrderTerminalAfterFill);

        var b06 = await financialIntegration.RunSyntheticAsync(intentId, 1, bcd.Request,
            bcd.DResultJson, bcd.CanonicalDInput, venueEvidence, cancellationToken,
            point => R6SyntheticCrashInjection.Hit(point, deal.Id, intentId, operationId));
        if (b06.FinancialEventIdentities.Count != 6 || b06.FinancialEventIdentities.Distinct(StringComparer.Ordinal).Count() != 6 ||
            b06.CoverageIds.Count != 6 || b06.CoverageIds.Distinct().Count() != 6 ||
            b06.ReservationDisposition?.CurrentStatus != "HELD" ||
            b06.SettlementResult.Disposition is not (FinancialSettlementDisposition.Created or FinancialSettlementDisposition.ExactReplay))
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "B06 did not return six exact idempotent event and coverage identities with a HELD C reservation and verified settlement.");

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (deal.State == "SyntheticPending")
        {
            var updated = await db.Deals.Where(x => x.Id == deal.Id && x.AccountId == accountBoundary.AccountId &&
                    x.Environment == accountBoundary.Environment && x.State == "SyntheticPending" && x.Version == deal.Version)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, "SyntheticOpen")
                    .SetProperty(x => x.Version, x => x.Version + 1)
                    .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), cancellationToken);
            if (updated != 1)
            {
                var current = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deal.Id, cancellationToken);
                if (current?.State != "SyntheticOpen")
                    throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                        "Final deal-state compare-and-swap did not commit.");
            }
            R6SyntheticCrashInjection.Hit("after-deal-open-persisted", deal.Id, intentId, operationId);
        }

        var resumed = deal.State == "SyntheticPending";
        return new SyntheticRecoveryItem(deal.Id, "COMPLETED", "SyntheticOpen",
            resumed ? "The verified synthetic workflow resumed from durable evidence and completed B06 and settlement." :
                "The exact coordinator, W5, C, B06 and settlement records were verified by read-only replay.",
            intentId, operationId, AutomaticallyResumed: resumed);
    }

    private async Task<(DcaRecoverySnapshot Snapshot, DcaScopedIntent Intent)> CreateDurableSyntheticIntentAsync(
        DealRow deal, BotConfigurationRequest configuration, CancellationToken cancellationToken)
    {
        var configJson = deal.ConfigurationSnapshotJson;
        var configDigest = FinancialCanonicalJson.Digest(configJson);
        var strategyId = DeterministicGuid($"r3.3-strategy|{deal.BotId:N}|{deal.ConfigurationVersion}|{configDigest}");
        var strategy = StrategyVersion.Create(strategyId, deal.ConfigurationVersion, configJson,
            deal.CreatedAtUtc.ToUniversalTime());
        var scope = DcaExecutionScope.Create(deal.AccountId, "SYNTHETIC", deal.Symbol, deal.BotId,
            deal.Id, 1, strategy, PositionSide.Long);
        var (_, plan) = SyntheticDealConfigurationSnapshot.Read(deal);
        var commitmentSnapshot = await SyntheticO2CommitmentSnapshotBuilder.ReadAsync(contextFactory,
            accountBoundary, coordinatorJournal, cStore, deal.Id, cancellationToken);
        var admission = riskAuthority.AdmitPlan(scope, plan, plan.Orders[0], commitmentSnapshot,
            commitmentSnapshot.Revision);
        if (!admission.Admitted || admission.RiskContract is null)
            throw Hold("RECONCILIATION_REQUIRED", deal, null, null,
                $"Controlled synthetic risk admission could not safely reconstruct this never-started deal: {admission.Code}.");
        var sink = new RecordingSyntheticSink();
        var coordinator = new DcaOrderCoordinator(scope, coordinatorJournal, sink,
            RejectSyntheticClosureValidator.Instance, () => DateTimeOffset.UtcNow);
        var clientOrderId = $"r3.3-{deal.Id:N}-entry";
        var command = new DcaOrderCommand(scope, coordinator.Version, 1,
            DeterministicGuid($"r6-coordinator-create|{deal.Id:N}"), OrderIntentKind.Entry,
            0, null, admission.BaseQuantity, RequestedAmountUnit.VerifiedBaseQuantity,
            clientOrderId, new DcaNumericEvidence(true, true, admission.BaseQuantity,
                admission.ObservedAtUtc, $"session-d:{admission.SnapshotDigest}"), null, null,
            admission.RiskContract);
        var created = coordinator.CreateIntent(command);
        if (created.Decision != DcaCoordinatorDecision.Accepted || created.IntentId is null)
            throw Hold("RECONCILIATION_REQUIRED", deal, created.IntentId, null,
                $"A new intent could not be durably created for a deal with no prior intent: {created.Code}.");
        var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, created.IntentId, null,
                "Newly created coordinator intent has no integrity-valid journal snapshot.");
        var scoped = snapshot.Intents.SingleOrDefault(x => x.Intent.Id == created.IntentId)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, created.IntentId, null,
                "Newly created coordinator intent is absent from its durable snapshot.");
        return (snapshot, scoped);
    }

    private async Task<(BcReservationReceiptRequestV1 Request, string DResultJson, string CanonicalDInput)> EnsureBoundReservationAsync(
        DealRow deal, DcaScopedIntent scopedIntent, DcaRiskContractV2 risk, ExactRational quote,
        string snapshotDigest, string canonicalDInput, string expectedDResultJson, string decisionDigest,
        CancellationToken cancellationToken)
    {
        var intentId = scopedIntent.Intent.Id;
        var operationId = DeterministicGuid($"r3.3-operation|{intentId:N}");
        var bIntent = await durableStore.FindByIdempotencyKeyAsync(scopedIntent.Intent.IdempotencyKey, cancellationToken);
        if (bIntent is null && scopedIntent.State is DcaCoordinatedOrderState.Durable or DcaCoordinatedOrderState.Unknown)
        {
            var projected = await projection.ReconcileAsync(scopedIntent.Scope.Key, intentId,
                cancellationToken: cancellationToken);
            if (projected.Status is not (CoordinatorProjectionStatus.Projected or CoordinatorProjectionStatus.Replayed or CoordinatorProjectionStatus.UnknownRetained))
                throw Hold("RECONCILIATION_REQUIRED", deal, intentId, operationId,
                    $"The coordinator intent could not be projected into W5: {projected.Status}.");
            R6SyntheticCrashInjection.Hit("after-w5-projection", deal.Id, intentId, null);
            bIntent = await durableStore.FindByIdempotencyKeyAsync(scopedIntent.Intent.IdempotencyKey, cancellationToken);
        }
        if (bIntent is null || bIntent.Id != intentId || bIntent.DealId != deal.Id || bIntent.BotId != deal.BotId ||
            bIntent.AccountId != deal.AccountId || bIntent.Symbol != deal.Symbol ||
            bIntent.State != OrderIntentState.Durable || bIntent.AmountUnit != RequestedAmountUnit.QuoteNotional ||
            ExactRational.Parse(bIntent.RequestedAmount.ToString(CultureInfo.InvariantCulture)) != quote)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "The durable W5 quote intent does not match the coordinator risk contract and deal identity.");

        var operation = await durableStore.FindOperationAsync(intentId, cancellationToken);
        if (operation is null)
        {
            if (scopedIntent.State != DcaCoordinatedOrderState.Durable)
                throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                    "Coordinator observation exists without its required W5 execution operation.");
            var cCollision = await cStore.FindCommittedReceiptByOperationIdAsync(operationId, cancellationToken);
            if (cCollision is not null)
                throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                    "C has a committed receipt while the exact W5 operation is missing.");

            operation = await durableStore.FindOperationAsync(intentId, cancellationToken);
            if (operation is null)
            {
                var capacity = await cStore.GetSnapshotAsync(cancellationToken);
                var request = CreateRequest(deal, scopedIntent, quote, snapshotDigest, operationId,
                    capacity.Version, decisionDigest);
                try
                {
                    await bcdWorkflow.ReserveAndBindAsync(intentId, 1, request,
                        expectedDResultJson, canonicalDInput, cancellationToken,
                        point => R6SyntheticCrashInjection.Hit(point, deal.Id, intentId, operationId));
                }
                catch (InvalidOperationException)
                {
                    var retryOperation = await durableStore.FindOperationAsync(intentId, cancellationToken);
                    var retryReceipt = retryOperation is null ? null : await cStore.FindCommittedReceiptAsync(
                        operationId, retryOperation.RequestDigest, cancellationToken);
                    if (retryOperation?.State == "Unknown" && retryReceipt is null)
                        throw Hold("UNKNOWN_HELD", deal, intentId, operationId,
                            "W5 or C persistence crossed an uncertain boundary. The exact operation is UNKNOWN and was not retried.");
                    if (retryReceipt is null) throw;
                    await bcdWorkflow.ReserveAndBindAsync(intentId, 1, request,
                        expectedDResultJson, canonicalDInput, cancellationToken);
                }
                return (request, expectedDResultJson, canonicalDInput);
            }
        }

        var persistedRequest = ValidateOperation(operation, deal, scopedIntent, operationId,
            canonicalDInput, expectedDResultJson);
        var committedC = await cStore.FindCommittedReceiptAsync(operationId, operation.RequestDigest, cancellationToken);
        if (committedC is null)
        {
            if (operation.State == "Reconciled" || await durableStore.FindReceiptBindingAsync(intentId, cancellationToken) is not null)
                throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                    "W5 claims a reconciled receipt binding but the committed C receipt is missing.");
            var lookup = await receiptRecovery.RecoverAsync(intentId, cancellationToken);
            if (lookup.Outcome == ReceiptRecoveryOutcome.UnknownRetained)
                throw Hold("UNKNOWN_HELD", deal, intentId, operationId,
                    "W5 exists but the same-operation C receipt is absent. The operation was retained as UNKNOWN and no reservation retry was made.");
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "W5 receipt lookup did not produce the exact committed C receipt.");
        }

        var requestFromReceipt = RequestFromReceipt(committedC);
        ValidateReceiptMatchesDeal(committedC, requestFromReceipt, deal, scopedIntent, quote,
            snapshotDigest, decisionDigest);
        var requestDigest = BcReservationReceiptCodec.ComputeRequestDigest(requestFromReceipt);
        if (!persistedRequest.Fields.TryGetValue("c_request_digest", out var persistedCRequestDigest) ||
            persistedCRequestDigest != requestDigest)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "W5's immutable request digest does not bind the exact C receipt request.");

        var heldReceipt = await bcdWorkflow.ReserveAndBindAsync(intentId, 1, requestFromReceipt,
            expectedDResultJson, canonicalDInput, cancellationToken);
        if (heldReceipt != committedC)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "Lookup-only W5 recovery returned a C receipt different from the immutable existing receipt.");
        var recoveredOperation = await durableStore.FindOperationAsync(intentId, cancellationToken);
        var binding = await durableStore.FindReceiptBindingAsync(intentId, cancellationToken);
        if (recoveredOperation?.State != "Reconciled" || binding is null ||
            binding.OperationId != operationId || binding.RequestDigest != operation.RequestDigest ||
            binding.ReceiptId != committedC.ReceiptId.ToString("D"))
            throw Hold("INCONSISTENT_QUARANTINED", deal, intentId, operationId,
                "W5 receipt binding did not reconcile to the exact original C receipt.");
        return (requestFromReceipt, expectedDResultJson, canonicalDInput);
    }

    private static (ExactRational Quote, string SnapshotDigest, string CanonicalDInput,
        string DResultJson, string DecisionDigest) ValidateRiskAndD(DealRow deal,
        BotConfigurationRequest configuration, DcaScopedIntent scopedIntent, DcaRiskContractV2 risk)
    {
        if (!risk.IsValid(scopedIntent.Scope, risk.ObservedAtUtc, TimeSpan.Zero) ||
            !risk.MapsBaseQuantityExactly(scopedIntent.Intent.RequestedAmount) ||
            scopedIntent.DispatchBinding?.Scope != scopedIntent.Scope ||
            scopedIntent.DispatchBinding.Amount != scopedIntent.Intent.RequestedAmount ||
            scopedIntent.DispatchBinding.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity)
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Persisted coordinator risk, amount or scope binding failed exact validation.");
        DcaPlan plan;
        try { (_, plan) = ProductWorkspaceService.ValidateAndCalculate(configuration); }
        catch (ProductInputException ex)
        { throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
            $"Persisted configuration no longer produces a valid DCA plan: {ex.Code}."); }
        var ladderIndex = scopedIntent.LadderIndex;
        if (ladderIndex < 0 || ladderIndex >= plan.Orders.Count ||
            scopedIntent.Intent.Kind != (ladderIndex == 0 ? OrderIntentKind.Entry : OrderIntentKind.Averaging))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Coordinator order kind and ladder index do not match the immutable DCA plan.");
        var plannedOrder = plan.Orders[ladderIndex];
        var provenancePrefix = $"controlled-synthetic-profile:{SyntheticO2RiskFixture.FixtureId}:";
        if (!risk.Provenance.StartsWith(provenancePrefix, StringComparison.Ordinal))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Coordinator risk provenance is outside the authorized controlled synthetic profile.");
        var provenanceFields = risk.Provenance[provenancePrefix.Length..].Split(':');
        if (provenanceFields.Length != 2 || !IsDigest(provenanceFields[0]) || !IsDigest(provenanceFields[1]) ||
            provenanceFields[0] != SyntheticO2RiskFixture.ComputePlanDigest(plan))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Synthetic plan or numeric snapshot digest does not match the immutable DCA plan.");
        var snapshotDigest = provenanceFields[1];
        var quoteText = risk.Values.Single(x => x.Dimension == DcaRiskDimension.PlannedQuoteNotional).ExactAmount;
        var quote = ExactRational.Parse(quoteText);
        var referencePrice = ExactRational.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.ReferencePrice).ExactAmount);
        var modeledLoss = ExactRational.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.CandidateModeledLoss).ExactAmount);
        if (quote != plannedOrder.QuoteNotional || referencePrice != plannedOrder.Price ||
            modeledLoss != plan.RequiredQuoteNotional * ExactRational.Parse("0.05"))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Per-order quote, reference price or full-plan modeled loss differs from the approved O-2 fixture.");
        if (!decimal.TryParse(quoteText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quoteDecimal) ||
            quoteDecimal.ToString(CultureInfo.InvariantCulture) != quoteText)
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Persisted planned quote amount is not exactly representable in the W5 decimal contract.");
        var numeric = SyntheticSessionDNumericAdapter.Divide(quote.ToCanonicalDecimal(), "1");
        if (numeric.Status != "ExactResult" || numeric.Value is null || numeric.Coefficient is null || numeric.Scale is null ||
            ExactRational.Parse(numeric.Value.Value.ToString(CultureInfo.InvariantCulture)) != quote)
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, null,
                "Synthetic Session D could not reproduce the exact quote-notional output.");
        var canonicalDInput = $"r3.3|quote-notional-normalization|{quote.ToCanonicalDecimal()}|USDT|risk:{risk.Digest}";
        var dResultJson = JsonSerializer.Serialize(new DResultEnvelopeV1(1, numeric.Status,
            OfflineDResultAdapter.ComputeInputDigest(canonicalDInput), quote.Numerator.ToString(CultureInfo.InvariantCulture),
            quote.Denominator.ToString(CultureInfo.InvariantCulture), true));
        var decisionDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dResultJson))).ToLowerInvariant();
        return (quote, snapshotDigest, canonicalDInput, dResultJson, decisionDigest);
    }

    private static DurableOperationRequest ValidateOperation(DurableOperationRow operation, DealRow deal,
        DcaScopedIntent scopedIntent, Guid expectedOperationId, string expectedCanonicalDInput,
        string expectedDResultJson)
    {
        if (operation.IntentId != scopedIntent.Intent.Id || operation.OperationId != expectedOperationId ||
            operation.ContractVersion != 1 || operation.AccountScope != deal.AccountId.ToString("D") ||
            operation.ExecutionScope != $"SYNTHETIC:SYNTHETIC:{deal.Id:D}:1:{deal.ConfigurationVersion}" ||
            operation.State is not ("Prepared" or "Unknown" or "Reconciled"))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, expectedOperationId,
                "W5 operation identity, scope, version or state conflicts with the exact synthetic deal.");
        var wire = JsonSerializer.Deserialize<DurableOperationRequestWire>(operation.RequestPayloadJson)
            ?? throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, expectedOperationId,
                "W5 operation request payload is missing.");
        if (!Guid.TryParseExact(wire.IntentId, "N", out var payloadIntentId) ||
            !Guid.TryParseExact(wire.OperationId, "N", out var payloadOperationId))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, expectedOperationId,
                "W5 operation identifiers are not canonical.");
        var request = new DurableOperationRequest(payloadIntentId, payloadOperationId, wire.ContractVersion,
            wire.AccountScope, wire.ExecutionScope, wire.Fields, operation.RequestDigest);
        request.Validate();
        if (request.CanonicalJson() != operation.RequestPayloadJson ||
            request.IntentId != scopedIntent.Intent.Id || request.OperationId != expectedOperationId ||
            request.AccountScope != deal.AccountId.ToString("D") || request.ExecutionScope != operation.ExecutionScope ||
            request.Fields.Count != 4 || !request.Fields.TryGetValue("canonical_d_input", out var input) ||
            input != expectedCanonicalDInput || !request.Fields.TryGetValue("d_result_json", out var output) ||
            output != expectedDResultJson || !request.Fields.TryGetValue("d_input_digest", out var digest) ||
            digest != OfflineDResultAdapter.ComputeInputDigest(expectedCanonicalDInput) ||
            !request.Fields.TryGetValue("c_request_digest", out var cDigest) || !IsDigest(cDigest))
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, expectedOperationId,
                "W5 canonical operation does not match the exact persisted risk and Session D contracts.");
        return request;
    }

    private static BcReservationReceiptRequestV1 RequestFromReceipt(BcReservationReceiptV1 receipt) =>
        new(receipt.Scope, receipt.OperationId, receipt.AmountNumerator, receipt.AmountDenominator,
            receipt.CapacityVersionBefore, receipt.SnapshotId, receipt.SnapshotDigest,
            receipt.PolicyRevision, receipt.ConfigurationRevision, receipt.DecisionDigest);

    private static BcReservationReceiptRequestV1 CreateRequest(DealRow deal, DcaScopedIntent scopedIntent,
        ExactRational quote, string snapshotDigest, Guid operationId, int capacityVersion, string decisionDigest) =>
        new(new BcReservationReceiptScopeV1(deal.AccountId, "SYNTHETIC", deal.Id, 1,
                scopedIntent.Scope.Strategy.Version, scopedIntent.Intent.Id, scopedIntent.Intent.IdempotencyKey),
            operationId, quote.Numerator.ToString(CultureInfo.InvariantCulture),
            quote.Denominator.ToString(CultureInfo.InvariantCulture), capacityVersion,
            $"r7-o2-{capacityVersion}-{snapshotDigest[..12]}", snapshotDigest, 1, deal.ConfigurationVersion, decisionDigest);

    private static void ValidateReceiptMatchesDeal(BcReservationReceiptV1 receipt,
        BcReservationReceiptRequestV1 request, DealRow deal, DcaScopedIntent scopedIntent,
        ExactRational quote, string snapshotDigest, string decisionDigest)
    {
        var expectedScope = new BcReservationReceiptScopeV1(deal.AccountId, "SYNTHETIC", deal.Id, 1,
            scopedIntent.Scope.Strategy.Version, scopedIntent.Intent.Id, scopedIntent.Intent.IdempotencyKey);
        if (!BcReservationReceiptCodec.IsValid(receipt) || receipt.ReservationStatus != "HELD" ||
            receipt.Scope != expectedScope || receipt.OperationId != DeterministicGuid($"r3.3-operation|{scopedIntent.Intent.Id:N}") ||
            receipt.AmountNumerator != quote.Numerator.ToString(CultureInfo.InvariantCulture) ||
            receipt.AmountDenominator != quote.Denominator.ToString(CultureInfo.InvariantCulture) ||
            receipt.SnapshotId != $"r7-o2-{receipt.CapacityVersionBefore}-{snapshotDigest[..12]}" || receipt.SnapshotDigest != snapshotDigest ||
            receipt.PolicyRevision != 1 || receipt.ConfigurationRevision != deal.ConfigurationVersion ||
            receipt.DecisionDigest != decisionDigest ||
            BcReservationReceiptCodec.ComputeRequestDigest(request) != receipt.RequestDigest)
            throw Hold("INCONSISTENT_QUARANTINED", deal, scopedIntent.Intent.Id, receipt.OperationId,
                "Committed C receipt does not match the exact coordinator, risk, W5 and deal request.");
    }

    private static void ValidateTerminalSyntheticEvidence(DcaScopedIntent intent,
        DcaRecoverySnapshot snapshot, DcaAcknowledgementObservation acknowledgement,
        DcaFillObservation fill, DcaRiskContractV2 risk, DealRow deal, Guid operationId)
    {
        var expectedReferencePrice = decimal.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.ReferencePrice).ExactAmount,
            CultureInfo.InvariantCulture);
        if (acknowledgement.Scope != intent.Scope || acknowledgement.Source != DcaObservationSource.LocalSynthetic ||
            acknowledgement.Sequence != 2 || acknowledgement.ObservedAtUtc.Offset != TimeSpan.Zero ||
            acknowledgement.EventId == Guid.Empty || string.IsNullOrWhiteSpace(acknowledgement.EvidenceId) ||
            fill.Scope != intent.Scope || fill.Source != DcaObservationSource.LocalSynthetic ||
            fill.Sequence != 3 || fill.EventId == Guid.Empty || fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
            fill.Quantity != intent.Intent.RequestedAmount || fill.Price != expectedReferencePrice ||
            fill.FilledAtUtc.Offset != TimeSpan.Zero || fill.ObservedAtUtc.Offset != TimeSpan.Zero ||
            fill.FilledAtUtc < acknowledgement.ObservedAtUtc || !fill.OrderTerminalAfterFill ||
            string.IsNullOrWhiteSpace(fill.EvidenceId) || string.IsNullOrWhiteSpace(fill.VenueFillId) ||
            snapshot.Fills.Count(x => x.IntentId == intent.Intent.Id) != 1 ||
            snapshot.ExposureQuantity != intent.Intent.RequestedAmount || !snapshot.ExposureKnown)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intent.Intent.Id, operationId,
                "Persisted acknowledgement and fill do not form one exact terminal local-synthetic base-quantity fill.");
        var exactQuote = ExactRational.Parse(intent.Intent.RequestedAmount.ToString(CultureInfo.InvariantCulture)) *
                         ExactRational.Parse(fill.Price.ToString(CultureInfo.InvariantCulture));
        var plannedQuote = ExactRational.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.PlannedQuoteNotional).ExactAmount);
        if (exactQuote != plannedQuote)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intent.Intent.Id, operationId,
                "Terminal synthetic fill quantity and reference price do not equal the risk-approved quote notional.");
    }

    private async Task<List<OrderIntentRow>> ReadDealW5IntentsAsync(DealRow deal, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.OrderIntents.AsNoTracking().Where(x => x.AccountId == deal.AccountId && x.DealId == deal.Id)
            .ToListAsync(cancellationToken);
    }

    private static BotConfigurationRequest ReadDealConfiguration(DealRow deal)
    {
        return SyntheticDealConfigurationSnapshot.Read(deal).Configuration;
    }

    private static string AveragingFinancialScope(Guid dealId, Guid intentId, Guid operationId) =>
        $"synthetic-r7-averaging:{dealId:N}:intent:{intentId:N}:operation:{operationId:N}";

    private static string? ValidateMultiOrderStructure(DealRow deal,
        List<(DcaRecoverySnapshot Snapshot, DcaScopedIntent Intent)> matches)
    {
        var (snapshot, first) = matches[0];
        var scope = first.Scope;
        var strategyId = DeterministicGuid($"r3.3-strategy|{deal.BotId:N}|{deal.ConfigurationVersion}|{FinancialCanonicalJson.Digest(deal.ConfigurationSnapshotJson)}");
        if (!snapshot.Complete || snapshot.Quarantined || !snapshot.ExposureKnown ||
            snapshot.Intents.Count != matches.Count || snapshot.ScopeKey != scope.Key || !scope.IsValid ||
            matches.Any(x => !ReferenceEquals(snapshot, x.Snapshot) || x.Intent.Scope != scope) ||
            scope.DealId != deal.Id || scope.BotId != deal.BotId || scope.AccountId != deal.AccountId ||
            scope.Environment != "SYNTHETIC" || scope.Environment != deal.Environment || scope.Symbol != deal.Symbol ||
            scope.Generation != 1 || scope.Side != PositionSide.Long || scope.Strategy.StrategyId != strategyId ||
            scope.Strategy.ConfigurationJson != deal.ConfigurationSnapshotJson || scope.Strategy.Version != deal.ConfigurationVersion)
            return "The multi-order Coordinator scope or strategy conflicts with the immutable deal.";

        var orders = snapshot.Intents;
        if (orders.Select(x => x.Intent.Id).Distinct().Count() != orders.Count ||
            orders.Any(x => x.Intent.DealId != deal.Id || x.Intent.BotId != deal.BotId ||
                x.Intent.AccountId != deal.AccountId || x.Intent.Symbol != deal.Symbol ||
                x.Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                x.Intent.RequestedAmount <= 0 ||
                x.Intent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging or
                    OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss)))
            return "A multi-order intent has an invalid identity, role or quantity.";

        var entries = orders.Where(x => x.Intent.Kind == OrderIntentKind.Entry).ToArray();
        var averaging = orders.Where(x => x.Intent.Kind == OrderIntentKind.Averaging).ToArray();
        if (entries.Length != 1 || entries[0].LadderIndex != 0 ||
            entries[0].Intent.IdempotencyKey != $"r3.3-{deal.Id:N}-entry" ||
            !averaging.Select(x => x.LadderIndex).Order().SequenceEqual(Enumerable.Range(1, averaging.Length)) ||
            averaging.Any(x => x.ApprovedAveragingOrderLimit != snapshot.ApprovedAveragingOrderLimit ||
                x.ApprovedAveragingOrderLimit is null || x.LadderIndex > x.ApprovedAveragingOrderLimit))
            return "The entry identity or safety-order ladder is inconsistent.";

        var byId = orders.ToDictionary(x => x.Intent.Id);
        var totals = new Dictionary<Guid, ExactRational>();
        var exposure = ExactRational.Parse("0");
        var highestLadderIndex = 0;
        var exiting = false;
        long sequence = 0;
        var venueFillIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fill in snapshot.Fills.OrderBy(x => x.Sequence))
        {
            if (!byId.TryGetValue(fill.IntentId, out var order) || fill.Scope != scope ||
                fill.Source != DcaObservationSource.LocalSynthetic || fill.Quantity <= 0 || fill.Price <= 0 ||
                fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity || fill.Sequence <= sequence ||
                fill.Sequence > snapshot.Sequence || string.IsNullOrWhiteSpace(fill.VenueFillId) ||
                !venueFillIds.Add(fill.VenueFillId))
                return "A durable fill has inconsistent identity, scope, sequence or numeric evidence.";

            var isExit = order.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss;
            if ((!isExit && (exiting || order.LadderIndex < highestLadderIndex ||
                    order.LadderIndex > highestLadderIndex + 1)) ||
                (order.Intent.Kind == OrderIntentKind.Averaging && exposure == ExactRational.Parse("0")))
                return "The durable fill stream violates entry, averaging and exit order.";
            if (!isExit) highestLadderIndex = order.LadderIndex;
            exiting |= isExit;
            sequence = fill.Sequence;

            var quantity = ExactRational.Parse(fill.Quantity.ToString(CultureInfo.InvariantCulture));
            var total = totals.TryGetValue(fill.IntentId, out var prior) ? prior + quantity : quantity;
            if (total.CompareTo(ExactRational.Parse(order.Intent.RequestedAmount.ToString(CultureInfo.InvariantCulture))) > 0)
                return "The durable fill stream exceeds its requested order quantity.";
            totals[fill.IntentId] = total;
            exposure = isExit ? exposure - quantity : exposure + quantity;
            if (exposure.CompareTo(ExactRational.Parse("0")) < 0)
                return "The durable exit fills exceed available exposure.";
        }

        if (orders.Any(x => (totals.TryGetValue(x.Intent.Id, out var total) ? total : ExactRational.Parse("0")) !=
                ExactRational.Parse(x.ExecutedQuantity.ToString(CultureInfo.InvariantCulture))) ||
            exposure != ExactRational.Parse(snapshot.ExposureQuantity.ToString(CultureInfo.InvariantCulture)))
            return "The ordered durable fills disagree with the order quantities or deal exposure.";
        return null;
    }

    private static void ValidateCoordinatorIdentity(DealRow deal, BotConfigurationRequest configuration,
        DcaRecoverySnapshot snapshot, DcaScopedIntent intent)
    {
        var canonicalConfig = deal.ConfigurationSnapshotJson;
        var configDigest = FinancialCanonicalJson.Digest(canonicalConfig);
        var strategyId = DeterministicGuid($"r3.3-strategy|{deal.BotId:N}|{deal.ConfigurationVersion}|{configDigest}");
        var scope = intent.Scope;
        if (snapshot.Intents.Count != 1 || snapshot.ScopeKey != scope.Key || !scope.IsValid || scope.AccountId != deal.AccountId ||
            scope.Environment != "SYNTHETIC" || scope.BotId != deal.BotId || scope.DealId != deal.Id ||
            scope.Symbol != deal.Symbol || scope.Generation != 1 || scope.Side != PositionSide.Long ||
            scope.Strategy.StrategyId != strategyId || scope.Strategy.Version != deal.ConfigurationVersion ||
            scope.Strategy.ConfigurationJson != canonicalConfig || intent.Intent.BotId != deal.BotId ||
            intent.Intent.DealId != deal.Id || intent.Intent.AccountId != deal.AccountId ||
            intent.Intent.Symbol != deal.Symbol || intent.Intent.Kind != OrderIntentKind.Entry ||
            intent.Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
            intent.Intent.IdempotencyKey != $"r3.3-{deal.Id:N}-entry" ||
            intent.DispatchBinding?.RiskV2 is null || configuration.Symbol != deal.Symbol)
            throw Hold("INCONSISTENT_QUARANTINED", deal, intent.Intent.Id, null,
                "Coordinator scope, strategy revision or entry identity conflicts with the immutable deal snapshot.");
    }

    private static RecoveryHoldException Hold(string classification, DealRow deal, Guid? intentId,
        Guid? operationId, string message) => new(classification, message, intentId, operationId);

    private static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    private static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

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

    private sealed class RecoveryHoldException(string classification, string message,
        Guid? intentId, Guid? operationId) : Exception(message)
    {
        public string Classification { get; } = classification;
        public string OperatorAction { get; } = RecoveryGuidance;
        public Guid? IntentId { get; } = intentId;
        public Guid? OperationId { get; } = operationId;
    }

    private sealed record DurableOperationRequestWire(int ContractVersion, string OperationId, string IntentId,
        string AccountScope, string ExecutionScope, IReadOnlyDictionary<string, string> Fields);
}
