using System.Data;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence;

public sealed partial class FinancialEventStore(IDbContextFactory<TradingDbContext> contextFactory,
    IB06PersistenceFaultInjector? faultInjector = null,
    ISyntheticCorrectionAuthority? correctionAuthority = null) : IFinancialEventStore
{
    private readonly IB06PersistenceFaultInjector _faults = faultInjector ?? NoOpFaultInjector.Instance;

    /// <summary>Checks an append-only fill set without inserting events or conflict records.</summary>
    public async Task ValidateFillReplayAsync(IReadOnlyList<FinancialEventEvidenceV1> inputs,
        CancellationToken cancellationToken = default, IReadOnlySet<Guid>? verifiedHostReceiptIds = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) return;
        foreach (var input in inputs) ValidateEventInput(input);
        var first = inputs[0].Event;
        if (inputs.Any(x => x.Event.AccountScope != first.AccountScope || x.Event.DealId != first.DealId ||
                x.Event.Environment != first.Environment || x.Event.Source != FinancialEventSource.Fills ||
                x.Event.CorrectionOf is not null || x.DealScope is null) ||
            inputs.Select(x => x.Event.EventIdentity).Distinct(StringComparer.Ordinal).Count() != inputs.Count ||
            inputs.Select(x => (x.SourceSystemId, x.NativeSourceId)).Distinct().Count() != inputs.Count)
            throw new InvalidDataException("Averaging fill replay inputs contain inconsistent or duplicate identities.");

        var expected = inputs.ToDictionary(x => x.Event.EventIdentity, StringComparer.Ordinal);
        var nativeKeys = inputs.Select(x => (x.SourceSystemId, x.NativeSourceId)).ToHashSet();
        var scopes = inputs.Select(x => x.DealScope!).Distinct(StringComparer.Ordinal).ToArray();
        var identities = expected.Keys.ToArray();
        var nativeIds = inputs.Select(x => x.NativeSourceId).Distinct(StringComparer.Ordinal).ToArray();
        var fillSource = FinancialEventSource.Fills.ToString();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.FinancialEvents.AsNoTracking().Where(x =>
            x.AccountScope == first.AccountScope && x.Environment == first.Environment && x.DealId == first.DealId &&
            (scopes.Contains(x.DealScope!) || (x.Source == fillSource && identities.Contains(x.EventIdentity)) ||
                nativeIds.Contains(x.NativeSourceId))).ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            if (!scopes.Contains(row.DealScope, StringComparer.Ordinal) &&
                !(row.Source == fillSource && expected.ContainsKey(row.EventIdentity)) &&
                !nativeKeys.Contains((row.SourceSystemId, row.NativeSourceId))) continue;
            if (row.Source != fillSource || !expected.TryGetValue(row.EventIdentity, out var input) ||
                !EventEquivalent(row, input))
                throw new InvalidDataException("Existing B06 evidence conflicts with the canonical averaging fill replay.");
        }

        var rowIds = rows.Where(x => scopes.Contains(x.DealScope, StringComparer.Ordinal)).Select(x => x.Id).ToArray();
        var allowed = (verifiedHostReceiptIds ?? new HashSet<Guid>()).ToArray();
        if (await db.FinancialEventConflicts.AsNoTracking().AnyAsync(x =>
                x.AccountScope == first.AccountScope && x.Environment == first.Environment &&
                ((x.Source == fillSource && identities.Contains(x.EventIdentity)) ||
                    (x.OriginalEventId.HasValue && rowIds.Contains(x.OriginalEventId.Value))), cancellationToken) ||
            await db.FinancialHistoryCoverages.AsNoTracking().AnyAsync(x => x.AccountScope == first.AccountScope &&
                x.Environment == first.Environment && x.DealId == first.DealId && scopes.Contains(x.DealScope!), cancellationToken) ||
            await db.FinancialSettlementReceipts.AsNoTracking().AnyAsync(x => x.AccountScope == first.AccountScope &&
                x.Environment == first.Environment && x.DealId == first.DealId && scopes.Contains(x.DealScope!), cancellationToken) ||
            await db.FinancialSettlementReceiptEvents.AsNoTracking().AnyAsync(x =>
                rowIds.Contains(x.FinancialEventId) &&
                !(allowed.Contains(x.ReceiptId) && db.FinancialSettlementReceipts.Any(r => r.Id == x.ReceiptId &&
                    r.SourceContractRevision == "4COMMAS.HostSyntheticSettlement.v1")), cancellationToken))
            throw new InvalidDataException("Averaging fill replay scopes contain unsupported B06 conflicts, coverage or settlement.");
    }

    public async Task<FinancialEventAppendResult> AppendEventAsync(FinancialEventEvidenceV1 input,
        CancellationToken cancellationToken = default)
    {
        ValidateEventInput(input);
        for (var attempt = 0; ; attempt++)
        {
            try { return await AppendEventCoreAsync(input, cancellationToken); }
            catch (Exception ex) when (attempt < 5 && IsRetryableSqlite(ex))
            { await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken); }
        }
    }

    private async Task<FinancialEventAppendResult> AppendEventCoreAsync(FinancialEventEvidenceV1 input,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var existing = await db.FinancialEvents.SingleOrDefaultAsync(x =>
            x.AccountScope == input.Event.AccountScope && x.Environment == input.Event.Environment &&
            x.DealId == input.Event.DealId && x.Source == input.Event.Source.ToString() &&
            x.EventIdentity == input.Event.EventIdentity, cancellationToken);
        if (existing is not null)
        {
            var result = EventEquivalent(existing, input)
                ? new FinancialEventAppendResult(FinancialEventAppendDisposition.ExactReplay, existing.Id, null)
                : await RecordConflictAsync(db, existing, input, "EVENT_IDENTITY_PAYLOAD_CONFLICT", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return result;
        }

        var nativeAlias = await db.FinancialEvents.SingleOrDefaultAsync(x =>
            x.AccountScope == input.Event.AccountScope && x.Environment == input.Event.Environment &&
                x.DealId == input.Event.DealId &&
                x.SourceSystemId == input.SourceSystemId && x.NativeSourceId == input.NativeSourceId, cancellationToken);
        if (nativeAlias is not null)
        {
            var result = await RecordConflictAsync(db, nativeAlias, input, "NATIVE_SOURCE_ID_REUSED", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return result;
        }

        FinancialEventRow? parent;
        try { parent = await FindCorrectionParentAsync(db, input, cancellationToken); }
        catch (FinancialLedgerContractException ex)
        {
            db.FinancialEventConflicts.Add(ToConflictRow(null, input, ex.Code));
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new FinancialEventAppendResult(FinancialEventAppendDisposition.Conflict, null, ex.Code);
        }
        var row = ToRow(input, parent?.Id);
        row.CorrectionParentSourceRevision = parent?.SourceRevision;
        db.FinancialEvents.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await _faults.AfterFinancialEventInsertedAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new FinancialEventAppendResult(FinancialEventAppendDisposition.Added, row.Id, null);
    }

    /// <summary>
    /// Atomically appends the missing rows in one Coordinator order's complete fill set. Exact existing rows
    /// are replayed; a conflicting identity is durably recorded and prevents every new row in this batch.
    /// </summary>
    public async Task<IReadOnlyList<FinancialEventAppendResult>> AppendFillBatchAtomicallyAsync(
        IReadOnlyList<FinancialEventEvidenceV1> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) return Array.Empty<FinancialEventAppendResult>();
        foreach (var input in inputs)
        {
            ValidateEventInput(input);
            if (input.Event.Source != FinancialEventSource.Fills || input.Event.CorrectionOf is not null ||
                input.CorrectionTreatment != FinancialCorrectionTreatment.None || string.IsNullOrWhiteSpace(input.DealScope))
                throw new InvalidDataException("Atomic fill batches accept only attributed, non-correction B06 fill evidence.");
        }

        var first = inputs[0].Event;
        if (inputs.Any(x => x.Event.AccountScope != first.AccountScope || x.Event.DealId != first.DealId ||
                x.Event.Environment != first.Environment || x.DealScope != inputs[0].DealScope) ||
            inputs.Select(x => (x.Event.Source, x.Event.EventIdentity)).Distinct().Count() != inputs.Count ||
            inputs.Select(x => (x.SourceSystemId, x.NativeSourceId)).Distinct().Count() != inputs.Count)
            throw new InvalidDataException("Atomic fill batch must have one deal scope and unique event/native identities.");

        for (var attempt = 0; ; attempt++)
        {
            try { return await AppendFillBatchCoreAsync(inputs, cancellationToken); }
            catch (Exception ex) when (attempt < 5 && IsRetryableSqlite(ex))
            { await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken); }
        }
    }

    private async Task<IReadOnlyList<FinancialEventAppendResult>> AppendFillBatchCoreAsync(
        IReadOnlyList<FinancialEventEvidenceV1> inputs, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var results = new FinancialEventAppendResult?[inputs.Count];
        var additions = new List<(int Index, FinancialEventEvidenceV1 Evidence)>();
        var conflictFound = false;

        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            var existing = await db.FinancialEvents.SingleOrDefaultAsync(x =>
                x.AccountScope == input.Event.AccountScope && x.Environment == input.Event.Environment &&
                x.DealId == input.Event.DealId && x.Source == FinancialEventSource.Fills.ToString() &&
                x.EventIdentity == input.Event.EventIdentity, cancellationToken);
            if (existing is not null)
            {
                if (EventEquivalent(existing, input))
                    results[index] = new FinancialEventAppendResult(FinancialEventAppendDisposition.ExactReplay,
                        existing.Id, null);
                else
                {
                    results[index] = await RecordConflictAsync(db, existing, input,
                        "EVENT_IDENTITY_PAYLOAD_CONFLICT", cancellationToken);
                    conflictFound = true;
                }
                continue;
            }

            var nativeAlias = await db.FinancialEvents.SingleOrDefaultAsync(x =>
                x.AccountScope == input.Event.AccountScope && x.Environment == input.Event.Environment &&
                x.DealId == input.Event.DealId && x.SourceSystemId == input.SourceSystemId &&
                x.NativeSourceId == input.NativeSourceId, cancellationToken);
            if (nativeAlias is not null)
            {
                results[index] = await RecordConflictAsync(db, nativeAlias, input,
                    "NATIVE_SOURCE_ID_REUSED", cancellationToken);
                conflictFound = true;
                continue;
            }

            additions.Add((index, input));
        }

        if (conflictFound)
        {
            for (var index = 0; index < results.Length; index++)
                results[index] ??= new FinancialEventAppendResult(FinancialEventAppendDisposition.Conflict,
                    null, "FILL_BATCH_ABORTED_BY_CONFLICT");
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return results.Select(x => x!).ToArray();
        }

        foreach (var (index, input) in additions)
        {
            var row = ToRow(input, null);
            db.FinancialEvents.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            await _faults.AfterFinancialEventInsertedAsync(cancellationToken);
            results[index] = new FinancialEventAppendResult(FinancialEventAppendDisposition.Added, row.Id, null);
        }

        await tx.CommitAsync(cancellationToken);
        return results.Select(x => x!).ToArray();
    }

    public async Task<FinancialHistoryCoverageResult> RecordHistoryCoverageAsync(FinancialHistoryCoverageV1 input,
        CancellationToken cancellationToken = default)
    {
        ValidateCoverageInput(input);
        for (var attempt = 0; ; attempt++)
        {
            try { return await RecordCoverageCoreAsync(input, cancellationToken); }
            catch (Exception ex) when (attempt < 5 && IsRetryableSqlite(ex))
            { await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken); }
        }
    }

    private async Task<FinancialHistoryCoverageResult> RecordCoverageCoreAsync(FinancialHistoryCoverageV1 input,
        CancellationToken cancellationToken)
    {
        var canonical = CanonicalCoverage(input);
        var digest = FinancialCanonicalJson.Digest(canonical);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var existing = await db.FinancialHistoryCoverages.SingleOrDefaultAsync(x => x.CoverageId == input.CoverageId, cancellationToken);
        if (existing is not null)
        {
            if (existing.CoverageKeyDigest == digest)
            {
                await tx.CommitAsync(cancellationToken);
                return new FinancialHistoryCoverageResult(FinancialHistoryCoverageDisposition.ExactReplay, existing.CoverageId, digest, null);
            }
            db.FinancialHistoryCoverageConflicts.Add(new FinancialHistoryCoverageConflictRow
            {
                Id = Guid.NewGuid(), OriginalCoverageId = existing.CoverageId,
                AttemptedCoverageDigest = digest, AttemptedEvidenceJson = canonical,
                ConflictCode = "COVERAGE_IDENTITY_PAYLOAD_CONFLICT", ObservedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new FinancialHistoryCoverageResult(FinancialHistoryCoverageDisposition.Conflict, existing.CoverageId, digest,
                "COVERAGE_IDENTITY_PAYLOAD_CONFLICT");
        }
        var row = ToCoverageRow(input, canonical, digest);
        db.FinancialHistoryCoverages.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new FinancialHistoryCoverageResult(FinancialHistoryCoverageDisposition.Added, row.CoverageId, digest, null);
    }

    public async Task<FinancialSettlementResult> CreateSettlementAsync(FinancialSettlementRequestV1 request,
        CancellationToken cancellationToken = default)
    {
        ValidateSettlementRequest(request);
        for (var attempt = 0; ; attempt++)
        {
            try { return await CreateSettlementCoreAsync(request, cancellationToken); }
            catch (Exception ex) when (attempt < 5 && IsRetryableSqlite(ex))
            { await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken); }
        }
    }

    private async Task<FinancialSettlementResult> CreateSettlementCoreAsync(FinancialSettlementRequestV1 request,
        CancellationToken cancellationToken)
    {
        var requestDigest = FinancialCanonicalJson.Digest(CanonicalSettlementRequest(request));
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var existing = await db.FinancialSettlementReceipts.SingleOrDefaultAsync(x =>
            x.SettlementIdentity == request.SettlementIdentity && x.Revision == request.Revision, cancellationToken);
        if (existing is not null)
        {
            if (existing.RequestDigest != requestDigest)
            {
                await tx.CommitAsync(cancellationToken);
                return new FinancialSettlementResult(FinancialSettlementDisposition.Conflict, existing.Id,
                    existing.ReceiptDigest, DeserializeTotals(existing.TotalsJson), ["SETTLEMENT_REVISION_CONFLICT"]);
            }
            var integrityReasons = await ValidatePersistedSettlementAsync(db, existing, request, requestDigest,
                cancellationToken);
            await tx.CommitAsync(cancellationToken);
            if (integrityReasons.Count > 0)
                return new FinancialSettlementResult(FinancialSettlementDisposition.Conflict, existing.Id,
                    existing.ReceiptDigest, SafeDeserializeTotals(existing.TotalsJson), integrityReasons);
            return new FinancialSettlementResult(FinancialSettlementDisposition.ExactReplay, existing.Id,
                existing.ReceiptDigest, DeserializeTotals(existing.TotalsJson), []);
        }

        var priorRevision = await db.FinancialSettlementReceipts.AsNoTracking().Where(x =>
                x.SettlementIdentity == request.SettlementIdentity)
            .MaxAsync(x => (int?)x.Revision, cancellationToken);
        if (request.Revision != (priorRevision ?? 0) + 1)
        {
            await tx.CommitAsync(cancellationToken);
            return Blocked("SETTLEMENT_REVISION_GAP");
        }

        var eventConflict = await db.FinancialEventConflicts.AsNoTracking().AnyAsync(x =>
            x.AccountScope == request.AccountScope && x.Environment == request.Environment, cancellationToken);
        if (eventConflict)
        {
            await tx.CommitAsync(cancellationToken);
            return Blocked("FINANCIAL_SCOPE_CONFLICT_LATCHED");
        }

        var coverageConflict = await db.FinancialHistoryCoverageConflicts.AsNoTracking().AnyAsync(x =>
            db.FinancialHistoryCoverages.Any(c => c.CoverageId == x.OriginalCoverageId &&
                c.AccountScope == request.AccountScope && c.Environment == request.Environment), cancellationToken);
        if (coverageConflict)
        {
            await tx.CommitAsync(cancellationToken);
            return Blocked("HISTORY_COVERAGE_CONFLICT_LATCHED");
        }

        var sourceNames = request.RequiredSources.Select(x => x.ToString()).ToArray();
        var events = await db.FinancialEvents.AsNoTracking().Where(x =>
                x.AccountScope == request.AccountScope && x.Environment == request.Environment &&
                x.DealId == request.DealId &&
                x.DealScope == request.DealScope && x.OccurredAtUtc >= request.HistoryStartUtc &&
                x.OccurredAtUtc <= request.HistoryEndUtc && sourceNames.Contains(x.Source))
            .ToListAsync(cancellationToken);
        events = events.OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Source, StringComparer.Ordinal)
            .ThenBy(x => x.EventIdentity, StringComparer.Ordinal).ToList();
        var coverage = await db.FinancialHistoryCoverages.AsNoTracking().Where(x =>
                x.AccountScope == request.AccountScope && x.Environment == request.Environment &&
                x.DealId == request.DealId &&
                x.DealScope == request.DealScope && x.IntervalStartUtc <= request.HistoryStartUtc &&
                x.IntervalEndUtc >= request.HistoryEndUtc && sourceNames.Contains(x.Source))
            .ToListAsync(cancellationToken);
        coverage = coverage.OrderBy(x => x.Source, StringComparer.Ordinal)
            .ThenByDescending(x => x.ObservedAtUtc).ThenBy(x => x.CoverageId).ToList();

        var chosenCoverage = new List<FinancialHistoryCoverageRow>();
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var source in request.RequiredSources)
        {
            var match = coverage.FirstOrDefault(x => x.Source == source.ToString());
            if (match is null) { reasons.Add("HISTORY_COVERAGE_MISSING"); continue; }
            chosenCoverage.Add(match);
            AddCoverageReasons(match, reasons);
            if (match.ContractVersion != request.SourceContractRevision)
                reasons.Add("HISTORY_SOURCE_REVISION_MISMATCH");
        }

        if (events.Count == 0 || request.RequiredSources.Any(source => events.All(x => x.Source != source.ToString())))
            reasons.Add("FINANCIAL_SOURCE_EVENT_MISSING");
        if (events.Any(x => !x.EvidenceComplete)) reasons.Add("FINANCIAL_EVIDENCE_INCOMPLETE");
        if (events.Any(x => x.Attribution != AttributionStatus.Resolved.ToString())) reasons.Add("ATTRIBUTION_UNRESOLVED");
        if (events.Any(x => x.CorrectionTreatment == FinancialCorrectionTreatment.Unresolved.ToString()))
            reasons.Add("CORRECTION_TREATMENT_UNRESOLVED");

        var domainLedger = new FinancialEventLedger();
        foreach (var row in events)
        {
            var status = domainLedger.Append(ToDomainEvent(row));
            if (status == LedgerAppendStatus.Conflict) reasons.Add("DOMAIN_EVENT_IDENTITY_CONFLICT");
        }
        if (chosenCoverage.Count == request.RequiredSources.Count && chosenCoverage.Count > 0)
        {
            // Full page/interval proof is verified above. HistoryProof is the published domain's bounded gate signal.
            // A source-contract-backed exhaustive response is normalized only after its complete durable proof passes.
            var representative = chosenCoverage.OrderByDescending(x => x.ObservedAtUtc).First();
            var finalPageCount = representative.FinalPageReturnedCount;
            var saturatedUnproven = representative.Saturated && !HasExhaustiveProof(representative);
            if (HasExhaustiveProof(representative) && finalPageCount >= representative.MaximumPageSize)
                finalPageCount = representative.MaximumPageSize - 1;
            var proof = new HistoryProof(true, saturatedUnproven, finalPageCount, representative.MaximumPageSize);
            if (domainLedger.Assess(request.AccountScope, request.DealId, request.Environment, proof, request.RequiredSources) == SettlementReadiness.Blocked)
                reasons.Add("DOMAIN_SETTLEMENT_GATE_BLOCKED");
        }
        if (reasons.Count > 0)
        {
            await tx.CommitAsync(cancellationToken);
            return new FinancialSettlementResult(FinancialSettlementDisposition.Blocked, null, null,
                new Dictionary<string, string>(), reasons.ToArray());
        }

        var contributions = BuildContributions(events);
        var totals = BuildTotals(contributions);
        var totalsJson = JsonSerializer.Serialize(totals);
        var eventDigest = FinancialCanonicalJson.Digest(string.Join("\n", events.Select(x => $"{x.Id:N}|{x.PayloadDigest}").Order(StringComparer.Ordinal)));
        var coverageDigest = FinancialCanonicalJson.Digest(string.Join("\n", chosenCoverage.Select(x => $"{x.CoverageId:N}|{x.CoverageKeyDigest}").Order(StringComparer.Ordinal)));
        var canonicalReceipt = CanonicalReceipt(request, requestDigest, eventDigest, coverageDigest, totals);
        var receiptDigest = FinancialCanonicalJson.Digest(canonicalReceipt);
        var receipt = new FinancialSettlementReceiptRow
        {
            Id = Guid.NewGuid(), SettlementIdentity = request.SettlementIdentity, Revision = request.Revision,
            AccountScope = request.AccountScope, DealId = request.DealId, Environment = request.Environment, DealScope = request.DealScope,
            HistoryStartUtc = request.HistoryStartUtc, HistoryEndUtc = request.HistoryEndUtc,
            SourceContractRevision = request.SourceContractRevision, RequestDigest = requestDigest,
            InputEventDigest = eventDigest, CoverageDigest = coverageDigest, TotalsJson = totalsJson,
            CanonicalReceiptJson = canonicalReceipt, ReceiptDigest = receiptDigest, CreatedAtUtc = request.RequestedAtUtc
        };
        db.FinancialSettlementReceipts.Add(receipt);
        foreach (var row in events)
        {
            var contribution = contributions[(row.Id, row.Dimension, row.Currency)];
            db.FinancialSettlementReceiptEvents.Add(new FinancialSettlementReceiptEventRow
            {
                ReceiptId = receipt.Id, FinancialEventId = row.Id,
                ContributionTreatment = contribution == ExactRational.Zero ? "ExcludedByAuthorizedReplacement" : row.CorrectionTreatment,
                ContributionNumerator = contribution.Numerator.ToString(CultureInfo.InvariantCulture),
                ContributionDenominator = contribution.Denominator.ToString(CultureInfo.InvariantCulture)
            });
        }
        foreach (var item in chosenCoverage)
            db.FinancialSettlementReceiptCoverages.Add(new FinancialSettlementReceiptCoverageRow { ReceiptId = receipt.Id, CoverageId = item.CoverageId });
        await db.SaveChangesAsync(cancellationToken);
        await _faults.AfterSettlementReceiptInsertedAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new FinancialSettlementResult(FinancialSettlementDisposition.Created, receipt.Id,
            receipt.ReceiptDigest, totals, []);
    }

    public async Task<FinancialSettlementReceipt?> ReadSettlementAsync(string settlementIdentity, int revision,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var row = await db.FinancialSettlementReceipts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.SettlementIdentity == settlementIdentity && x.Revision == revision, cancellationToken);
        if (row is null)
        {
            await tx.CommitAsync(cancellationToken);
            return null;
        }
        var integrityReasons = await ValidatePersistedSettlementAsync(db, row, null, null, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        if (integrityReasons.Count > 0)
            throw new FinancialLedgerContractException("SETTLEMENT_RECEIPT_INTEGRITY_INVALID",
                "Persisted settlement receipt or its linked evidence failed integrity verification.");
        return ToSettlementReceipt(row);
    }

    public async Task<FinancialSettlementReceipt?> ReadSettlementAsync(FinancialSettlementRequestV1 expectedRequest,
        CancellationToken cancellationToken = default)
    {
        ValidateSettlementRequest(expectedRequest);
        var requestDigest = FinancialCanonicalJson.Digest(CanonicalSettlementRequest(expectedRequest));
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var row = await db.FinancialSettlementReceipts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.SettlementIdentity == expectedRequest.SettlementIdentity && x.Revision == expectedRequest.Revision,
            cancellationToken);
        if (row is null)
        {
            await tx.CommitAsync(cancellationToken);
            return null;
        }
        var integrityReasons = await ValidatePersistedSettlementAsync(db, row, expectedRequest, requestDigest,
            cancellationToken);
        await tx.CommitAsync(cancellationToken);
        if (integrityReasons.Count > 0)
            throw new FinancialLedgerContractException("SETTLEMENT_RECEIPT_INTEGRITY_INVALID",
                "Persisted settlement receipt does not match the expected request and current scoped evidence.");
        return ToSettlementReceipt(row);
    }

    private static async Task<IReadOnlyList<string>> ValidatePersistedSettlementAsync(TradingDbContext db,
        FinancialSettlementReceiptRow receipt, FinancialSettlementRequestV1? expectedRequest,
        string? expectedRequestDigest, CancellationToken cancellationToken)
    {
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        if (expectedRequest is not null)
        {
            if (receipt.RequestDigest != expectedRequestDigest ||
                receipt.SettlementIdentity != expectedRequest.SettlementIdentity ||
                receipt.Revision != expectedRequest.Revision || receipt.AccountScope != expectedRequest.AccountScope ||
                receipt.DealId != expectedRequest.DealId || receipt.Environment != expectedRequest.Environment ||
                receipt.DealScope != expectedRequest.DealScope || receipt.HistoryStartUtc != expectedRequest.HistoryStartUtc ||
                receipt.HistoryEndUtc != expectedRequest.HistoryEndUtc ||
                receipt.SourceContractRevision != expectedRequest.SourceContractRevision ||
                receipt.CreatedAtUtc != expectedRequest.RequestedAtUtc)
                reasons.Add("SETTLEMENT_REQUEST_BINDING_MISMATCH");
        }

        var eventLinks = await db.FinancialSettlementReceiptEvents.AsNoTracking()
            .Where(x => x.ReceiptId == receipt.Id).ToListAsync(cancellationToken);
        var linkedEventIds = eventLinks.Select(x => x.FinancialEventId).ToArray();
        var linkedEvents = linkedEventIds.Length == 0
            ? []
            : await db.FinancialEvents.AsNoTracking().Where(x => linkedEventIds.Contains(x.Id)).ToListAsync(cancellationToken);
        if (linkedEvents.Count != eventLinks.Count || linkedEvents.Count == 0)
            reasons.Add("SETTLEMENT_EVENT_LINKS_INVALID");

        foreach (var item in linkedEvents)
        {
            if (item.AccountScope != receipt.AccountScope || item.DealId != receipt.DealId ||
                item.Environment != receipt.Environment || item.DealScope != receipt.DealScope ||
                item.OccurredAtUtc < receipt.HistoryStartUtc || item.OccurredAtUtc > receipt.HistoryEndUtc)
                reasons.Add("SETTLEMENT_EVIDENCE_SCOPE_INVALID");
            try
            {
                if (FinancialCanonicalJson.Canonicalize(item.CanonicalPayloadJson) != item.CanonicalPayloadJson ||
                    FinancialCanonicalJson.Digest(item.CanonicalPayloadJson) != item.PayloadDigest)
                    reasons.Add("SETTLEMENT_EVENT_PAYLOAD_DIGEST_INVALID");
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                reasons.Add("SETTLEMENT_EVENT_PAYLOAD_DIGEST_INVALID");
            }
        }

        var eventDigest = FinancialCanonicalJson.Digest(string.Join("\n", linkedEvents
            .Select(x => $"{x.Id:N}|{x.PayloadDigest}").Order(StringComparer.Ordinal)));
        if (eventDigest != receipt.InputEventDigest)
            reasons.Add("SETTLEMENT_INPUT_EVENT_DIGEST_INVALID");

        var coverageLinks = await db.FinancialSettlementReceiptCoverages.AsNoTracking()
            .Where(x => x.ReceiptId == receipt.Id).ToListAsync(cancellationToken);
        var linkedCoverageIds = coverageLinks.Select(x => x.CoverageId).ToArray();
        var linkedCoverage = linkedCoverageIds.Length == 0
            ? []
            : await db.FinancialHistoryCoverages.AsNoTracking().Where(x => linkedCoverageIds.Contains(x.CoverageId))
                .ToListAsync(cancellationToken);
        if (linkedCoverage.Count != coverageLinks.Count || linkedCoverage.Count == 0)
            reasons.Add("SETTLEMENT_COVERAGE_LINKS_INVALID");

        foreach (var item in linkedCoverage)
        {
            if (item.AccountScope != receipt.AccountScope || item.DealId != receipt.DealId ||
                item.Environment != receipt.Environment || item.DealScope != receipt.DealScope ||
                item.IntervalStartUtc > receipt.HistoryStartUtc || item.IntervalEndUtc < receipt.HistoryEndUtc ||
                item.ContractVersion != receipt.SourceContractRevision)
                reasons.Add("SETTLEMENT_EVIDENCE_SCOPE_INVALID");
            try
            {
                var canonical = CanonicalCoverage(ToCoverageEvidence(item));
                if (canonical != item.CanonicalEvidenceJson || FinancialCanonicalJson.Digest(canonical) != item.CoverageKeyDigest)
                    reasons.Add("SETTLEMENT_COVERAGE_DIGEST_INVALID");
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException)
            {
                reasons.Add("SETTLEMENT_COVERAGE_DIGEST_INVALID");
            }
        }

        var coverageDigest = FinancialCanonicalJson.Digest(string.Join("\n", linkedCoverage
            .Select(x => $"{x.CoverageId:N}|{x.CoverageKeyDigest}").Order(StringComparer.Ordinal)));
        if (coverageDigest != receipt.CoverageDigest)
            reasons.Add("SETTLEMENT_COVERAGE_DIGEST_INVALID");
        if (linkedCoverage.GroupBy(x => x.Source, StringComparer.Ordinal).Any(x => x.Count() != 1))
            reasons.Add("SETTLEMENT_COVERAGE_LINKS_INVALID");

        Dictionary<string, string> storedTotals;
        Dictionary<(Guid Id, string Dimension, string Currency), ExactRational> contributions;
        Dictionary<string, string> expectedTotals;
        try
        {
            storedTotals = DeserializeTotals(receipt.TotalsJson).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            contributions = BuildContributions(linkedEvents);
            expectedTotals = BuildTotals(contributions);
            if (!DictionaryEqual(storedTotals, expectedTotals) ||
                JsonSerializer.Serialize(storedTotals.OrderBy(x => x.Key, StringComparer.Ordinal)
                    .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal)) != receipt.TotalsJson)
                reasons.Add("SETTLEMENT_TOTALS_INVALID");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or DivideByZeroException or ArgumentException or OverflowException)
        {
            storedTotals = new Dictionary<string, string>(StringComparer.Ordinal);
            contributions = new Dictionary<(Guid Id, string Dimension, string Currency), ExactRational>();
            reasons.Add("SETTLEMENT_TOTALS_INVALID");
        }

        if (contributions.Count == linkedEvents.Count)
        {
            foreach (var link in eventLinks)
            {
                var item = linkedEvents.SingleOrDefault(x => x.Id == link.FinancialEventId);
                if (item is null || !contributions.TryGetValue((link.FinancialEventId, item.Dimension, item.Currency), out var contribution))
                {
                    reasons.Add("SETTLEMENT_EVENT_CONTRIBUTION_INVALID");
                    continue;
                }
                var expectedTreatment = contribution == ExactRational.Zero
                    ? "ExcludedByAuthorizedReplacement"
                    : item.CorrectionTreatment;
                if (link.ContributionTreatment != expectedTreatment ||
                    link.ContributionNumerator != contribution.Numerator.ToString(CultureInfo.InvariantCulture) ||
                    link.ContributionDenominator != contribution.Denominator.ToString(CultureInfo.InvariantCulture))
                    reasons.Add("SETTLEMENT_EVENT_CONTRIBUTION_INVALID");
            }
        }

        var canonicalReceipt = CanonicalReceipt(receipt.SettlementIdentity, receipt.Revision, receipt.AccountScope,
            receipt.DealId, receipt.Environment, receipt.DealScope, receipt.HistoryStartUtc, receipt.HistoryEndUtc,
            receipt.SourceContractRevision, receipt.RequestDigest, receipt.InputEventDigest, receipt.CoverageDigest,
            SafeDeserializeTotals(receipt.TotalsJson));
        if (!IsSha256(receipt.RequestDigest) || !IsSha256(receipt.InputEventDigest) || !IsSha256(receipt.CoverageDigest) ||
            canonicalReceipt != receipt.CanonicalReceiptJson ||
            FinancialCanonicalJson.Digest(canonicalReceipt) != receipt.ReceiptDigest)
            reasons.Add("SETTLEMENT_RECEIPT_INTEGRITY_INVALID");

        if (expectedRequest is not null)
        {
            var sourceNames = expectedRequest.RequiredSources.Select(x => x.ToString()).ToArray();
            var currentEvents = await db.FinancialEvents.AsNoTracking().Where(x =>
                    x.AccountScope == expectedRequest.AccountScope && x.Environment == expectedRequest.Environment &&
                    x.DealId == expectedRequest.DealId && x.DealScope == expectedRequest.DealScope &&
                    x.OccurredAtUtc >= expectedRequest.HistoryStartUtc && x.OccurredAtUtc <= expectedRequest.HistoryEndUtc &&
                    sourceNames.Contains(x.Source))
                .Select(x => x.Id).ToListAsync(cancellationToken);
            if (!currentEvents.Order().SequenceEqual(linkedEventIds.Order()))
                reasons.Add("SETTLEMENT_INPUT_EVENT_SET_CHANGED");

            var currentCoverage = await db.FinancialHistoryCoverages.AsNoTracking().Where(x =>
                    x.AccountScope == expectedRequest.AccountScope && x.Environment == expectedRequest.Environment &&
                    x.DealId == expectedRequest.DealId && x.DealScope == expectedRequest.DealScope &&
                    x.IntervalStartUtc <= expectedRequest.HistoryStartUtc && x.IntervalEndUtc >= expectedRequest.HistoryEndUtc &&
                    sourceNames.Contains(x.Source))
                .ToListAsync(cancellationToken);
            currentCoverage = currentCoverage.OrderBy(x => x.Source, StringComparer.Ordinal)
                .ThenByDescending(x => x.ObservedAtUtc).ThenBy(x => x.CoverageId).ToList();
            var chosenCoverageIds = new List<Guid>();
            foreach (var source in expectedRequest.RequiredSources)
            {
                var match = currentCoverage.FirstOrDefault(x => x.Source == source.ToString());
                if (match is not null) chosenCoverageIds.Add(match.CoverageId);
            }
            if (chosenCoverageIds.Count != expectedRequest.RequiredSources.Count ||
                !chosenCoverageIds.Order().SequenceEqual(linkedCoverageIds.Order()))
                reasons.Add("SETTLEMENT_INPUT_COVERAGE_SET_CHANGED");

            if (await db.FinancialEventConflicts.AsNoTracking().AnyAsync(x =>
                    x.AccountScope == expectedRequest.AccountScope && x.Environment == expectedRequest.Environment,
                    cancellationToken))
                reasons.Add("FINANCIAL_SCOPE_CONFLICT_LATCHED");
            if (await db.FinancialHistoryCoverageConflicts.AsNoTracking().AnyAsync(x =>
                    db.FinancialHistoryCoverages.Any(c => c.CoverageId == x.OriginalCoverageId &&
                        c.AccountScope == expectedRequest.AccountScope && c.Environment == expectedRequest.Environment),
                    cancellationToken))
                reasons.Add("HISTORY_COVERAGE_CONFLICT_LATCHED");
        }

        return reasons.ToArray();
    }

    private static FinancialSettlementReceipt ToSettlementReceipt(FinancialSettlementReceiptRow row) =>
        new(row.SettlementIdentity, row.Revision, row.ReceiptDigest, row.InputEventDigest, row.CoverageDigest,
            DeserializeTotals(row.TotalsJson), row.CreatedAtUtc);

    private static FinancialHistoryCoverageV1 ToCoverageEvidence(FinancialHistoryCoverageRow row) =>
        new(row.CoverageId, Enum.Parse<FinancialEventSource>(row.Source), row.SourceSystemId, row.AccountScope,
            row.DealId, row.Environment, row.DealScope, row.IntervalStartUtc, row.IntervalEndUtc, row.SourceRevision,
            row.ResponseDigest, row.PageCount, row.TotalReturnedCount, row.FinalPageReturnedCount, row.MaximumPageSize,
            row.Saturated, row.PaginationAmbiguous, row.ExhaustiveRetrievalVerified, row.ExhaustionContractReference,
            row.SequenceAuthorityDefined, row.FirstSequence, row.LastSequence, row.SequenceGapCount, row.RecordsComplete,
            row.ObservedAtUtc, row.ContractVersion);

    private static Dictionary<string, string> SafeDeserializeTotals(string json)
    {
        try { return DeserializeTotals(json).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal); }
        catch (JsonException) { return new Dictionary<string, string>(StringComparer.Ordinal); }
    }

    private static bool DictionaryEqual(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right) =>
        left.Count == right.Count && left.All(x => right.TryGetValue(x.Key, out var value) && value == x.Value);

    private static async Task<FinancialEventRow?> FindCorrectionParentAsync(TradingDbContext db,
        FinancialEventEvidenceV1 input, CancellationToken cancellationToken)
    {
        var item = input.Event;
        if (item.CorrectionOf is null)
        {
            if (input.CorrectionTreatment != FinancialCorrectionTreatment.None || input.CorrectionAuthorizationReference is not null)
                throw new FinancialLedgerContractException("CORRECTION_METADATA_WITHOUT_PARENT", "Correction treatment requires an exact correction parent.");
            return null;
        }
        if (input.CorrectionTreatment == FinancialCorrectionTreatment.None)
            throw new FinancialLedgerContractException("CORRECTION_TREATMENT_REQUIRED", "A correction requires an explicit treatment or an unresolved hold.");
        if (input.CorrectionTreatment is FinancialCorrectionTreatment.AdditiveAdjustment or FinancialCorrectionTreatment.ReplaceParent &&
            string.IsNullOrWhiteSpace(input.CorrectionAuthorizationReference))
            throw new FinancialLedgerContractException("CORRECTION_AUTHORIZATION_REQUIRED", "A contribution-changing correction needs an authorization reference.");
        var parent = await db.FinancialEvents.SingleOrDefaultAsync(x =>
            x.AccountScope == item.AccountScope && x.Environment == item.Environment &&
            x.DealId == item.DealId && x.Source == item.Source.ToString() &&
            x.EventIdentity == item.CorrectionOf, cancellationToken);
        if (parent is null || parent.Category != item.Category.ToString() || parent.Dimension != item.Dimension.ToString() ||
            parent.Currency != item.Currency || parent.DealId != item.DealId || parent.Source != item.Source.ToString() ||
            parent.AccountScope != item.AccountScope || parent.Environment != item.Environment ||
            parent.DealScope != input.DealScope)
            throw new FinancialLedgerContractException("CORRECTION_PARENT_INVALID", "Correction parent must match exact account, environment, source, DealId, category, dimension, currency, and adapter deal scope.");
        if (parent.CorrectionTreatment == FinancialCorrectionTreatment.Unresolved.ToString())
            throw new FinancialLedgerContractException("CORRECTION_PARENT_UNRESOLVED", "An unresolved correction cannot be a new correction parent.");
        return parent;
    }

    private static async Task<FinancialEventAppendResult> RecordConflictAsync(TradingDbContext db,
        FinancialEventRow original, FinancialEventEvidenceV1 input, string code, CancellationToken cancellationToken)
    {
        db.FinancialEventConflicts.Add(ToConflictRow(original.Id, input, code));
        await Task.CompletedTask;
        return new FinancialEventAppendResult(FinancialEventAppendDisposition.Conflict, original.Id, code);
    }

    private static FinancialEventConflictRow ToConflictRow(Guid? originalId,
        FinancialEventEvidenceV1 input, string code) => new()
    {
        Id = Guid.NewGuid(), OriginalEventId = originalId,
        AccountScope = input.Event.AccountScope, Environment = input.Event.Environment,
        Source = input.Event.Source.ToString(), EventIdentity = input.Event.EventIdentity,
        AttemptedPayloadDigest = input.Event.PayloadDigest.ToLowerInvariant(),
        AttemptedCanonicalPayloadJson = input.Event.CanonicalPayload,
        AttemptedEventJson = CanonicalAttemptedEvent(input),
        ConflictCode = code, ObservedAtUtc = DateTimeOffset.UtcNow
    };

    private static string CanonicalAttemptedEvent(FinancialEventEvidenceV1 input)
    {
        var item = input.Event;
        var evidence = new SortedDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["accountScope"] = item.AccountScope,
            ["amountDenominator"] = item.Amount.Denominator.ToString(CultureInfo.InvariantCulture),
            ["amountNumerator"] = item.Amount.Numerator.ToString(CultureInfo.InvariantCulture),
            ["attribution"] = item.Attribution.ToString(),
            ["canonicalPayload"] = item.CanonicalPayload,
            ["category"] = item.Category.ToString(),
            ["contractVersion"] = item.ContractVersion,
            ["correctionAuthorizationReference"] = input.CorrectionAuthorizationReference ?? string.Empty,
            ["correctionOf"] = item.CorrectionOf ?? string.Empty,
            ["correctionTreatment"] = input.CorrectionTreatment.ToString(),
            ["currency"] = item.Currency,
            ["dealId"] = item.DealId.ToString("N").ToLowerInvariant(),
            ["dealRevision"] = input.DealRevision?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["dealScope"] = input.DealScope ?? string.Empty,
            ["dimension"] = item.Dimension.ToString(),
            ["environment"] = item.Environment,
            ["eventIdentity"] = item.EventIdentity,
            ["evidenceComplete"] = input.EvidenceComplete ? "true" : "false",
            ["evidenceReferences"] = CanonicalEvidenceReferences(input.EvidenceReferences),
            ["nativeSourceId"] = input.NativeSourceId,
            ["occurredAtUtc"] = item.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["payloadDigest"] = item.PayloadDigest.ToLowerInvariant(),
            ["source"] = item.Source.ToString(),
            ["sourceObservedAtUtc"] = item.SourceObservedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["sourceObservationId"] = item.SourceObservationId,
            ["sourceRevision"] = item.SourceRevision,
            ["sourceSystemId"] = input.SourceSystemId,
            ["snapshotVersion"] = "B06.AttemptedFinancialEvent.v1"
        });
        return FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(evidence));
    }

    public static bool EventEquivalent(FinancialEventRow row, FinancialEventEvidenceV1 input)
    {
        var item = input.Event;
        return row.SourceSystemId == input.SourceSystemId && row.NativeSourceId == input.NativeSourceId &&
            row.DealId == item.DealId && row.Category == item.Category.ToString() &&
            row.SourceRevision == item.SourceRevision && row.SourceObservationId == item.SourceObservationId &&
            row.SourceObservedAtUtc == item.SourceObservedAtUtc &&
            row.DealScope == input.DealScope && row.DealRevision == input.DealRevision &&
            row.Dimension == item.Dimension.ToString() && row.AmountNumerator == item.Amount.Numerator.ToString(CultureInfo.InvariantCulture) &&
            row.AmountDenominator == item.Amount.Denominator.ToString(CultureInfo.InvariantCulture) && row.Currency == item.Currency &&
            row.OccurredAtUtc == item.OccurredAtUtc && row.CorrectionOf == item.CorrectionOf &&
            row.CorrectionTreatment == input.CorrectionTreatment.ToString() &&
            row.CorrectionAuthorizationReference == input.CorrectionAuthorizationReference &&
            row.Attribution == item.Attribution.ToString() && row.ContractVersion == item.ContractVersion &&
            row.PayloadDigest == item.PayloadDigest.ToLowerInvariant() && row.CanonicalPayloadJson == item.CanonicalPayload &&
            row.EvidenceComplete == input.EvidenceComplete && row.EvidenceReferencesJson == CanonicalEvidenceReferences(input.EvidenceReferences);
    }

    private static FinancialEventRow ToRow(FinancialEventEvidenceV1 input, Guid? parentId) => new()
    {
        Id = Guid.NewGuid(), Source = input.Event.Source.ToString(), SourceSystemId = input.SourceSystemId,
        NativeSourceId = input.NativeSourceId, AccountScope = input.Event.AccountScope, Environment = input.Event.Environment,
        DealId = input.Event.DealId, Category = input.Event.Category.ToString(),
        SourceRevision = input.Event.SourceRevision, SourceObservationId = input.Event.SourceObservationId,
        SourceObservedAtUtc = input.Event.SourceObservedAtUtc,
        DealScope = input.DealScope, DealRevision = input.DealRevision, EventIdentity = input.Event.EventIdentity,
        Dimension = input.Event.Dimension.ToString(), AmountNumerator = input.Event.Amount.Numerator.ToString(CultureInfo.InvariantCulture),
        AmountDenominator = input.Event.Amount.Denominator.ToString(CultureInfo.InvariantCulture), Currency = input.Event.Currency,
        OccurredAtUtc = input.Event.OccurredAtUtc, CorrectionOf = input.Event.CorrectionOf,
        CorrectionParentId = parentId, CorrectionTreatment = input.CorrectionTreatment.ToString(),
        CorrectionAuthorizationReference = input.CorrectionAuthorizationReference, Attribution = input.Event.Attribution.ToString(),
        ContractVersion = input.Event.ContractVersion, PayloadDigest = input.Event.PayloadDigest.ToLowerInvariant(),
        CanonicalPayloadJson = input.Event.CanonicalPayload, EvidenceReferencesJson = CanonicalEvidenceReferences(input.EvidenceReferences),
        EvidenceComplete = input.EvidenceComplete, RecordedAtUtc = DateTimeOffset.UtcNow
    };

    private static FinancialHistoryCoverageRow ToCoverageRow(FinancialHistoryCoverageV1 input, string canonical, string digest) => new()
    {
        CoverageId = input.CoverageId, CoverageKeyDigest = digest, Source = input.Source.ToString(),
        SourceSystemId = input.SourceSystemId, AccountScope = input.AccountScope, Environment = input.Environment,
        DealId = input.DealId, DealScope = input.DealScope, IntervalStartUtc = input.IntervalStartUtc, IntervalEndUtc = input.IntervalEndUtc,
        SourceRevision = input.SourceRevision, ResponseDigest = input.ResponseDigest.ToLowerInvariant(),
        PageCount = input.PageCount, TotalReturnedCount = input.TotalReturnedCount, FinalPageReturnedCount = input.FinalPageReturnedCount,
        MaximumPageSize = input.MaximumPageSize, Saturated = input.Saturated, PaginationAmbiguous = input.PaginationAmbiguous,
        ExhaustiveRetrievalVerified = input.ExhaustiveRetrievalVerified, ExhaustionContractReference = input.ExhaustionContractReference,
        SequenceAuthorityDefined = input.SequenceAuthorityDefined, FirstSequence = input.FirstSequence, LastSequence = input.LastSequence,
        SequenceGapCount = input.SequenceGapCount, RecordsComplete = input.RecordsComplete,
        ObservedAtUtc = input.ObservedAtUtc, ContractVersion = input.ContractVersion,
        CanonicalEvidenceJson = canonical, RecordedAtUtc = DateTimeOffset.UtcNow
    };

    private static FinancialEvent ToDomainEvent(FinancialEventRow row) => new(
        Enum.Parse<FinancialEventSource>(row.Source), row.AccountScope, row.DealId, row.Environment,
        Enum.Parse<FinancialEventCategory>(row.Category), row.EventIdentity, row.SourceRevision, row.SourceObservationId,
        row.CanonicalPayloadJson, row.PayloadDigest, Enum.Parse<FinancialDimension>(row.Dimension),
        ExactRational.FromInteger(BigInteger.Parse(row.AmountNumerator, CultureInfo.InvariantCulture)) /
        ExactRational.FromInteger(BigInteger.Parse(row.AmountDenominator, CultureInfo.InvariantCulture)),
        row.Currency, row.SourceObservedAtUtc, row.OccurredAtUtc, row.CorrectionOf,
        Enum.Parse<AttributionStatus>(row.Attribution), row.ContractVersion);

    private static Dictionary<(Guid Id, string Dimension, string Currency), ExactRational> BuildContributions(
        IReadOnlyList<FinancialEventRow> events)
    {
        var excludedParents = events.Where(x => x.CorrectionTreatment == FinancialCorrectionTreatment.ReplaceParent.ToString() && x.CorrectionParentId.HasValue)
            .Select(x => x.CorrectionParentId!.Value).ToHashSet();
        var result = new Dictionary<(Guid, string, string), ExactRational>();
        foreach (var row in events)
        {
            var amount = excludedParents.Contains(row.Id) ? ExactRational.Zero :
                ExactRational.FromInteger(BigInteger.Parse(row.AmountNumerator, CultureInfo.InvariantCulture)) /
                ExactRational.FromInteger(BigInteger.Parse(row.AmountDenominator, CultureInfo.InvariantCulture));
            result[(row.Id, row.Dimension, row.Currency)] = amount;
        }
        return result;
    }

    private static void ValidateEventInput(FinancialEventEvidenceV1? input)
    {
        if (input?.Event is null || !Enum.IsDefined(input.Event.Source) || !Enum.IsDefined(input.Event.Dimension) ||
            !Enum.IsDefined(input.Event.Category) || !Enum.IsDefined(input.Event.Attribution) || !Enum.IsDefined(input.CorrectionTreatment) ||
            string.IsNullOrWhiteSpace(input.Event.AccountScope) || string.IsNullOrWhiteSpace(input.Event.Environment) ||
            input.Event.DealId == Guid.Empty ||
            string.IsNullOrWhiteSpace(input.Event.EventIdentity) || string.IsNullOrWhiteSpace(input.Event.Currency) ||
            string.IsNullOrWhiteSpace(input.Event.SourceRevision) || string.IsNullOrWhiteSpace(input.Event.SourceObservationId) ||
            string.IsNullOrWhiteSpace(input.Event.ContractVersion) || input.Event.SourceObservedAtUtc.Offset != TimeSpan.Zero ||
            input.Event.OccurredAtUtc.Offset != TimeSpan.Zero ||
            !IsSha256(input.Event.PayloadDigest) || string.IsNullOrWhiteSpace(input.SourceSystemId) ||
            string.IsNullOrWhiteSpace(input.NativeSourceId) || input.DealRevision is <= 0 ||
            input.EvidenceReferences is null || input.EvidenceReferences.Any(string.IsNullOrWhiteSpace) ||
            input.EvidenceReferences.Distinct(StringComparer.Ordinal).Count() != input.EvidenceReferences.Count)
            throw new FinancialLedgerContractException("FINANCIAL_EVENT_INPUT_INVALID", "Event identity, scope, UTC time, source evidence, and exact contract values are required.");
        string canonical;
        try { canonical = FinancialCanonicalJson.Canonicalize(input.Event.CanonicalPayload); }
        catch (Exception ex) when (ex is JsonException or ArgumentNullException)
        { throw new FinancialLedgerContractException("FINANCIAL_EVENT_PAYLOAD_INVALID", "Canonical financial evidence payload must be valid JSON."); }
        if (canonical != input.Event.CanonicalPayload || FinancialContractDigests.Digest(input.Event.CanonicalPayload) != input.Event.PayloadDigest)
            throw new FinancialLedgerContractException("FINANCIAL_EVENT_DIGEST_MISMATCH", "Canonical payload digest must exactly match the domain event digest.");
        _ = new FinancialEventLedger().Append(input.Event);
        if (input.Event.CorrectionOf is null && input.CorrectionTreatment != FinancialCorrectionTreatment.None)
            throw new FinancialLedgerContractException("CORRECTION_METADATA_WITHOUT_PARENT", "Correction treatment requires a parent event.");
    }

    private static void ValidateCoverageInput(FinancialHistoryCoverageV1? input)
    {
        if (input is null || input.CoverageId == Guid.Empty || input.DealId == Guid.Empty || !Enum.IsDefined(input.Source) ||
            string.IsNullOrWhiteSpace(input.SourceSystemId) || string.IsNullOrWhiteSpace(input.AccountScope) ||
            string.IsNullOrWhiteSpace(input.Environment) || string.IsNullOrWhiteSpace(input.SourceRevision) ||
            string.IsNullOrWhiteSpace(input.ContractVersion) || !IsSha256(input.ResponseDigest) ||
            input.IntervalStartUtc.Offset != TimeSpan.Zero || input.IntervalEndUtc.Offset != TimeSpan.Zero ||
            input.IntervalStartUtc >= input.IntervalEndUtc || input.ObservedAtUtc.Offset != TimeSpan.Zero ||
            input.ObservedAtUtc < input.IntervalEndUtc || input.PageCount <= 0 || input.TotalReturnedCount < 0 ||
            input.FinalPageReturnedCount < 0 || input.MaximumPageSize <= 0 ||
            input.FinalPageReturnedCount > input.MaximumPageSize || input.SequenceGapCount < 0 ||
            (input.ExhaustiveRetrievalVerified && string.IsNullOrWhiteSpace(input.ExhaustionContractReference)) ||
            (input.SequenceAuthorityDefined && (!input.FirstSequence.HasValue || !input.LastSequence.HasValue ||
                input.FirstSequence > input.LastSequence)) ||
            (!input.SequenceAuthorityDefined && (input.FirstSequence.HasValue || input.LastSequence.HasValue)))
            throw new FinancialLedgerContractException("HISTORY_COVERAGE_INPUT_INVALID", "History coverage evidence is malformed or incomplete.");
    }

    private static void ValidateSettlementRequest(FinancialSettlementRequestV1? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SettlementIdentity) || request.Revision <= 0 || request.DealId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.AccountScope) || string.IsNullOrWhiteSpace(request.Environment) ||
            string.IsNullOrWhiteSpace(request.SourceContractRevision) || request.HistoryStartUtc.Offset != TimeSpan.Zero ||
            request.HistoryEndUtc.Offset != TimeSpan.Zero || request.HistoryStartUtc >= request.HistoryEndUtc ||
            request.RequestedAtUtc.Offset != TimeSpan.Zero || request.RequestedAtUtc < request.HistoryEndUtc ||
            request.RequiredSources is null || request.RequiredSources.Count == 0 ||
            request.RequiredSources.Any(x => !Enum.IsDefined(x)) ||
            request.RequiredSources.Distinct().Count() != request.RequiredSources.Count)
            throw new FinancialLedgerContractException("SETTLEMENT_REQUEST_INVALID", "Settlement scope, UTC interval, revision, or required source list is invalid.");
    }

    private static void AddCoverageReasons(FinancialHistoryCoverageRow row, ISet<string> reasons)
    {
        if (!row.RecordsComplete || row.PaginationAmbiguous || row.SequenceGapCount > 0 || row.PageCount <= 0)
            reasons.Add("HISTORY_INCOMPLETE");
        if (row.Saturated && !HasExhaustiveProof(row) ||
            row.FinalPageReturnedCount >= row.MaximumPageSize && !HasExhaustiveProof(row))
            reasons.Add("HISTORY_SATURATED");
        if (row.SequenceAuthorityDefined && (!row.FirstSequence.HasValue || !row.LastSequence.HasValue || row.SequenceGapCount != 0))
            reasons.Add("HISTORY_SEQUENCE_GAP");
    }

    private static bool HasExhaustiveProof(FinancialHistoryCoverageRow row) =>
        row.ExhaustiveRetrievalVerified && !string.IsNullOrWhiteSpace(row.ExhaustionContractReference);

    private static string CanonicalCoverage(FinancialHistoryCoverageV1 x) =>
        $"{x.CoverageId:N}|{x.Source}|{x.SourceSystemId}|{x.AccountScope}|{x.DealId:N}|{x.Environment}|{x.DealScope ?? "-"}|" +
        $"{x.IntervalStartUtc:O}|{x.IntervalEndUtc:O}|{x.SourceRevision}|{x.ResponseDigest.ToLowerInvariant()}|{x.PageCount}|" +
        $"{x.TotalReturnedCount}|{x.FinalPageReturnedCount}|{x.MaximumPageSize}|{x.Saturated}|{x.PaginationAmbiguous}|" +
        $"{x.ExhaustiveRetrievalVerified}|{x.ExhaustionContractReference ?? "-"}|{x.SequenceAuthorityDefined}|" +
        $"{x.FirstSequence?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{x.LastSequence?.ToString(CultureInfo.InvariantCulture) ?? "-"}|" +
        $"{x.SequenceGapCount}|{x.RecordsComplete}|{x.ObservedAtUtc:O}|{x.ContractVersion}";

    private static string CanonicalEvidenceReferences(IReadOnlyList<string> values) =>
        FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(values.Order(StringComparer.Ordinal).ToArray()));

    private static string CanonicalSettlementRequest(FinancialSettlementRequestV1 x) =>
        $"{x.SettlementIdentity}|{x.Revision}|{x.AccountScope}|{x.DealId:N}|{x.Environment}|{x.DealScope ?? "-"}|" +
        $"{x.HistoryStartUtc:O}|{x.HistoryEndUtc:O}|{string.Join(",", x.RequiredSources.Order())}|" +
        $"{x.SourceContractRevision}|{x.RequestedAtUtc:O}";

    private static string CanonicalReceipt(FinancialSettlementRequestV1 request, string requestDigest,
        string eventDigest, string coverageDigest, IReadOnlyDictionary<string, string> totals) =>
        CanonicalReceipt(request.SettlementIdentity, request.Revision, request.AccountScope, request.DealId,
            request.Environment, request.DealScope, request.HistoryStartUtc, request.HistoryEndUtc,
            request.SourceContractRevision, requestDigest, eventDigest, coverageDigest, totals);

    private static string CanonicalReceipt(string settlementIdentity, int revision, string accountScope, Guid dealId,
        string environment, string? dealScope, DateTimeOffset historyStartUtc, DateTimeOffset historyEndUtc,
        string sourceContractRevision, string requestDigest, string eventDigest, string coverageDigest,
        IReadOnlyDictionary<string, string> totals) =>
        FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(new SortedDictionary<string, string>(new Dictionary<string, string>
        {
            ["settlementIdentity"] = settlementIdentity,
            ["revision"] = revision.ToString(CultureInfo.InvariantCulture),
            ["accountScope"] = accountScope,
            ["dealId"] = dealId.ToString("N"),
            ["environment"] = environment,
            ["dealScope"] = dealScope ?? "",
            ["historyStartUtc"] = historyStartUtc.ToString("O", CultureInfo.InvariantCulture),
            ["historyEndUtc"] = historyEndUtc.ToString("O", CultureInfo.InvariantCulture),
            ["sourceContractRevision"] = sourceContractRevision,
            ["requestDigest"] = requestDigest,
            ["inputEventDigest"] = eventDigest,
            ["coverageDigest"] = coverageDigest,
            ["totals"] = JsonSerializer.Serialize(totals.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value))
        }, StringComparer.Ordinal)));

    private static Dictionary<string, string> BuildTotals(
        Dictionary<(Guid Id, string Dimension, string Currency), ExactRational> contributions) =>
        contributions.Where(x => x.Value != ExactRational.Zero)
            .GroupBy(x => $"{x.Key.Dimension}|{x.Key.Currency}", StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key,
                x => FormatRational(x.Aggregate(ExactRational.Zero, (sum, item) => sum + item.Value)),
                StringComparer.Ordinal);

    private static Dictionary<(Guid Id, string Dimension, string Currency), ExactRational> BuildContributions(
        List<FinancialEventRow> events) => BuildContributions((IReadOnlyList<FinancialEventRow>)events);

    private static string FormatRational(ExactRational x) =>
        $"{x.Numerator.ToString(CultureInfo.InvariantCulture)}/{x.Denominator.ToString(CultureInfo.InvariantCulture)}";

    private static IReadOnlyDictionary<string, string> DeserializeTotals(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();

    private static FinancialSettlementResult Blocked(string reason) => new(
        FinancialSettlementDisposition.Blocked, null, null, new Dictionary<string, string>(), [reason]);

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsRetryableSqlite(Exception exception)
    {
        var sqlite = exception switch
        {
            SqliteException e => e,
            DbUpdateException { InnerException: SqliteException e } => e,
            _ => null
        };
        return sqlite?.SqliteErrorCode is 5 or 6 or 19;
    }

    private sealed class NoOpFaultInjector : IB06PersistenceFaultInjector
    {
        public static NoOpFaultInjector Instance { get; } = new();
        public ValueTask AfterFinancialEventInsertedAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AfterSettlementReceiptInsertedAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
