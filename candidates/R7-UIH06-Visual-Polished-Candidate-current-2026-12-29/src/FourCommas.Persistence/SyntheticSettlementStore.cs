using System.Data;
using System.Globalization;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence;

public sealed record SyntheticSettlementRequest(string SettlementIdentity, int Revision,
    string? ParentReceiptDigest, SyntheticSettlementManifest Manifest,
    IReadOnlyList<SyntheticSettlementEvidence> Evidence, IReadOnlyList<Guid> CoverageIds,
    DateTimeOffset RequestedAtUtc,
    IReadOnlyList<SyntheticSettlementCorrectionAuthorization>? Authorizations = null);

public interface ISyntheticCorrectionAuthority
{
    // A trusted local fixture authority must independently authorize the exact replacement and parent.
    bool Authorizes(SyntheticSettlementScope scope, string parentReceiptDigest,
        SyntheticSettlementCorrectionAuthorization authorization);
}

public interface ISyntheticSettlementStore
{
    Task<FinancialSettlementResult> CreateSyntheticSettlementAsync(SyntheticSettlementRequest request,
        CancellationToken cancellationToken = default);
    Task<FinancialSettlementReceipt?> ReadSyntheticSettlementAsync(string identity, int revision,
        CancellationToken cancellationToken = default);
}

public sealed partial class FinancialEventStore : ISyntheticSettlementStore
{
    private const string SyntheticContract = "4COMMAS.SyntheticSettlement.v1";

    // This path records local synthetic calculations only. It never mutates orders, reservations or positions.
    public async Task<FinancialSettlementResult> CreateSyntheticSettlementAsync(SyntheticSettlementRequest request,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await CreateSyntheticSettlementCoreAsync(request, cancellationToken); }
            catch (Exception ex) when (attempt < 5 && IsRetryableSqlite(ex))
            { await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken); }
        }
    }

    private async Task<FinancialSettlementResult> CreateSyntheticSettlementCoreAsync(SyntheticSettlementRequest request,
        CancellationToken cancellationToken)
    {
        static FinancialSettlementResult Block(string reason) =>
            new(FinancialSettlementDisposition.Blocked, null, null, new Dictionary<string, string>(), [reason]);
        if (request is null || request.Manifest is null || request.Manifest.Scope is null ||
            request.Evidence is null || request.CoverageIds is null || request.Revision < 1 ||
            string.IsNullOrWhiteSpace(request.SettlementIdentity) ||
            !request.SettlementIdentity.StartsWith("synthetic-v1:", StringComparison.Ordinal) ||
            request.RequestedAtUtc.Offset != TimeSpan.Zero ||
            request.CoverageIds.Count == 0 || request.CoverageIds.Distinct().Count() != request.CoverageIds.Count)
            return Block("SYNTHETIC_REQUEST_INVALID");

        SyntheticSettlementValidated validated;
        try { validated = SyntheticSettlementEvidenceValidator.Validate(request.Manifest, request.Evidence, request.Authorizations); }
        catch (ArgumentException) { return Block("SYNTHETIC_EVIDENCE_INVALID"); }
        catch (InvalidOperationException) { return Block("SYNTHETIC_EVIDENCE_INVALID"); }

        var evidence = request.Evidence.GroupBy(x => x.Identity.EventIdentity, StringComparer.Ordinal)
            .Select(g => g.First()).ToArray();
        var scope = request.Manifest.Scope;
        var canonicalRequest = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(new
        {
            contract = SyntheticContract, request.SettlementIdentity, request.Revision,
            request.ParentReceiptDigest, request.Manifest,
            evidence = evidence.OrderBy(x => x.Sequence).Select(x => new
            {
                x.Identity, x.Sequence, x.CorrectionOfEventIdentity, x.CorrectionAuthorization,
                payload = SyntheticSettlementEvidenceValidator.CanonicalPayload(x.Scope, x.Identity, x.Sequence,
                    x.Event, x.CorrectionOfEventIdentity, x.CorrectionAuthorization)
            }),
            coverageIds = request.CoverageIds.Order(),
            authorizations = request.Authorizations?.OrderBy(x => x.AuthorizationReference, StringComparer.Ordinal)
        }));
        var requestDigest = FinancialCanonicalJson.Digest(canonicalRequest);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var rows = await db.FinancialEvents.AsNoTracking().Where(x => x.AccountScope == scope.AccountScope &&
            x.DealId == scope.DealId && x.Environment == scope.Environment).ToListAsync(cancellationToken);
        var expected = evidence.ToDictionary(x => x.Identity.EventIdentity, StringComparer.Ordinal);
        // Exhaustiveness is measured across the whole deal, including scopes omitted by the caller.
        if (rows.Count != expected.Count || rows.Select(x => x.EventIdentity).Distinct(StringComparer.Ordinal).Count() != rows.Count)
            return Block("SYNTHETIC_DEAL_EVENT_SET_MISMATCH");
        foreach (var row in rows)
        {
            if (!expected.TryGetValue(row.EventIdentity, out var ev) ||
                row.DealScope != ev.Identity.DealScope || row.SourceSystemId != ev.Identity.SourceSystemId ||
                row.NativeSourceId != ev.Identity.NativeSourceId || row.PayloadDigest != ev.Identity.PayloadDigest ||
                row.CanonicalPayloadJson != SyntheticSettlementEvidenceValidator.CanonicalPayload(ev.Scope, ev.Identity,
                    ev.Sequence, ev.Event, ev.CorrectionOfEventIdentity, ev.CorrectionAuthorization) ||
                FinancialCanonicalJson.Digest(row.CanonicalPayloadJson) != row.PayloadDigest ||
                !row.EvidenceComplete || row.Attribution != AttributionStatus.Resolved.ToString() ||
                row.Currency != scope.QuoteCurrency ||
                row.CorrectionOf != ev.CorrectionOfEventIdentity ||
                row.CorrectionAuthorizationReference != ev.CorrectionAuthorization ||
                (row.CorrectionOf is null && row.CorrectionTreatment != FinancialCorrectionTreatment.None.ToString()) ||
                (row.CorrectionOf is not null && (row.CorrectionTreatment != FinancialCorrectionTreatment.ReplaceParent.ToString() ||
                    !rows.Any(p => p.Id == row.CorrectionParentId && p.EventIdentity == row.CorrectionOf))))
                return Block("SYNTHETIC_STORED_EVENT_MISMATCH");
            var expectedSource = ev.Event is SyntheticSettlementFunding ? FinancialEventSource.Costs : FinancialEventSource.Fills;
            var expectedCategory = ev.Event is SyntheticSettlementFunding ? FinancialEventCategory.Funding : FinancialEventCategory.Fill;
            var amount = ev.Event is SyntheticSettlementFunding f ? f.SignedQuotePaid :
                ((SyntheticSettlementFill)ev.Event).Quantity * ((SyntheticSettlementFill)ev.Event).Price;
            var dimension = ev.Event is SyntheticSettlementFunding ? FinancialDimension.Funding : FinancialDimension.QuoteNotional;
            if (row.Source != expectedSource.ToString() || row.Category != expectedCategory.ToString() ||
                row.Dimension != dimension.ToString() ||
                row.AmountNumerator != amount.Numerator.ToString(CultureInfo.InvariantCulture) ||
                row.AmountDenominator != amount.Denominator.ToString(CultureInfo.InvariantCulture))
                return Block("SYNTHETIC_EVENT_SOURCE_MISMATCH");
        }

        if (await db.FinancialEventConflicts.AsNoTracking().AnyAsync(x =>
            x.AccountScope == scope.AccountScope && x.Environment == scope.Environment, cancellationToken))
            return Block("FINANCIAL_SCOPE_CONFLICT_LATCHED");

        var coverage = await db.FinancialHistoryCoverages.AsNoTracking()
            .Where(x => request.CoverageIds.Contains(x.CoverageId)).ToListAsync(cancellationToken);
        if (coverage.Count != request.CoverageIds.Count ||
            coverage.Any(x => x.Source != FinancialEventSource.Fills.ToString() &&
                x.Source != FinancialEventSource.Costs.ToString()) ||
            coverage.Any(x => x.AccountScope != scope.AccountScope || x.DealId != scope.DealId ||
                x.Environment != scope.Environment || x.DealScope is null ||
                !request.Manifest.RequiredDealScopes.Contains(x.DealScope) ||
                x.ContractVersion != SyntheticContract || x.ObservedAtUtc > request.RequestedAtUtc ||
                !x.ExhaustiveRetrievalVerified || !x.SequenceAuthorityDefined ||
                FinancialCanonicalJson.Digest(CanonicalCoverage(ToCoverageEvidence(x))) != x.CoverageKeyDigest))
            return Block("SYNTHETIC_COVERAGE_INVALID");
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var c in coverage) AddCoverageReasons(c, reasons);
        if (coverage.Select(x => (x.IntervalStartUtc, x.IntervalEndUtc)).Distinct().Count() != 1 ||
            coverage.Any(x => x.IntervalEndUtc > request.RequestedAtUtc)) return Block("SYNTHETIC_COVERAGE_INTERVAL_MISMATCH");
        if (reasons.Count != 0) return Block("SYNTHETIC_COVERAGE_INCOMPLETE");
        foreach (var ds in request.Manifest.RequiredDealScopes)
        foreach (var source in new[] { FinancialEventSource.Fills.ToString(), FinancialEventSource.Costs.ToString() })
        {
            var matches = coverage.Where(x => x.DealScope == ds && x.Source == source).ToArray();
            if (matches.Length != 1 || matches[0].TotalReturnedCount != rows.Count(x => x.DealScope == ds && x.Source == source) ||
                rows.Any(x => x.DealScope == ds && x.Source == source &&
                    (x.OccurredAtUtc < matches[0].IntervalStartUtc || x.OccurredAtUtc > matches[0].IntervalEndUtc ||
                     x.SourceSystemId != matches[0].SourceSystemId)) ||
                matches[0].ResponseDigest != SyntheticCoverageDigest(rows.Where(x => x.DealScope == ds && x.Source == source)
                    .Select(x => (x.EventIdentity, x.PayloadDigest))))
                return Block("SYNTHETIC_COVERAGE_SCOPE_MISMATCH");
        }
        var coverageIds = request.CoverageIds.ToArray();
        if (await db.FinancialHistoryCoverageConflicts.AsNoTracking().AnyAsync(x =>
                coverageIds.Contains(x.OriginalCoverageId), cancellationToken))
            return Block("HISTORY_COVERAGE_CONFLICT_LATCHED");

        var prior = await db.FinancialSettlementReceipts.SingleOrDefaultAsync(x =>
            x.SettlementIdentity == request.SettlementIdentity && x.Revision == request.Revision, cancellationToken);
        if (prior is not null)
        {
            if (prior.SourceContractRevision != SyntheticContract || prior.RequestDigest != requestDigest ||
                !await VerifySyntheticReceiptAsync(db, prior, cancellationToken) ||
                FinancialCanonicalJson.Digest(prior.CanonicalReceiptJson) != prior.ReceiptDigest)
                return new(FinancialSettlementDisposition.Conflict, prior.Id, prior.ReceiptDigest,
                    new Dictionary<string, string>(), ["SYNTHETIC_REVISION_CONFLICT"]);
            return new(FinancialSettlementDisposition.ExactReplay, prior.Id, prior.ReceiptDigest,
                JsonSerializer.Deserialize<Dictionary<string, string>>(prior.TotalsJson) ?? new(), []);
        }
        var previous = await db.FinancialSettlementReceipts.AsNoTracking()
            .Where(x => x.SettlementIdentity == request.SettlementIdentity)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(cancellationToken);
        if (request.Revision != (previous?.Revision ?? 0) + 1 ||
            (previous is null ? request.ParentReceiptDigest is not null :
                previous.SourceContractRevision != SyntheticContract || previous.AccountScope != scope.AccountScope ||
                previous.DealId != scope.DealId || previous.Environment != scope.Environment ||
                previous.ReceiptDigest != request.ParentReceiptDigest ||
                FinancialCanonicalJson.Digest(previous.CanonicalReceiptJson) != previous.ReceiptDigest))
            return Block("SYNTHETIC_REVISION_PARENT_INVALID");

        if (previous is not null)
        {
            if (!await VerifySyntheticReceiptAsync(db, previous, cancellationToken))
                return Block("SYNTHETIC_PARENT_INTEGRITY");
            var priorIds = await db.FinancialSettlementReceiptEvents.AsNoTracking()
                .Where(x => x.ReceiptId == previous.Id).Select(x => x.FinancialEventId).ToListAsync(cancellationToken);
            var priorSet = priorIds.ToHashSet();
            if (!priorSet.IsSubsetOf(rows.Select(x => x.Id).ToHashSet()))
                return Block("SYNTHETIC_PARENT_EVENTS_MISSING");
            using var parentJson = JsonDocument.Parse(previous.CanonicalReceiptJson);
            using var parentRequest = JsonDocument.Parse(parentJson.RootElement.GetProperty("request").GetString()!);
            var parentScope = parentRequest.RootElement.GetProperty("Manifest").GetProperty("Scope");
            if (parentScope.GetProperty("PositionGeneration").GetString() != scope.PositionGeneration ||
                parentScope.GetProperty("QuoteCurrency").GetString() != scope.QuoteCurrency)
                return Block("SYNTHETIC_PARENT_SCOPE_MISMATCH");
            var additions = rows.Where(x => !priorSet.Contains(x.Id)).ToArray();
            if (additions.Length == 0)
                return Block("SYNTHETIC_REVISION_NO_NEW_EVIDENCE");
            var priorEvidence = rows.Where(x => priorSet.Contains(x.Id)).Select(x => expected[x.EventIdentity]).ToArray();
            var maxPriorSequence = priorEvidence.Max(x => x.Sequence);
            var priorExitIntents = priorEvidence.Where(x => x.Event is SyntheticSettlementFill { IsExit: true })
                .Select(x => ((SyntheticSettlementFill)x.Event).IntentId).Distinct(StringComparer.Ordinal).ToArray();
            if (priorExitIntents.Length != 1)
                return Block("SYNTHETIC_CONTINUATION_INTENT_INVALID");
            var addedEvidence = additions.Select(x => expected[x.EventIdentity]).ToArray();
            // An ordinary continuation can only append later fills for the existing exit intent.
            // New openings, funding or another exit need a separate approved contract.
            if (addedEvidence.Any(x => x.Sequence <= maxPriorSequence ||
                (x.CorrectionOfEventIdentity is null
                    ? x.Event is not SyntheticSettlementFill { IsExit: true } f || f.IntentId != priorExitIntents[0]
                    : !rows.Any(p => p.EventIdentity == x.CorrectionOfEventIdentity))))
                return Block("SYNTHETIC_CONTINUATION_UNSUPPORTED");
            var previousApprovals = parentRequest.RootElement.GetProperty("authorizations");
            var oldApprovals = previousApprovals.ValueKind == JsonValueKind.Array
                ? previousApprovals.EnumerateArray().Select(x =>
                    JsonSerializer.Deserialize<SyntheticSettlementCorrectionAuthorization>(x.GetRawText())!).ToHashSet()
                : new HashSet<SyntheticSettlementCorrectionAuthorization>();
            var currentApprovals = request.Authorizations ?? [];
            if (!oldApprovals.IsSubsetOf(currentApprovals))
                return Block("SYNTHETIC_CORRECTION_HISTORY_CHANGED");
            var newApprovals = currentApprovals.Where(a => !oldApprovals.Contains(a)).ToArray();
            var correctedIdentities = addedEvidence.Where(x => x.CorrectionOfEventIdentity is not null)
                .Select(x => x.Identity.EventIdentity).ToHashSet(StringComparer.Ordinal);
            if (!correctedIdentities.SetEquals(newApprovals.Select(a => a.Replacement.EventIdentity)) ||
                (newApprovals.Length > 0 && (correctionAuthority is null ||
                    newApprovals.Any(a => !correctionAuthority.Authorizes(scope, previous.ReceiptDigest, a)))))
                return Block("SYNTHETIC_CORRECTION_AUTHORITY_REQUIRED");
        }
        else if (request.Authorizations is { Count: > 0 } || rows.Any(x => x.CorrectionOf is not null))
            return Block("SYNTHETIC_INITIAL_CORRECTION_UNSUPPORTED");

        static string R(ExactRational x) => x.Numerator.ToString(CultureInfo.InvariantCulture) + "/" +
            x.Denominator.ToString(CultureInfo.InvariantCulture);
        static string N(ExactRational? x) => x.HasValue ? R(x.Value) : "UNKNOWN";
        var calc = validated.Calculation;
        var totals = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["remainingQuantity"] = R(calc.RemainingQuantity), ["remainingCost"] = R(calc.RemainingCost),
            ["remainingEntryFees"] = N(calc.RemainingEntryFees), ["remainingFunding"] = N(calc.RemainingFunding)
        };
        for (var i = 0; i < calc.Closes.Count; i++)
        {
            var c = calc.Closes[i];
            foreach (var pair in new Dictionary<string,string> {
                ["quantity"] = R(c.Quantity), ["proceeds"] = R(c.Proceeds), ["allocatedCost"] = R(c.AllocatedCost),
                ["gross"] = R(c.RealizedGross), ["fees"] = N(c.Fees), ["funding"] = N(c.Funding), ["net"] = N(c.RealizedNet) })
                totals[$"close.{i}.{pair.Key}"] = pair.Value;
        }
        var eventDigest = FinancialCanonicalJson.Digest(string.Join("\n", rows.Select(x => $"{x.Id:N}|{x.PayloadDigest}").Order(StringComparer.Ordinal)));
        var coverageDigest = FinancialCanonicalJson.Digest(string.Join("\n", coverage.Select(x => $"{x.CoverageId:N}|{x.CoverageKeyDigest}").Order(StringComparer.Ordinal)));
        var receiptJson = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(new
        { contract = SyntheticContract, request = canonicalRequest, requestDigest, eventDigest, coverageDigest, totals }));
        var digest = FinancialCanonicalJson.Digest(receiptJson);
        var receipt = new FinancialSettlementReceiptRow
        {
            Id = Guid.NewGuid(), SettlementIdentity = request.SettlementIdentity, Revision = request.Revision,
            AccountScope = scope.AccountScope, DealId = scope.DealId, Environment = scope.Environment,
            SourceContractRevision = SyntheticContract, RequestDigest = requestDigest, InputEventDigest = eventDigest,
            CoverageDigest = coverageDigest, TotalsJson = JsonSerializer.Serialize(totals),
            CanonicalReceiptJson = receiptJson, ReceiptDigest = digest, CreatedAtUtc = request.RequestedAtUtc,
            HistoryStartUtc = coverage.Min(x => x.IntervalStartUtc), HistoryEndUtc = coverage.Max(x => x.IntervalEndUtc)
        };
        db.FinancialSettlementReceipts.Add(receipt);
        foreach (var row in rows)
            db.FinancialSettlementReceiptEvents.Add(new FinancialSettlementReceiptEventRow
            { ReceiptId = receipt.Id, FinancialEventId = row.Id, ContributionTreatment = "SyntheticManifestEvidence",
              ContributionNumerator = "0", ContributionDenominator = "1" });
        foreach (var c in coverage)
            db.FinancialSettlementReceiptCoverages.Add(new FinancialSettlementReceiptCoverageRow
            { ReceiptId = receipt.Id, CoverageId = c.CoverageId });
        await db.SaveChangesAsync(cancellationToken);
        await _faults.AfterSettlementReceiptInsertedAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new(FinancialSettlementDisposition.Created, receipt.Id, digest, totals, []);
    }

    /// <summary>Digest of a local fixture source's exhaustive identity/payload list.</summary>
    public static string SyntheticCoverageDigest(IEnumerable<(string Identity, string Digest)> events) =>
        FinancialCanonicalJson.Digest(JsonSerializer.Serialize(events.OrderBy(x => x.Identity, StringComparer.Ordinal)
            .Select(x => new[] { x.Identity, x.Digest })));

    private static async Task<bool> VerifySyntheticReceiptAsync(TradingDbContext db,
        FinancialSettlementReceiptRow receipt, CancellationToken ct)
    {
        if (receipt.SourceContractRevision != SyntheticContract ||
            FinancialCanonicalJson.Digest(receipt.CanonicalReceiptJson) != receipt.ReceiptDigest) return false;
        try
        {
            using var doc = JsonDocument.Parse(receipt.CanonicalReceiptJson);
            var root = doc.RootElement;
            using var requestDoc = JsonDocument.Parse(root.GetProperty("request").GetString()!);
            var request = requestDoc.RootElement;
            var scope = request.GetProperty("Manifest").GetProperty("Scope");
            if (request.GetProperty("SettlementIdentity").GetString() != receipt.SettlementIdentity ||
                request.GetProperty("Revision").GetInt32() != receipt.Revision ||
                scope.GetProperty("AccountScope").GetString() != receipt.AccountScope ||
                scope.GetProperty("DealId").GetGuid() != receipt.DealId ||
                scope.GetProperty("Environment").GetString() != receipt.Environment ||
                root.GetProperty("contract").GetString() != SyntheticContract ||
                root.GetProperty("requestDigest").GetString() != receipt.RequestDigest ||
                FinancialCanonicalJson.Digest(root.GetProperty("request").GetString()!) != receipt.RequestDigest ||
                root.GetProperty("eventDigest").GetString() != receipt.InputEventDigest ||
                root.GetProperty("coverageDigest").GetString() != receipt.CoverageDigest ||
                !DictionaryEqual(JsonSerializer.Deserialize<Dictionary<string,string>>(root.GetProperty("totals").GetRawText())!,
                    JsonSerializer.Deserialize<Dictionary<string,string>>(receipt.TotalsJson)!)) return false;
            var events = await (from link in db.FinancialSettlementReceiptEvents.AsNoTracking()
                join row in db.FinancialEvents.AsNoTracking() on link.FinancialEventId equals row.Id
                where link.ReceiptId == receipt.Id select row).ToListAsync(ct);
            var coverage = await (from link in db.FinancialSettlementReceiptCoverages.AsNoTracking()
                join row in db.FinancialHistoryCoverages.AsNoTracking() on link.CoverageId equals row.CoverageId
                where link.ReceiptId == receipt.Id select row).ToListAsync(ct);
            if (events.Any(x => x.AccountScope != receipt.AccountScope || x.DealId != receipt.DealId ||
                    x.Environment != receipt.Environment || FinancialCanonicalJson.Digest(x.CanonicalPayloadJson) != x.PayloadDigest) ||
                coverage.Any(x => x.AccountScope != receipt.AccountScope || x.DealId != receipt.DealId ||
                    x.Environment != receipt.Environment || FinancialCanonicalJson.Digest(CanonicalCoverage(ToCoverageEvidence(x))) != x.CoverageKeyDigest))
                return false;
            return FinancialCanonicalJson.Digest(string.Join("\n", events.Select(x => $"{x.Id:N}|{x.PayloadDigest}").Order(StringComparer.Ordinal))) == receipt.InputEventDigest &&
                FinancialCanonicalJson.Digest(string.Join("\n", coverage.Select(x => $"{x.CoverageId:N}|{x.CoverageKeyDigest}").Order(StringComparer.Ordinal))) == receipt.CoverageDigest;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentNullException)
        { return false; }
    }

    /// <summary>Reads the immutable linked historical receipt without claiming current completeness.</summary>
    public async Task<FinancialSettlementReceipt?> ReadSyntheticSettlementAsync(string identity, int revision,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.FinancialSettlementReceipts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.SettlementIdentity == identity && x.Revision == revision, cancellationToken);
        if (row is null || !await VerifySyntheticReceiptAsync(db, row, cancellationToken)) return null;
        return new(row.SettlementIdentity, row.Revision, row.ReceiptDigest, row.InputEventDigest, row.CoverageDigest,
            JsonSerializer.Deserialize<Dictionary<string,string>>(row.TotalsJson)!, row.CreatedAtUtc);
    }
}
