using System.Data;
using System.Globalization;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

// Explicit local fixture provenance. A missing fee is never treated as zero.
// This first fixture supports an explicitly exhaustive no-funding interval only.
public sealed record SyntheticHostFeeFixture(Guid FillEventId, string FeeNumerator, string FeeDenominator);
public sealed record SyntheticHostFundingFixture(string EventId, long Sequence, string PaidNumerator, string PaidDenominator, string EvidenceReference);
public sealed record SyntheticHostSettlementFixture(Guid AccountId, Guid DealId, int Generation,
    string FixtureReference, string QuoteCurrency, IReadOnlyList<SyntheticHostFeeFixture> Fees,
    bool FundingHistoryComplete, long CompleteThroughSequence, IReadOnlyList<SyntheticHostFundingFixture>? Funding = null);
public interface ISyntheticHostSettlementFixtureProvider
{
    Task<SyntheticHostSettlementFixture?> FindAsync(DcaExecutionScope scope, CancellationToken ct);
}

public sealed class SyntheticHostSettlementService(
    IDbContextFactory<TradingDbContext> factory, SqliteDcaIntentJournal journal,
    OfflineBcdFinancialIntegrationService integration, ISyntheticHostSettlementFixtureProvider? fixtures = null)
{
    // No fixture provider is registered by default. Normal exit/recovery retains HELD
    // when no authoritative local fixture has been supplied.
    public async Task<FinancialSettlementResult?> SettleConfiguredAsync(DcaExecutionScope scope, CancellationToken ct = default)
    {
        if (fixtures is null) return null;
        var fixture = await fixtures.FindAsync(scope, ct);
        if (fixture is null) return null;
        return await SettleAsync(scope, fixture, ct);
    }

    public async Task<FinancialSettlementResult?> ValidateConfiguredAsync(DcaExecutionScope scope, CancellationToken ct = default)
    {
        var fixture = fixtures is null ? null : await fixtures.FindAsync(scope, ct);
        return fixture is null ? null : await SettleCoreAsync(scope, fixture, true, ct);
    }

    // Recovery may observe a verified prior receipt while the next fill or its B06
    // row is already durable. This validates the immutable prefix without writing.
    public async Task<FinancialSettlementResult?> ValidateRecoveryPrefixAsync(DcaExecutionScope scope, CancellationToken ct = default)
    {
        var fixture = fixtures is null ? null : await fixtures.FindAsync(scope, ct);
        return fixture is null ? null : await SettleCoreAsync(scope, fixture, true, ct, allowPending: true);
    }

    public Task<FinancialSettlementResult> SettleAsync(DcaExecutionScope scope,
        SyntheticHostSettlementFixture fixture, CancellationToken ct = default) => SettleCoreAsync(scope, fixture, false, ct);

    private async Task<FinancialSettlementResult> SettleCoreAsync(DcaExecutionScope scope,
        SyntheticHostSettlementFixture fixture, bool requireExisting, CancellationToken ct, bool allowPending = false)
    {
        static FinancialSettlementResult Block(string reason) =>
            new(FinancialSettlementDisposition.Blocked, null, null, new Dictionary<string, string>(), [reason]);
        if (!scope.IsValid || scope.Environment != "SYNTHETIC" || fixture.AccountId != scope.AccountId ||
            fixture.DealId != scope.DealId || fixture.Generation != scope.Generation ||
            fixture.QuoteCurrency != "USDT" || string.IsNullOrWhiteSpace(fixture.FixtureReference) ||
            !fixture.FundingHistoryComplete || fixture.Fees is null)
            return Block("HOST_FIXTURE_SCOPE_OR_COVERAGE");
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var account = scope.AccountId.ToString("D");
        var rows = await db.FinancialEvents.AsNoTracking().Where(x => x.AccountScope == account &&
            x.DealId == scope.DealId && x.Environment == scope.Environment).ToListAsync(ct);
        if (await db.FinancialEventConflicts.AnyAsync(x => x.AccountScope == account &&
                x.Environment == scope.Environment, ct)) return Block("HOST_FINANCIAL_CONFLICT");
        HostSettlementEvidence evidence;
        try
        {
            evidence = await integration.ReadHostSettlementEvidenceAsync(journal, scope,
                rows.Select(x => x.EventIdentity).ToHashSet(StringComparer.Ordinal), ct);
        }
        catch (InvalidDataException) { return Block("HOST_COORDINATOR_OR_BINDING"); }
        var expected = evidence.Fills.Select(x => x.Expected).Concat(evidence.LegacyMarkers).ToArray();
        if ((!allowPending && rows.Count != expected.Length) || rows.Count > expected.Length || expected.Select(x => x.Event.EventIdentity).Distinct().Count() != expected.Length ||
            rows.Any(row => !expected.Any(e => e.Event.EventIdentity == row.EventIdentity && row.Source == e.Event.Source.ToString() &&
                row.CorrectionParentId is null &&
                FinancialEventStore.EventEquivalent(row, e))))
            return Block("HOST_DEAL_EVENT_SET_MISMATCH");
        if (evidence.Fills.Count == 0 || !evidence.Fills.Any(x => x.IsExit) ||
            fixture.CompleteThroughSequence < evidence.Fills.Max(x => x.Fill.Sequence) ||
            fixture.Fees.Count != evidence.Fills.Count ||
            fixture.Fees.Select(x => x.FillEventId).Distinct().Count() != fixture.Fees.Count)
            return Block("HOST_FIXTURE_INCOMPLETE");
        var fees = fixture.Fees.ToDictionary(x => x.FillEventId);
        var events = new List<SyntheticSettlementEvent>();
        try
        {
            var timeline = new List<(long Sequence, SyntheticSettlementEvent Event)>();
            foreach (var e in evidence.Fills)
            {
                if (!fees.TryGetValue(e.Fill.EventId, out var fee)) return Block("HOST_FEE_MISSING");
                var amount = ParseFraction(fee.FeeNumerator, fee.FeeDenominator);
                timeline.Add((e.Fill.Sequence, new SyntheticSettlementFill(e.Fill.IntentId.ToString("N"), e.IsExit,
                    ExactRational.Parse(e.Fill.Quantity.ToString(CultureInfo.InvariantCulture)),
                    ExactRational.Parse(e.Fill.Price.ToString(CultureInfo.InvariantCulture)), amount)));
            }
            var funding = fixture.Funding ?? [];
            if (funding.Any(f => string.IsNullOrWhiteSpace(f.EventId) || string.IsNullOrWhiteSpace(f.EvidenceReference) ||
                    f.Sequence <= 0 || f.Sequence > fixture.CompleteThroughSequence) ||
                funding.Select(f => f.EventId).Distinct(StringComparer.Ordinal).Count() != funding.Count)
                return Block("HOST_FUNDING_INVALID");
            foreach (var f in funding)
                timeline.Add((f.Sequence, new SyntheticSettlementFunding(ParseFraction(f.PaidNumerator, f.PaidDenominator))));
            if (timeline.Select(x => x.Sequence).Distinct().Count() != timeline.Count)
                return Block("HOST_SEQUENCE_AMBIGUOUS");
            events.AddRange(timeline.OrderBy(x => x.Sequence).Select(x => x.Event));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or DivideByZeroException or OverflowException)
        { return Block("HOST_FEE_INVALID"); }
        SyntheticSettlementCalculation calculation;
        try { calculation = SyntheticSettlement.CalculateVerifiedEvents(events, true); }
        catch (ArgumentException) { return Block("HOST_SETTLEMENT_INVALID"); }
        var totals = new Dictionary<string, string> {
            ["remainingQuantity"] = Format(calculation.RemainingQuantity),
            ["remainingCost"] = Format(calculation.RemainingCost),
            ["remainingEntryFees"] = Format(calculation.RemainingEntryFees),
            ["remainingFunding"] = Format(calculation.RemainingFunding) };
        for (var i = 0; i < calculation.Closes.Count; i++)
        {
            var c = calculation.Closes[i];
            foreach (var pair in new Dictionary<string, string> {
                ["quantity"] = Format(c.Quantity), ["proceeds"] = Format(c.Proceeds),
                ["allocatedCost"] = Format(c.AllocatedCost), ["gross"] = Format(c.RealizedGross),
                ["fees"] = Format(c.Fees), ["funding"] = Format(c.Funding), ["net"] = Format(c.RealizedNet) })
                totals[$"close.{i}.{pair.Key}"] = pair.Value;
        }
        var identity = $"synthetic-host-v1:{scope.AccountId:N}:{scope.DealId:N}:{scope.Generation}";
        var payload = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(new {
            contract = "4COMMAS.HostSyntheticSettlement.v1", identity, fixture.AccountId, fixture.DealId,
            fixture.Generation, fixture.FixtureReference, fixture.QuoteCurrency, fixture.FundingHistoryComplete, funding = (fixture.Funding ?? []).OrderBy(f => f.Sequence),
            fixture.CompleteThroughSequence, fees = fixture.Fees.OrderBy(x => x.FillEventId),
            fills = evidence.Fills.Select(x => new { x.Fill.EventId, x.Fill.Sequence, x.IsExit,
                x.Expected.Event.EventIdentity, x.Expected.Event.PayloadDigest }),
            rows = rows.OrderBy(x => x.Id).Select(x => new { x.Id, x.EventIdentity, x.PayloadDigest }), totals }));
        var digest = FinancialCanonicalJson.Digest(payload);
        var chain = await db.FinancialSettlementReceipts.AsNoTracking().Where(x => x.SettlementIdentity == identity)
            .OrderBy(x => x.Revision).ToListAsync(ct);
        string? chainParent = null;
        for (var i = 0; i < chain.Count; i++)
        {
            var item = chain[i];
            if (item.Revision != i + 1 || item.AccountScope != account || item.DealId != scope.DealId ||
                item.Environment != scope.Environment || item.DealScope != scope.Key ||
                item.SourceContractRevision != "4COMMAS.HostSyntheticSettlement.v1" ||
                FinancialCanonicalJson.Digest(item.CanonicalReceiptJson) != item.ReceiptDigest)
                return Block("HOST_RECEIPT_CHAIN_INVALID");
            try
            {
                using var env = JsonDocument.Parse(item.CanonicalReceiptJson);
                var root = env.RootElement;
                var snapshot = root.GetProperty("snapshot").GetString()!;
                if (root.GetProperty("revision").GetInt32() != item.Revision ||
                    root.GetProperty("parentReceiptDigest").GetString() != chainParent ||
                    FinancialCanonicalJson.Digest(snapshot) != item.RequestDigest ||
                    item.CoverageDigest != item.RequestDigest) return Block("HOST_RECEIPT_CHAIN_INVALID");
                using var doc = JsonDocument.Parse(snapshot);
                var body = doc.RootElement;
                var ids = body.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("Id").GetGuid()).ToHashSet();
                var links = await db.FinancialSettlementReceiptEvents.AsNoTracking().Where(x => x.ReceiptId == item.Id)
                    .Select(x => x.FinancialEventId).ToListAsync(ct);
                var linkedRows = rows.Where(x => ids.Contains(x.Id)).OrderBy(x => x.Id).ToArray();
                var storedRows = body.GetProperty("rows").EnumerateArray().ToArray();
                if (linkedRows.Length != ids.Count || storedRows.Length != ids.Count ||
                    storedRows.Any(r => !linkedRows.Any(x => x.Id == r.GetProperty("Id").GetGuid() &&
                        x.EventIdentity == r.GetProperty("EventIdentity").GetString() &&
                        x.PayloadDigest == r.GetProperty("PayloadDigest").GetString())) ||
                    FinancialCanonicalJson.Digest(JsonSerializer.Serialize(linkedRows.Select(x => new { x.Id, x.PayloadDigest }))) != item.InputEventDigest ||
                    !ids.SetEquals(links) ||
                    FinancialCanonicalJson.Canonicalize(item.TotalsJson) !=
                    FinancialCanonicalJson.Canonicalize(body.GetProperty("totals").GetRawText()))
                    return Block("HOST_RECEIPT_CHAIN_INVALID");
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentNullException)
            { return Block("HOST_RECEIPT_CHAIN_INVALID"); }
            chainParent = item.ReceiptDigest;
        }
        var previous = await db.FinancialSettlementReceipts.Where(x => x.SettlementIdentity == identity)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        var revision = 1;
        string? parentDigest = null;
        if (previous is not null)
        {
            if (previous.AccountScope != account || previous.DealId != scope.DealId ||
                previous.Environment != scope.Environment || previous.SourceContractRevision != "4COMMAS.HostSyntheticSettlement.v1" ||
                FinancialCanonicalJson.Digest(previous.CanonicalReceiptJson) != previous.ReceiptDigest)
                return Block("HOST_RECEIPT_INTEGRITY");
            try
            {
                using var envelope = JsonDocument.Parse(previous.CanonicalReceiptJson);
                var oldPayload = envelope.RootElement.GetProperty("snapshot").GetString()!;
                if (FinancialCanonicalJson.Digest(oldPayload) != previous.RequestDigest || previous.CoverageDigest != previous.RequestDigest)
                    return Block("HOST_RECEIPT_INTEGRITY");
                using var oldDoc = JsonDocument.Parse(oldPayload);
                using var newDoc = JsonDocument.Parse(payload);
                var oldRoot = oldDoc.RootElement;
                var newRoot = newDoc.RootElement;
                using var storedTotals = JsonDocument.Parse(previous.TotalsJson);
                if (FinancialCanonicalJson.Canonicalize(storedTotals.RootElement.GetRawText()) !=
                    FinancialCanonicalJson.Canonicalize(oldRoot.GetProperty("totals").GetRawText()))
                    return Block("HOST_RECEIPT_TOTALS_INVALID");
                var links = await db.FinancialSettlementReceiptEvents.Where(x => x.ReceiptId == previous.Id)
                    .Select(x => x.FinancialEventId).ToListAsync(ct);
                var oldIds = oldRoot.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("Id").GetGuid()).ToHashSet();
                if (!links.ToHashSet().SetEquals(oldIds)) return Block("HOST_RECEIPT_LINKS_INVALID");
                if (previous.RequestDigest == digest && oldPayload == payload)
                    return new(FinancialSettlementDisposition.ExactReplay, previous.Id, previous.ReceiptDigest, totals, []);
                if (requireExisting && !allowPending) return Block("HOST_RECEIPT_CURRENT_SNAPSHOT_MISMATCH");
                var through = oldRoot.GetProperty("CompleteThroughSequence").GetInt64();
                if (oldRoot.GetProperty("FixtureReference").GetString() != fixture.FixtureReference ||
                    fixture.CompleteThroughSequence <= through ||
                    !IsPrefix(oldRoot.GetProperty("fills"), newRoot.GetProperty("fills")) ||
                    !IsSubset(oldRoot.GetProperty("fees"), newRoot.GetProperty("fees")) ||
                    !IsSubset(oldRoot.GetProperty("rows"), newRoot.GetProperty("rows")) ||
                    !IsSubset(oldRoot.GetProperty("funding"), newRoot.GetProperty("funding")))
                    return new(FinancialSettlementDisposition.Conflict, previous.Id, previous.ReceiptDigest,
                        new Dictionary<string, string>(), ["HOST_SETTLEMENT_REVISION_CONFLICT"]);
                var oldFillCount = oldRoot.GetProperty("fills").GetArrayLength();
                if (newRoot.GetProperty("fills").GetArrayLength() <= oldFillCount ||
                    newRoot.GetProperty("fills").EnumerateArray().Skip(oldFillCount).Any(x =>
                        !x.GetProperty("IsExit").GetBoolean() || x.GetProperty("Sequence").GetInt64() <= through) ||
                    newRoot.GetProperty("funding").EnumerateArray().Any(x =>
                        x.GetProperty("Sequence").GetInt64() <= through &&
                        !oldRoot.GetProperty("funding").EnumerateArray().Any(y => y.GetRawText() == x.GetRawText())))
                    return Block("HOST_CONTINUATION_INVALID");
                if (allowPending)
                    return new(FinancialSettlementDisposition.ExactReplay, previous.Id, previous.ReceiptDigest, new Dictionary<string, string>(), []);
                revision = checked(previous.Revision + 1);
                parentDigest = previous.ReceiptDigest;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
            { return Block("HOST_RECEIPT_INTEGRITY"); }
        }
        if (requireExisting) return Block("HOST_RECEIPT_MISSING");
        var canonicalReceipt = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(new
            { snapshot = payload, parentReceiptDigest = parentDigest, revision }));
        var receiptDigest = FinancialCanonicalJson.Digest(canonicalReceipt);        var receipt = new FinancialSettlementReceiptRow {
            Id = Guid.NewGuid(), SettlementIdentity = identity, Revision = revision, AccountScope = account,
            DealId = scope.DealId, Environment = scope.Environment, DealScope = scope.Key,
            SourceContractRevision = "4COMMAS.HostSyntheticSettlement.v1", RequestDigest = digest,
            InputEventDigest = FinancialCanonicalJson.Digest(JsonSerializer.Serialize(rows.OrderBy(x => x.Id)
                .Select(x => new { x.Id, x.PayloadDigest }))), CoverageDigest = digest,
            TotalsJson = JsonSerializer.Serialize(totals), CanonicalReceiptJson = canonicalReceipt, ReceiptDigest = receiptDigest,
            HistoryStartUtc = evidence.Fills.Min(x => x.Fill.FilledAtUtc),
            HistoryEndUtc = evidence.Fills.Max(x => x.Fill.FilledAtUtc), CreatedAtUtc = DateTimeOffset.UtcNow };
        db.FinancialSettlementReceipts.Add(receipt);
        foreach (var row in rows)
            db.FinancialSettlementReceiptEvents.Add(new FinancialSettlementReceiptEventRow {
                ReceiptId = receipt.Id, FinancialEventId = row.Id, ContributionTreatment = "HostSyntheticManifestEvidence",
                ContributionNumerator = "0", ContributionDenominator = "1" });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(FinancialSettlementDisposition.Created, receipt.Id, receiptDigest, totals, []);
    }

    private static bool IsPrefix(JsonElement oldItems, JsonElement newItems)
    {
        var oldValues = oldItems.EnumerateArray().Select(x => x.GetRawText()).ToArray();
        return newItems.EnumerateArray().Select(x => x.GetRawText()).Take(oldValues.Length).SequenceEqual(oldValues);
    }

    private static bool IsSubset(JsonElement oldItems, JsonElement newItems)
    {
        var values = newItems.EnumerateArray().Select(x => x.GetRawText()).ToHashSet(StringComparer.Ordinal);
        return oldItems.EnumerateArray().All(x => values.Contains(x.GetRawText()));
    }

    private static ExactRational ParseFraction(string numeratorText, string denominatorText)
    {
        if (string.IsNullOrWhiteSpace(numeratorText) || string.IsNullOrWhiteSpace(denominatorText) ||
            numeratorText.TrimStart('-').Any(c => c is < '0' or > '9') ||
            denominatorText.Any(c => c is < '0' or > '9'))
            throw new FormatException("Invalid exact fee.");
        var numerator = ExactRational.Parse(numeratorText);
        var denominator = ExactRational.Parse(denominatorText);
        if (denominator <= ExactRational.Zero) throw new FormatException("Invalid fee denominator.");
        return numerator / denominator;
    }

    private static string Format(ExactRational? x) => x is { } r
        ? r.Numerator.ToString(CultureInfo.InvariantCulture) + "/" + r.Denominator.ToString(CultureInfo.InvariantCulture)
        : "INCONCLUSIVE";
}

public sealed class ConfiguredSyntheticHostSettlementFixtureProvider(SyntheticHostSettlementFixture fixture)
    : ISyntheticHostSettlementFixtureProvider
{
    public Task<SyntheticHostSettlementFixture?> FindAsync(DcaExecutionScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<SyntheticHostSettlementFixture?>(scope.Environment == "SYNTHETIC" &&
            scope.AccountId == fixture.AccountId && scope.DealId == fixture.DealId &&
            scope.Generation == fixture.Generation ? fixture : null);
    }
}