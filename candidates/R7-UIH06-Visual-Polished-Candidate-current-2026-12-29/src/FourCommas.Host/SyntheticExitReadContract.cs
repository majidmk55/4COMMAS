using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

public sealed record SyntheticExitFillReadModel(string FillId, Guid IntentId, decimal Quantity,
    string QuantityUnit, decimal Price, DateTimeOffset FilledAtUtc, long Sequence);

public sealed record SyntheticExitFixtureRequest(decimal? Bid, decimal? Ask,
    DateTimeOffset? ObservedAtUtc, long Sequence, long PreviousSequence, TimeSpan MaxAge,
    decimal? TakeProfit, decimal? StopLoss, decimal? FillQuantity = null);

public sealed record SyntheticExitReadModel(string State, bool Complete, string Freshness,
    Guid AccountId, string Environment, Guid DealId, int PositionGeneration, int StrategyRevision,
    Guid? IntentId, string? Role, int? ExitOrdinal, decimal? FrozenQuantity, string? QuantityUnit,
    string? PayloadDigest, string? QuoteIdentity, string? QuotePayloadDigest, decimal? Bid,
    decimal? Ask, DateTimeOffset? QuoteObservedAtUtc, long? QuoteSequence, string? TriggerDecision,
    IReadOnlyList<SyntheticExitFillReadModel> Fills,
    decimal? CumulativeFilledQuantity, decimal? ResidualQuantity, Guid? ReservationReceiptId,
    string? ReservationDisposition, string? ReservedQuantity, string ReconciliationStatus,
    string? NoRetryReason, bool TerminalFlatAuthority, bool ReleaseAuthority, string? UnavailableReason);

public sealed partial class SyntheticExecutionService
{
    /// <summary>
    /// Authenticated read-only view over persisted synthetic exit evidence. Missing, stale,
    /// conflicting or incomplete evidence is reported as unavailable. This is not settlement,
    /// terminal-flat or reservation-release authority.
    /// </summary>
    public async Task<SyntheticExitReadModel> ReadSyntheticExitAsync(Guid dealId,
        CancellationToken cancellationToken = default)
    {
        await recoveryState.Gate.WaitAsync(cancellationToken);
        try
        {
            const string unavailable = "UNAVAILABLE";
            var emptyFills = Array.Empty<SyntheticExitFillReadModel>();
            if (!accountBoundary.IsConfigured || accountBoundary.Environment != "SYNTHETIC" || dealId == Guid.Empty)
                return Unavailable("REQUEST_SCOPE_INVALID");
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dealId &&
                x.AccountId == accountBoundary.AccountId && x.Environment == "SYNTHETIC", cancellationToken);
            if (deal is null || deal.ConfigurationVersion < 1)
                return Unavailable("DEAL_OR_STRATEGY_REVISION_UNAVAILABLE");
            DcaExecutionScope scope;
            try { scope = CreateScope(deal); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Unavailable("SCOPE_INVALID"); }
            if (!scope.IsValid || scope.AccountId != accountBoundary.AccountId ||
                scope.Environment != "SYNTHETIC" || scope.DealId != dealId ||
                scope.Generation != 1 || scope.Strategy.Version != deal.ConfigurationVersion)
                return Unavailable("SCOPE_CONFLICT");
            var snapshot = coordinatorJournal.FindExistingRecovery(scope.Key);
            if (snapshot is not { Complete: true, Quarantined: false } ||
                snapshot.Intents.Any(x => x.Scope != scope))
                return Unavailable("COORDINATOR_EVIDENCE_INCOMPLETE");
            var exits = snapshot.Intents.Where(x =>
                x.Intent.Kind is OrderIntentKind.TakeProfit or OrderIntentKind.StopLoss).ToArray();
            if (exits.Length > 1) return Unavailable("MULTIPLE_EXIT_INTENTS");
            var quoteRow = await db.DomainEvents.AsNoTracking().Where(x => x.AggregateId == dealId &&
                x.EventType == "SyntheticExitQuoteV1").OrderByDescending(x => x.Sequence).FirstOrDefaultAsync(cancellationToken);
            if (quoteRow is null) return Unavailable("ACCEPTED_QUOTE_MISSING");
            ExitQuoteCursor? cursor;
            try { cursor = JsonSerializer.Deserialize<ExitQuoteCursor>(quoteRow.PayloadJson); }
            catch (JsonException) { return Unavailable("QUOTE_CURSOR_INVALID"); }
            if (cursor is null || string.IsNullOrWhiteSpace(cursor.Payload) ||
                Hash(cursor.Payload) != cursor.Digest)
                return Unavailable("QUOTE_DIGEST_INVALID");
            JsonDocument quoteDoc;
            try { quoteDoc = JsonDocument.Parse(cursor.Payload); }
            catch (JsonException) { return Unavailable("QUOTE_PAYLOAD_INVALID"); }
            using (quoteDoc)
            {
                var q = quoteDoc.RootElement;
                if (q.ValueKind != JsonValueKind.Object)
                    return Unavailable("QUOTE_PAYLOAD_INVALID");
                if (!q.TryGetProperty("decision", out var decisionElement) ||
                    decisionElement.ValueKind != JsonValueKind.String)
                    return Unavailable("QUOTE_DECISION_MISSING_OR_LEGACY_SCHEMA");
                var decision = decisionElement.GetString();
                if (decision is not (nameof(SyntheticExitTriggerStatus.None) or
                    nameof(SyntheticExitTriggerStatus.TakeProfit) or
                    nameof(SyntheticExitTriggerStatus.StopLoss)))
                    return Unavailable("QUOTE_DECISION_INVALID");
                string payloadScope;
                long payloadSequence;
                DateTimeOffset payloadObservedAtUtc;
                decimal? bid;
                decimal? ask;
                long maxAgeTicks;
                decimal? takeProfit;
                decimal? stopLoss;
                try
                {
                    payloadScope = q.GetProperty("scopeKey").GetString() ??
                        throw new JsonException("Quote scope is null.");
                    payloadSequence = q.GetProperty("sequence").GetInt64();
                    payloadObservedAtUtc = q.GetProperty("observedAtUtc").GetDateTimeOffset();
                    bid = q.GetProperty("bid").Deserialize<decimal?>();
                    ask = q.GetProperty("ask").Deserialize<decimal?>();
                    maxAgeTicks = q.GetProperty("maxAgeTicks").GetInt64();
                    takeProfit = q.GetProperty("takeProfit").Deserialize<decimal?>();
                    stopLoss = q.GetProperty("stopLoss").Deserialize<decimal?>();
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or
                    KeyNotFoundException or FormatException or OverflowException)
                {
                    return Unavailable("QUOTE_PAYLOAD_INVALID");
                }
                if (payloadScope != scope.Key || payloadSequence != cursor.Sequence ||
                    payloadObservedAtUtc != cursor.ObservedAtUtc)
                    return Unavailable("QUOTE_SCOPE_OR_IDENTITY_CONFLICT");
                if (maxAgeTicks <= 0) return Unavailable("QUOTE_POLICY_INVALID");
                var maxAge = TimeSpan.FromTicks(maxAgeTicks);
                var now = DateTimeOffset.UtcNow;
                if (cursor.ObservedAtUtc > now || now - cursor.ObservedAtUtc > maxAge)
                    return Unavailable("QUOTE_STALE_OR_FUTURE");
                var expectedPolicy = Hash(JsonSerializer.Serialize(new { scopeKey = scope.Key,
                    maxAgeTicks, takeProfit, stopLoss }));
                if (cursor.PolicyDigest != expectedPolicy) return Unavailable("QUOTE_POLICY_DIGEST_CONFLICT");
                var role = exits.SingleOrDefault();
                if (role is not null && role.Intent.IdempotencyKey != $"synthetic-exit:{scope.Key}:1")
                    return Unavailable("EXIT_ORDINAL_OR_IDENTITY_CONFLICT");
                if (role is not null &&
                    ((role.Intent.Kind == OrderIntentKind.TakeProfit && decision != nameof(SyntheticExitTriggerStatus.TakeProfit)) ||
                     (role.Intent.Kind == OrderIntentKind.StopLoss && decision != nameof(SyntheticExitTriggerStatus.StopLoss))))
                    return Unavailable("QUOTE_DECISION_EXIT_ROLE_CONFLICT");
                var fills = role is null ? emptyFills : snapshot.Fills.Where(x => x.IntentId == role.Intent.Id)
                    .OrderBy(x => x.Sequence).Select(x => new SyntheticExitFillReadModel(
                        x.VenueFillId, x.IntentId, x.Quantity, x.QuantityUnit.ToString(), x.Price,
                        x.FilledAtUtc, x.Sequence)).ToArray();
                if (role is not null && !await SyntheticExitProjectionReadback.VerifyAsync(db, role, cancellationToken))
                    return Unavailable("W5_PROJECTION_UNVERIFIED");
                var receipt = await cStore.ListCommittedReceiptsForDealAsync(accountBoundary.AccountId,
                    dealId, cancellationToken);
                var entry = snapshot.Intents.SingleOrDefault(x => x.Intent.Kind == OrderIntentKind.Entry);
                var bound = entry is null ? null : receipt.SingleOrDefault(x => x.Scope.BIntentId == entry.Intent.Id);
                var disposition = bound is null ? null : await cStore.ReadDispositionSnapshotAsync(bound.OperationId,
                    cancellationToken);
                if (bound is null || disposition is null || disposition.ReservationReceipt != bound)
                    return Unavailable("ORIGINAL_RESERVATION_UNREADABLE");
                if (role is not null)
                {
                    var request = new BcReservationReceiptRequestV1(bound.Scope, bound.OperationId,
                        bound.AmountNumerator, bound.AmountDenominator, bound.CapacityVersionBefore,
                        bound.SnapshotId, bound.SnapshotDigest, bound.PolicyRevision,
                        bound.ConfigurationRevision, bound.DecisionDigest);
                    try
                    {
                        // Only independently validated host receipt prefixes may be ignored
                        // by the read-only B06 fill replay check.
                        var hostReceipts = await db.FinancialSettlementReceipts.AsNoTracking().Where(x =>
                            x.AccountScope == accountBoundary.AccountId.ToString("D") &&
                            x.Environment == "SYNTHETIC" && x.DealId == dealId &&
                            x.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1")
                            .OrderBy(x => x.Revision).ToListAsync(cancellationToken);
                        var verifiedIds = new HashSet<Guid>();
                        if (hostReceipts.Count > 0)
                        {
                            var verified = settlementService is null ? null :
                                await settlementService.ValidateRecoveryPrefixAsync(scope, cancellationToken);
                            if (verified?.Disposition != FinancialSettlementDisposition.ExactReplay ||
                                verified.ReceiptId != hostReceipts[^1].Id ||
                                hostReceipts.Select(x => x.SettlementIdentity).Distinct().Count() != 1)
                                throw new InvalidDataException("Host exit settlement integrity is unresolved.");
                            verifiedIds.UnionWith(hostReceipts.Select(x => x.Id));
                        }
                        await financialIntegration.PreflightSyntheticExitGrossFillsAsync(
                            coordinatorJournal, scope, role.Intent.Id, request, cancellationToken, verifiedIds);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
                        ArgumentException or KeyNotFoundException)
                    {
                        return Unavailable("B06_EXIT_EVIDENCE_INCOMPLETE_OR_CONFLICTING");
                    }
                }
                var filled = fills.Sum(x => x.Quantity);
                var remaining = role is null ? snapshot.ExposureQuantity : role.Intent.RequestedAmount - filled;
                var digest = role?.DispatchBinding?.Numeric.EvidenceId;
                var digestValue = digest is not null && digest.StartsWith("exit-v1:", StringComparison.Ordinal)
                    ? digest[(digest.LastIndexOf(':') + 1)..] : null;
                if (role is not null && (string.IsNullOrWhiteSpace(digestValue) ||
                    role.Intent.AmountUnit != RequestedAmountUnit.VerifiedBaseQuantity ||
                    fills.Any(x => x.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity.ToString()) ||
                    filled > role.Intent.RequestedAmount || remaining < 0))
                    return Unavailable("EXIT_FILL_OR_INTENT_CONFLICT");
                return new SyntheticExitReadModel(role is null ? decision! : role.State.ToString(),
                    true, "FRESH", scope.AccountId, scope.Environment, scope.DealId, scope.Generation,
                    scope.Strategy.Version, role?.Intent.Id, role?.Intent.Kind.ToString(), role is null ? null : 1,
                    role?.Intent.RequestedAmount, role?.Intent.AmountUnit.ToString(), digestValue,
                    quoteRow.EventId.ToString("D"), cursor.Digest, bid, ask, cursor.ObservedAtUtc,
                    cursor.Sequence, decision, fills, filled,
                    role is null ? snapshot.ExposureQuantity : remaining,
                    bound.ReceiptId, disposition.CurrentStatus,
                    $"{bound.AmountNumerator}/{bound.AmountDenominator}", recoveryState.Snapshot.State,
                    role is null ? null : role.State switch
                    {
                        DcaCoordinatedOrderState.Unknown => "UNKNOWN_DISPATCH_NO_RETRY",
                        DcaCoordinatedOrderState.PartiallyFilled => "PARTIAL_EXIT_RECONCILIATION_REQUIRED",
                        DcaCoordinatedOrderState.Filled => "INDEPENDENT_TERMINAL_FLAT_REQUIRED",
                        _ => "DURABLE_EXIT_REQUIRES_RECONCILIATION"
                    }, false, false, null);
            }

            SyntheticExitReadModel Unavailable(string reason) => new(unavailable, false, "UNVERIFIED",
                accountBoundary.AccountId, "SYNTHETIC", dealId, 0, 0, null, null, null, null,
                null, null, null, null, null, null, null, null, null, emptyFills, null, null, null,
                null, null, recoveryState.Snapshot.State, "NO_RETRY_UNVERIFIED_EVIDENCE", false, false, reason);
        }
        finally { recoveryState.Gate.Release(); }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
