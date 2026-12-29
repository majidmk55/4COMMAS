using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace FourCommas.Persistence.Tests;

public sealed class CoordinatorIntentProjectionTests
{
    [Theory]
    [InlineData(CoordinatorProjectionBoundary.SourceRead)]
    [InlineData(CoordinatorProjectionBoundary.BeforeProjectionCommit)]
    [InlineData(CoordinatorProjectionBoundary.ProjectionCommitted)]
    public async Task Fault_at_each_projection_boundary_recovers_once_after_reopen(CoordinatorProjectionBoundary boundary)
    {
        using var fixture = await Fixture.CreateAsync();
        var bridge = fixture.Bridge();
        await Assert.ThrowsAsync<InjectedFault>(() => bridge.ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id,
            point => point == boundary ? Task.FromException(new InjectedFault()) : Task.CompletedTask));
        var recovered = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        Assert.Contains(recovered.Status, new[] { CoordinatorProjectionStatus.Projected, CoordinatorProjectionStatus.Replayed });
        var replay = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        Assert.Equal(CoordinatorProjectionStatus.Replayed, replay.Status);
        Assert.Equal(recovered.IdentityDigest, replay.IdentityDigest);
        await using var verify = fixture.Factory.CreateDbContext();
        var projectedIntent = await verify.OrderIntents.SingleAsync();
        Assert.Equal(100m, projectedIntent.RequestedAmount);
        Assert.Equal(RequestedAmountUnit.QuoteNotional.ToString(), projectedIntent.AmountUnit);
        var marker = await verify.DomainEvents.SingleAsync(x => x.EventType == "CoordinatorIntentProjectedV2");
        using var markerJson = JsonDocument.Parse(marker.PayloadJson);
        var risk = fixture.Intent.DispatchBinding!.RiskV2!;
        Assert.Equal(risk.Digest, markerJson.RootElement.GetProperty("RiskDigest").GetString());
        Assert.Equal(JsonSerializer.Serialize(risk), markerJson.RootElement.GetProperty("RiskPayloadJson").GetString());
        Assert.Empty(await verify.IntentOperations.ToListAsync());
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
    }

    [Theory]
    [InlineData(CoordinatorProjectionBoundary.SourceRead)]
    [InlineData(CoordinatorProjectionBoundary.BeforeProjectionCommit)]
    [InlineData(CoordinatorProjectionBoundary.ProjectionCommitted)]
    public async Task Unknown_is_retained_and_prepared_w5_operation_is_never_resent(CoordinatorProjectionBoundary boundary)
    {
        using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        Assert.Equal(CoordinatorProjectionStatus.Projected, first.Status);
        var store = new DurableIntentStore(fixture.Factory);
        var request = DurableOperationRequest.Create(fixture.Intent.Intent.Id, Guid.NewGuid(), 1, "synthetic-account", "synthetic-execution",
            new Dictionary<string, string> { ["purpose"] = "fixture" });
        await store.PrepareOperationAsync(fixture.Intent.Intent.Id, 1, request);
        Assert.True(fixture.Journal().MarkUnknownBeforeEffect(fixture.Intent.Intent.Id, fixture.Scope.Key, 1).Written);
        await Assert.ThrowsAsync<InjectedFault>(() => fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id,
            point => point == boundary ? Task.FromException(new InjectedFault()) : Task.CompletedTask));
        var recovered = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        Assert.Equal(CoordinatorProjectionStatus.UnknownRetained, recovered.Status);
        Assert.Equal(CoordinatorProjectionStatus.UnknownRetained, (await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id)).Status);
        await using var verify = fixture.Factory.CreateDbContext();
        var op = await verify.IntentOperations.SingleAsync();
        Assert.Equal("Unknown", op.State);
        Assert.Equal(request.OperationId, op.OperationId);
        Assert.Equal(request.RequestDigest, op.RequestDigest);
        Assert.Equal(3, op.IntentVersion);
        Assert.Single(await verify.DomainEvents.Where(x => x.EventType == "CoordinatorIntentUnknownObservedV2").ToListAsync());
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
    }

    [Fact]
    public async Task Replayed_marker_rejects_tampered_risk_payload()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.Equal(CoordinatorProjectionStatus.Projected,
            (await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id)).Status);
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var marker = await db.DomainEvents.SingleAsync(x => x.EventType == "CoordinatorIntentProjectedV2");
            var node = System.Text.Json.Nodes.JsonNode.Parse(marker.PayloadJson)!;
            node["RiskPayloadJson"] = "{}";
            marker.PayloadJson = node.ToJsonString();
            await db.SaveChangesAsync();
        }
        Assert.Equal(CoordinatorProjectionStatus.Conflict,
            (await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id)).Status);
    }

    [Fact]
    public async Task Missing_or_corrupted_risk_contract_rejects_projection()
    {
        foreach (var mode in new[] { "missing", "corrupt" })
        {
            using var fixture = await Fixture.CreateAsync(mode);
            var result = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
            Assert.Equal(CoordinatorProjectionStatus.Incomplete, result.Status);
            await using var verify = fixture.Factory.CreateDbContext();
            Assert.Empty(await verify.OrderIntents.ToListAsync());
            Assert.Empty(await verify.DomainEvents.ToListAsync());
        }
    }

    [Fact]
    public async Task Unknown_without_w5_operation_is_incomplete_and_never_creates_one()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.True(fixture.Journal().MarkUnknownBeforeEffect(fixture.Intent.Intent.Id, fixture.Scope.Key, 1).Written);
        var first = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        var replay = await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        Assert.Equal(CoordinatorProjectionStatus.UnknownRetained, first.Status);
        Assert.Equal(CoordinatorProjectionStatus.UnknownRetained, replay.Status);
        Assert.Contains("absent", first.Detail);
        await using var verify = fixture.Factory.CreateDbContext();
        Assert.Empty(await verify.IntentOperations.ToListAsync());
        Assert.Empty(await verify.IntentReceiptBindings.ToListAsync());
    }

    [Fact]
    public async Task Missing_source_and_conflicting_destination_fail_closed()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.Equal(CoordinatorProjectionStatus.Incomplete,
            (await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, Guid.NewGuid())).Status);
        await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id);
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var row = await db.OrderIntents.SingleAsync();
            row.Symbol = "OTHER";
            await db.SaveChangesAsync();
        }
        Assert.Equal(CoordinatorProjectionStatus.Conflict,
            (await fixture.Bridge().ReconcileAsync(fixture.Scope.Key, fixture.Intent.Intent.Id)).Status);
    }

    private sealed class InjectedFault : Exception { }
    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TradingDbContext(options));
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-projection-{Guid.NewGuid():N}");
        private string JournalPath => Path.Combine(root, "coordinator.db");
        public Factory Factory { get; private set; } = null!;
        public DcaExecutionScope Scope { get; private set; } = null!;
        public DcaScopedIntent Intent { get; private set; } = null!;
        public SqliteDcaIntentJournal Journal() => new(JournalPath);
        public CoordinatorIntentProjection Bridge() => new(Journal(), Factory);
        public static async Task<Fixture> CreateAsync(string? riskMode = null)
        {
            var f = new Fixture(); Directory.CreateDirectory(f.root);
            f.Factory = new Factory(new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(f.root, "w5.db"), Pooling = false }.ToString()).Options);
            await using (var db = f.Factory.CreateDbContext()) await db.Database.MigrateAsync();
            var time = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
            f.Scope = DcaExecutionScope.Create(Guid.NewGuid(), "Synthetic", "BTCUSDT", Guid.NewGuid(), Guid.NewGuid(), 1,
                StrategyVersion.Create(Guid.NewGuid(), 1, "{}", time), PositionSide.Long);
            var order = OrderIntent.Create(f.Scope.BotId, f.Scope.DealId, f.Scope.AccountId, f.Scope.Symbol, OrderIntentKind.Entry,
                1m, RequestedAmountUnit.VerifiedBaseQuantity, time, Guid.NewGuid().ToString("N")).TransitionTo(OrderIntentState.Durable);
            var values = Enum.GetValues<DcaRiskDimension>().Select(d => new DcaRiskValue(d, d switch
            {
                DcaRiskDimension.ManagedBudget => "1000", DcaRiskDimension.PlannedQuoteNotional => "100",
                DcaRiskDimension.CandidateModeledLoss => "10", DcaRiskDimension.RemainingO2LossCapacity => "50",
                DcaRiskDimension.RequiredMargin => "20", DcaRiskDimension.AvailableMargin => "100",
                DcaRiskDimension.ProtectedFloor => "100", DcaRiskDimension.ReferencePrice => "100", _ => "0"
            }, d == DcaRiskDimension.ReferencePrice ? "USDT_PER_BASE" : "USDT", "USDT")).ToArray();
            var risk = new DcaRiskContractV2(2, "fixture", f.Scope.AccountId.ToString("N"), f.Scope.Environment,
                f.Scope.Key, "observation", 1, time, time.AddSeconds(30), "synthetic", values, "");
            risk = risk with { Digest = DcaRiskContractV2.ComputeDigest(risk) };
            if (riskMode == "corrupt") risk = risk with { Producer = "tampered" };
            var binding = new DcaDispatchBinding(f.Scope, order.RequestedAmount, order.AmountUnit,
                new DcaNumericEvidence(true, true, 1m, time, "synthetic"), null, null, 3, 0,
                riskMode == "missing" ? null : risk);
            f.Intent = new DcaScopedIntent(f.Scope, order, 0, 3, 1, 1, Guid.NewGuid(), DcaCoordinatedOrderState.Durable, "synthetic-command", binding);
            var journal = f.Journal(); journal.LoadRecovery(f.Scope.Key); Assert.True(journal.PersistIntent(f.Intent).Written);
            return f;
        }
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
