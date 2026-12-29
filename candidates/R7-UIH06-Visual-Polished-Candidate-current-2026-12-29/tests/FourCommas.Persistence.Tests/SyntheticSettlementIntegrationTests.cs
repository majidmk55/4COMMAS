using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace FourCommas.Persistence.Tests;

public sealed class SyntheticSettlementIntegrationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-settlement-{Guid.NewGuid():N}");
    private readonly SyntheticSettlementScope scope = new("account:test",
        Guid.Parse("d4cb0477-6bd5-4db8-8fbd-05e5526f77bb"), "SYNTHETIC", "generation:1", "USDT");
    private static readonly DateTimeOffset At = new(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
    private static ExactRational R(string s) => ExactRational.Parse(s);

    private SyntheticSettlementEvidence Evidence(string id, string dealScope, long sequence,
        SyntheticSettlementEvent item, string? parent = null, string? authorization = null)
    {
        var identity = new SyntheticSettlementIdentity(dealScope, "synthetic", id, id, "");
        identity = identity with { PayloadDigest = SyntheticSettlementEvidenceValidator.PayloadDigest(
            scope, identity, sequence, item, parent, authorization) };
        return new(scope, identity, sequence, item, parent, authorization);
    }

    private SyntheticSettlementEvidence[] Vector() => [
        Evidence("entry", "deal:entry", 1, new SyntheticSettlementFill("entry", false, R("2"), R("100"), R("2"))),
        Evidence("ao", "deal:ao", 2, new SyntheticSettlementFill("ao", false, R("1"), R("80"), R("1"))),
        Evidence("fund", "deal:fund", 3, new SyntheticSettlementFunding(R("3"))),
        Evidence("credit", "deal:fund", 4, new SyntheticSettlementFunding(R("-1"))),
        Evidence("close1", "deal:exit", 5, new SyntheticSettlementFill("exit", true, R("1"), R("110"), R("1"))),
        Evidence("close2", "deal:exit", 6, new SyntheticSettlementFill("exit", true, R("2"), R("90"), R("2")))
    ];

    private SyntheticSettlementManifest Manifest(SyntheticSettlementEvidence[] events) =>
        new(1, scope, events.Select(e => e.Identity.DealScope).Distinct().ToArray(),
            events.Select(e => e.Identity).ToArray(), true, true);

    private FinancialEventEvidenceV1 LedgerEvent(SyntheticSettlementEvidence e)
    {
        var funding = e.Event is SyntheticSettlementFunding;
        var payload = SyntheticSettlementEvidenceValidator.CanonicalPayload(scope, e.Identity,
            e.Sequence, e.Event, e.CorrectionOfEventIdentity, e.CorrectionAuthorization);
        var item = new FinancialEvent(funding ? FinancialEventSource.Costs : FinancialEventSource.Fills,
            scope.AccountScope, scope.DealId, scope.Environment,
            funding ? FinancialEventCategory.Funding : FinancialEventCategory.Fill,
            e.Identity.EventIdentity, "revision:1", "observation:" + e.Identity.EventIdentity,
            payload, e.Identity.PayloadDigest, funding ? FinancialDimension.Funding : FinancialDimension.QuoteNotional,
            funding ? ((SyntheticSettlementFunding)e.Event).SignedQuotePaid :
                ((SyntheticSettlementFill)e.Event).Quantity * ((SyntheticSettlementFill)e.Event).Price,
            scope.QuoteCurrency, At, At, e.CorrectionOfEventIdentity, AttributionStatus.Resolved, "synthetic-v1");
        return new(item, e.Identity.SourceSystemId, e.Identity.NativeSourceId, e.Identity.DealScope,
            1, true, e.CorrectionOfEventIdentity is null ? FinancialCorrectionTreatment.None :
                FinancialCorrectionTreatment.ReplaceParent, e.CorrectionAuthorization, ["synthetic:fixture"]);
    }

    private async Task<Guid[]> Coverage(FinancialEventStore store, SyntheticSettlementEvidence[] events)
    {
        var ids = new List<Guid>();
        foreach (var ds in events.Select(e => e.Identity.DealScope).Distinct())
        foreach (var source in new[] { FinancialEventSource.Fills, FinancialEventSource.Costs })
        {
            var sourceEvents = events.Where(e => e.Identity.DealScope == ds &&
                (e.Event is SyntheticSettlementFunding ? FinancialEventSource.Costs : FinancialEventSource.Fills) == source).ToArray();
            var count = sourceEvents.Length;
            var digest = FinancialEventStore.SyntheticCoverageDigest(sourceEvents.Select(e =>
                (e.Identity.EventIdentity, e.Identity.PayloadDigest)));
            var id = Guid.NewGuid();
            var coverage = new FinancialHistoryCoverageV1(id, source, "synthetic", scope.AccountScope,
                scope.DealId, scope.Environment, ds, At.AddHours(-1), At.AddHours(1), "revision:1",
                digest, 1, count, count, 100, false, false, true, "fixture:exhaustive",
                true, 0, Math.Max(0, count - 1), 0, true, At.AddHours(1), "4COMMAS.SyntheticSettlement.v1");
            Assert.Equal(FinancialHistoryCoverageDisposition.Added, (await store.RecordHistoryCoverageAsync(coverage)).Disposition);
            ids.Add(id);
        }
        return ids.ToArray();
    }

    private static SyntheticSettlementRequest Request(SyntheticSettlementManifest manifest,
        SyntheticSettlementEvidence[] events, Guid[] coverage) =>
        new("synthetic-v1:vector", 1, null, manifest, events, coverage, At.AddHours(2));

    [Fact]
    public async Task Complete_vector_is_exact_and_replayable()
    {
        var factory = await Factory();
        var store = new FinancialEventStore(factory);
        var events = Vector();
        foreach (var e in events)
            Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(LedgerEvent(e))).Disposition);
        var coverage = await Coverage(store, events);
        var request = Request(Manifest(events), events, coverage);
        var result = await store.CreateSyntheticSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Created, result.Disposition);
        Assert.Equal("50/3", result.Totals["close.0.gross"]);
        Assert.Equal("-20/3", result.Totals["close.1.gross"]);
        Assert.Equal("14/1", result.Totals["close.0.net"]);
        Assert.Equal("-12/1", result.Totals["close.1.net"]);
        Assert.Equal("0/1", result.Totals["remainingQuantity"]);
        var replay = await new FinancialEventStore(factory).CreateSyntheticSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(result.ReceiptDigest, replay.ReceiptDigest);
        var duplicate = await store.CreateSyntheticSettlementAsync(request with { Evidence = events.Append(events[0]).ToArray() });
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, duplicate.Disposition);
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(1, await db.FinancialSettlementReceipts.CountAsync());
        Assert.Equal(events.Length, await db.FinancialSettlementReceiptEvents.CountAsync());
    }

    [Fact]
    public async Task Missing_deal_scope_or_coverage_cannot_settle()
    {
        var factory = await Factory();
        var store = new FinancialEventStore(factory);
        var events = Vector();
        foreach (var e in events) await store.AppendEventAsync(LedgerEvent(e));
        var coverage = await Coverage(store, events);
        var subset = events.Where(e => e.Identity.DealScope != "deal:ao").ToArray();
        var missing = await store.CreateSyntheticSettlementAsync(Request(Manifest(subset), subset, coverage));
        Assert.Equal(FinancialSettlementDisposition.Blocked, missing.Disposition);
        var incomplete = await store.CreateSyntheticSettlementAsync(Request(Manifest(events), events, coverage.Skip(1).ToArray()));
        Assert.Equal(FinancialSettlementDisposition.Blocked, incomplete.Disposition);
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(0, await db.FinancialSettlementReceipts.CountAsync());
    }

    [Fact]
    public async Task Authorized_correction_preserves_old_receipt_and_requires_exact_parent()
    {
        var factory = await Factory();
        var store = new FinancialEventStore(factory, correctionAuthority: new FixtureAuthority());
        var events = Vector();
        foreach (var e in events) await store.AppendEventAsync(LedgerEvent(e));
        var originalCoverage = await Coverage(store, events);
        var first = await store.CreateSyntheticSettlementAsync(Request(Manifest(events), events, originalCoverage));
        Assert.Equal(FinancialSettlementDisposition.Created, first.Disposition);
        var correction = Evidence("close2-correction", "deal:exit", 7,
            new SyntheticSettlementFill("exit", true, R("2"), R("91"), R("2")), "close2", "approval:1");
        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(LedgerEvent(correction))).Disposition);
        var revised = events.Append(correction).ToArray();
        var coverage = await Coverage(store, revised);
        var approval = new SyntheticSettlementCorrectionAuthorization(events[^1].Identity, correction.Identity, "approval:1");
        var request = new SyntheticSettlementRequest("synthetic-v1:vector", 2, first.ReceiptDigest,
            Manifest(revised), revised, coverage, At.AddHours(2), [approval]);
        var badParent = await store.CreateSyntheticSettlementAsync(request with { ParentReceiptDigest = new string('0', 64) });
        Assert.Equal(FinancialSettlementDisposition.Blocked, badParent.Disposition);
        var noApproval = await store.CreateSyntheticSettlementAsync(request with { Authorizations = null });
        Assert.Equal(FinancialSettlementDisposition.Blocked, noApproval.Disposition);
        var noAuthority = await new FinancialEventStore(factory).CreateSyntheticSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Blocked, noAuthority.Disposition);
        var second = await store.CreateSyntheticSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Created, second.Disposition);
        Assert.Equal("-14/3", second.Totals["close.1.gross"]);
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, (await store.CreateSyntheticSettlementAsync(request)).Disposition);
        await using var db = await factory.CreateDbContextAsync();
        var old = await db.FinancialSettlementReceipts.SingleAsync(x => x.Revision == 1);
        Assert.Equal(first.ReceiptDigest, old.ReceiptDigest);
        Assert.Equal(first.ReceiptDigest, (await store.ReadSyntheticSettlementAsync("synthetic-v1:vector", 1))?.ReceiptDigest);
        Assert.Equal(2, await db.FinancialSettlementReceipts.CountAsync());
    }

    private sealed class FixtureAuthority : ISyntheticCorrectionAuthority
    {
        public bool Authorizes(SyntheticSettlementScope scope, string parentReceiptDigest,
            SyntheticSettlementCorrectionAuthorization authorization) =>
            authorization.AuthorizationReference == "approval:1" &&
            authorization.Parent.EventIdentity == "close2" &&
            authorization.Replacement.EventIdentity == "close2-correction";
    }

    [Fact]
    public async Task Concurrent_identical_requests_create_one_receipt()
    {
        var factory = await Factory();
        var store = new FinancialEventStore(factory);
        var events = Vector();
        foreach (var e in events) await store.AppendEventAsync(LedgerEvent(e));
        var request = Request(Manifest(events), events, await Coverage(store, events));
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => new FinancialEventStore(factory).CreateSyntheticSettlementAsync(request)));
        Assert.Single(results, r => r.Disposition == FinancialSettlementDisposition.Created);
        Assert.All(results, r => Assert.Contains(r.Disposition,
            new[] { FinancialSettlementDisposition.Created, FinancialSettlementDisposition.ExactReplay }));
        Assert.Single(results.Select(r => r.ReceiptDigest).Distinct());
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(1, await db.FinancialSettlementReceipts.CountAsync());
    }

    [Fact]
    public async Task Later_same_intent_exit_can_complete_partial_revision()
    {
        var factory = await Factory();
        var store = new FinancialEventStore(factory);
        var all = Vector();
        var partial = all[..^1];
        foreach (var e in partial) await store.AppendEventAsync(LedgerEvent(e));
        var first = await store.CreateSyntheticSettlementAsync(Request(Manifest(partial), partial, await Coverage(store, partial)));
        Assert.Equal(FinancialSettlementDisposition.Created, first.Disposition);
        await store.AppendEventAsync(LedgerEvent(all[^1]));
        var next = new SyntheticSettlementRequest("synthetic-v1:vector", 2, first.ReceiptDigest,
            Manifest(all), all, await Coverage(store, all), At.AddHours(2));
        var result = await store.CreateSyntheticSettlementAsync(next);
        Assert.Equal(FinancialSettlementDisposition.Created, result.Disposition);
        Assert.Equal("0/1", result.Totals["remainingQuantity"]);
        Assert.Equal(first.ReceiptDigest, (await store.ReadSyntheticSettlementAsync("synthetic-v1:vector", 1))?.ReceiptDigest);
    }

    private async Task<IDbContextFactory<TradingDbContext>> Factory()
    {
        Directory.CreateDirectory(root);
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateConnectionString(Path.Combine(root, "ledger.db"))).Options;
        var factory = new TestFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return factory;
    }

    private sealed class TestFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
