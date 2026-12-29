using System.Globalization;
using System.Numerics;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

/// <summary>Builds the full synthetic account commitment set used by the versioned R7 O-2 fixture.</summary>
internal static class SyntheticO2CommitmentSnapshotBuilder
{
    public static async Task<SyntheticO2CommitmentSnapshot> ReadAsync(
        IDbContextFactory<TradingDbContext> contextFactory,
        LocalAccountBoundary accountBoundary,
        SqliteDcaIntentJournal coordinatorJournal,
        SqliteSyntheticCReservationStore cStore,
        Guid candidateDealId,
        CancellationToken cancellationToken)
    {
        var before = await cStore.GetSnapshotAsync(cancellationToken);
        var receipts = await cStore.ListCommittedReceiptsForAccountAsync(accountBoundary.AccountId, cancellationToken);
        var complete = accountBoundary.IsConfigured && accountBoundary.Environment == "SYNTHETIC" &&
            candidateDealId != Guid.Empty && before.ReservedCount == receipts.Count;
        var commitments = new List<SyntheticO2Commitment>();
        var matchedReceiptIds = new HashSet<Guid>();
        var allDealIds = new HashSet<Guid>();

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var deals = await db.Deals.AsNoTracking().Where(x => x.AccountId == accountBoundary.AccountId &&
            x.Environment == accountBoundary.Environment).ToListAsync(cancellationToken);
        var dealById = deals.ToDictionary(x => x.Id);
        var w5Rows = await db.OrderIntents.AsNoTracking().Where(x => x.AccountId == accountBoundary.AccountId)
            .ToListAsync(cancellationToken);
        var w5IntentIds = w5Rows.Select(x => x.Id).ToArray();
        var accountScope = accountBoundary.AccountId.ToString("D");
        var operations = await db.IntentOperations.AsNoTracking().Where(x => x.AccountScope == accountScope)
            .ToListAsync(cancellationToken);
        var bindings = await db.IntentReceiptBindings.AsNoTracking().Where(x => x.AccountScope == accountScope)
            .ToListAsync(cancellationToken);
        var w5ByDeal = w5Rows.GroupBy(x => x.DealId).ToDictionary(x => x.Key, x => x.ToArray());

        if (w5Rows.Any(x => !dealById.ContainsKey(x.DealId)) ||
            operations.Any(x => !w5IntentIds.Contains(x.IntentId)) ||
            bindings.Any(x => !w5IntentIds.Contains(x.IntentId)))
            complete = false;

        foreach (var receipt in receipts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (receipt.Scope.Environment != accountBoundary.Environment || !dealById.ContainsKey(receipt.Scope.DealId))
                complete = false;
        }

        foreach (var deal in deals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deal.Id == candidateDealId) continue;
            var dealReceipts = receipts.Where(x => x.Scope.DealId == deal.Id).ToArray();
            if (deal.State is not ("SyntheticPending" or "SyntheticOpen"))
            {
                var inactiveW5 = w5ByDeal.GetValueOrDefault(deal.Id) ?? [];
                if (dealReceipts.Length != 0 || inactiveW5.Length != 0 ||
                    inactiveW5.Any(x => operations.Any(y => y.IntentId == x.Id) || bindings.Any(y => y.IntentId == x.Id)))
                    complete = false;
                continue;
            }
            allDealIds.Add(deal.Id);

            BotConfigurationRequest configuration;
            DcaPlan plan;
            DcaExecutionScope scope;
            try
            {
                (configuration, plan) = SyntheticDealConfigurationSnapshot.Read(deal);
                scope = SyntheticExecutionService.CreateScope(deal);
            }
            catch (Exception ex) when (ex is InvalidDataException or ProductInputException or ArgumentException or FormatException)
            {
                complete = false;
                continue;
            }

            var recovery = coordinatorJournal.FindExistingRecovery(scope.Key);
            if (recovery is null || !recovery.Complete || recovery.Quarantined || !recovery.ExposureKnown ||
                recovery.Intents.Any(x => x.Scope != scope || x.Intent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging)))
            {
                complete = false;
                continue;
            }

            var orderByIndex = new Dictionary<int, DcaScopedIntent>();
            foreach (var order in recovery.Intents)
            {
                if (order.LadderIndex < 0 || order.LadderIndex >= plan.Orders.Count ||
                    order.Intent.Kind != (order.LadderIndex == 0 ? OrderIntentKind.Entry : OrderIntentKind.Averaging) ||
                    order.Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                    !orderByIndex.TryAdd(order.LadderIndex, order))
                    complete = false;
            }
            if (!orderByIndex.ContainsKey(0) || orderByIndex.Count != dealReceipts.Length ||
                orderByIndex.Count != recovery.Intents.Count ||
                (w5ByDeal.GetValueOrDefault(deal.Id)?.Length ?? 0) != orderByIndex.Count ||
                (w5ByDeal.GetValueOrDefault(deal.Id) ?? []).Any(x => !recovery.Intents.Any(y => y.Intent.Id == x.Id)))
                complete = false;

            foreach (var actual in orderByIndex.Values)
            {
                var planned = plan.Orders[actual.LadderIndex];
                var risk = actual.DispatchBinding?.RiskV2;
                if (actual.Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                    ExactRational.Parse(actual.Intent.RequestedAmount.ToString(CultureInfo.InvariantCulture)) != planned.CoinQuantity ||
                    !ValidRiskEvidence(risk, scope, plan, planned, actual.Intent.RequestedAmount))
                    complete = false;

                var row = w5Rows.SingleOrDefault(x => x.Id == actual.Intent.Id);
                var operation = operations.SingleOrDefault(x => x.IntentId == actual.Intent.Id);
                var binding = bindings.SingleOrDefault(x => x.IntentId == actual.Intent.Id);
                var quoteDecimal = decimal.Parse(planned.QuoteNotional.ToCanonicalDecimal(), CultureInfo.InvariantCulture);
                if (row is null || row.DealId != deal.Id || row.BotId != deal.BotId || row.Symbol != deal.Symbol ||
                    row.Kind != actual.Intent.Kind.ToString() ||
                    row.State != "Durable" || row.RequestedAmount != quoteDecimal ||
                    row.AmountUnit != RequestedAmountUnit.QuoteNotional.ToString() ||
                    row.IdempotencyKey != actual.Intent.IdempotencyKey || operation is null ||
                    operation.State != "Reconciled" || operation.OperationId != DeterministicOperationId(actual.Intent.Id) ||
                    operation.AccountScope != accountScope ||
                    operation.ExecutionScope != $"SYNTHETIC:SYNTHETIC:{deal.Id:D}:1:{deal.ConfigurationVersion}" ||
                    binding is null || binding.OperationId != operation.OperationId ||
                    binding.RequestDigest != operation.RequestDigest || binding.ReceiptId.Length == 0 ||
                    binding.AccountScope != accountScope || binding.ExecutionScope != operation.ExecutionScope)
                    complete = false;

                var receipt = dealReceipts.SingleOrDefault(x => x.Scope.BIntentId == actual.Intent.Id);
                if (receipt is null)
                {
                    complete = false;
                    continue;
                }
                if (receipt.Scope.ClientOrderId != actual.Intent.IdempotencyKey ||
                    !ReceiptAmountMatches(receipt, planned.QuoteNotional))
                {
                    complete = false;
                    continue;
                }
                var disposition = await cStore.ReadDispositionSnapshotAsync(receipt.OperationId, cancellationToken);
                if (receipt.OperationId != DeterministicOperationId(actual.Intent.Id) ||
                    receipt.Scope.AccountId != accountBoundary.AccountId || receipt.Scope.Environment != accountBoundary.Environment ||
                    receipt.Scope.DealId != deal.Id || receipt.Scope.BIntentId != actual.Intent.Id ||
                    receipt.Scope.ClientOrderId != actual.Intent.IdempotencyKey ||
                    disposition is null || disposition.ReservationReceipt != receipt ||
                    disposition.CurrentStatus is not ("HELD" or "UNKNOWN"))
                    complete = false;
                if (binding is not null && binding.ReceiptId != receipt.ReceiptId.ToString("D"))
                    complete = false;
                matchedReceiptIds.Add(receipt.OperationId);
            }

            for (var index = 0; index < plan.Orders.Count; index++)
            {
                var planned = plan.Orders[index];
                if (!orderByIndex.TryGetValue(index, out var actual))
                {
                    commitments.Add(new SyntheticO2Commitment($"planned:{deal.Id:N}:order:{index}", deal.Id,
                        planned.QuoteNotional.ToCanonicalDecimal(), SyntheticO2CommitmentState.Planned));
                    continue;
                }

                var receipt = dealReceipts.SingleOrDefault(x => x.Scope.BIntentId == actual.Intent.Id);
                var state = StateFor(actual.State, receipt is null ? null : await cStore.ReadDispositionSnapshotAsync(
                    receipt.OperationId, cancellationToken));
                commitments.Add(new SyntheticO2Commitment(actual.Intent.Id.ToString("N"), deal.Id,
                    planned.QuoteNotional.ToCanonicalDecimal(), state));
            }
        }

        foreach (var receipt in receipts.Where(x => x.Scope.DealId != candidateDealId))
            if (!matchedReceiptIds.Contains(receipt.OperationId) || !allDealIds.Contains(receipt.Scope.DealId))
                complete = false;

        var after = await cStore.GetSnapshotAsync(cancellationToken);
        if (after.Version != before.Version || after.ReservedCount != before.ReservedCount || after.Holds != before.Holds)
            complete = false;
        return SyntheticO2RiskFixture.CreateCommitmentSnapshot(accountBoundary.AccountId.ToString("N"),
            accountBoundary.Environment, before.Version, SyntheticO2RiskFixture.DrawdownConsumed,
            commitments, complete);
    }

    private static SyntheticO2CommitmentState StateFor(DcaCoordinatedOrderState state,
        SyntheticCReservationDispositionSnapshotV1? disposition)
    {
        if (disposition?.CurrentStatus == "UNKNOWN" || state == DcaCoordinatedOrderState.Unknown)
            return SyntheticO2CommitmentState.Unknown;
        return state switch
        {
            DcaCoordinatedOrderState.Durable or DcaCoordinatedOrderState.Acknowledged => SyntheticO2CommitmentState.Pending,
            DcaCoordinatedOrderState.PartiallyFilled => SyntheticO2CommitmentState.PartiallyFilled,
            DcaCoordinatedOrderState.Filled => SyntheticO2CommitmentState.Filled,
            DcaCoordinatedOrderState.Cancelled or DcaCoordinatedOrderState.Rejected => SyntheticO2CommitmentState.Reserved,
            _ => SyntheticO2CommitmentState.Unknown
        };
    }

    private static bool ReceiptAmountMatches(BcReservationReceiptV1 receipt, ExactRational expected)
    {
        if (!BigInteger.TryParse(receipt.AmountNumerator, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var numerator) ||
            !BigInteger.TryParse(receipt.AmountDenominator, NumberStyles.None, CultureInfo.InvariantCulture, out var denominator) || denominator <= 0)
            return false;
        return ExactRational.FromInteger(numerator) / ExactRational.FromInteger(denominator) == expected;
    }

    private static bool ValidRiskEvidence(DcaRiskContractV2? risk, DcaExecutionScope scope, DcaPlan plan,
        DcaPlannedOrder planned, decimal requestedQuantity)
    {
        if (risk is null || !risk.IsValid(scope, risk.ObservedAtUtc, TimeSpan.Zero) ||
            !risk.MapsBaseQuantityExactly(requestedQuantity) || risk.Revision != SyntheticO2RiskFixture.ProfileRevision ||
            !risk.Provenance.StartsWith($"controlled-synthetic-profile:{SyntheticO2RiskFixture.FixtureId}:",
                StringComparison.Ordinal)) return false;
        var provenance = risk.Provenance[$"controlled-synthetic-profile:{SyntheticO2RiskFixture.FixtureId}:".Length..].Split(':');
        if (provenance.Length != 2 || provenance[0] != SyntheticO2RiskFixture.ComputePlanDigest(plan) ||
            !IsSha256Digest(provenance[1])) return false;
        try
        {
            return ExactRational.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.PlannedQuoteNotional).ExactAmount) == planned.QuoteNotional &&
                ExactRational.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.ReferencePrice).ExactAmount) == planned.Price &&
                ExactRational.Parse(risk.Values.Single(x => x.Dimension == DcaRiskDimension.CandidateModeledLoss).ExactAmount) ==
                    plan.RequiredQuoteNotional * ExactRational.Parse("0.05");
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        { return false; }
    }

    private static bool IsSha256Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static Guid DeterministicOperationId(Guid intentId) => new(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"r3.3-operation|{intentId:N}")).AsSpan(0, 16));
}
