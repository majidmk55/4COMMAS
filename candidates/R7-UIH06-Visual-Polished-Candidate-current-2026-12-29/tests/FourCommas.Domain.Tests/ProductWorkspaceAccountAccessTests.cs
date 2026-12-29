using System.Text.Json;
using System.Security.Cryptography;
using FourCommas.Host;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Domain.Tests;

public sealed class ProductWorkspaceAccountAccessTests
{
    [Fact]
    public async Task Workspace_reads_and_mutations_are_bound_to_the_host_account_and_environment()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-account-access-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var options = new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(root, "workspace.db"), Pooling = false
                }.ToString()).Options;
            var factory = new Factory(options);
            await using (var db = factory.CreateDbContext())
                await db.Database.MigrateAsync();
            var ownerId = Guid.NewGuid();
            var foreignId = Guid.NewGuid();
            var ownerBoundary = new LocalAccountBoundary(ownerId, "scope-owner", "synthetic-offline");
            var foreignBoundary = new LocalAccountBoundary(foreignId, "scope-foreign", "synthetic-offline");
            var request = new BotConfigurationRequest("Owner bot", "BTCUSDT", "50000", "100", 0,
                "Position", "FixedOrderValue", null, null, null);
            var ownerWorkspace = new ProductWorkspaceService(factory, ownerBoundary);
            var ownedBot = await ownerWorkspace.CreateBotAsync(request);
            var ownedDealId = Guid.NewGuid();
            var foreignDealId = Guid.NewGuid();
            var ownerEvent = Event(Guid.NewGuid(), "scope-owner", "synthetic-offline", ownedDealId);
            var foreignEvent = Event(Guid.NewGuid(), "scope-foreign", "synthetic-offline", foreignDealId);
            var ownerSettlement = Settlement(Guid.NewGuid(), "scope-owner", "synthetic-offline", ownedDealId);
            var foreignSettlement = Settlement(Guid.NewGuid(), "scope-foreign", "synthetic-offline", foreignDealId);

            Guid foreignBotId = Guid.NewGuid();
            Guid legacyBotId = Guid.NewGuid();
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.MigrateAsync();
                var configJson = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                db.Bots.AddRange(
                    new BotRow { Id = foreignBotId, AccountId = foreignId, Environment = "synthetic-offline",
                        Name = "Foreign bot", ConfigurationJson = configJson, ConfigurationVersion = 1,
                        CreatedAtUtc = DateTimeOffset.UtcNow },
                    new BotRow { Id = legacyBotId, AccountId = null, Environment = null,
                        Name = "Unassigned legacy bot", ConfigurationJson = configJson, ConfigurationVersion = 1,
                        CreatedAtUtc = DateTimeOffset.UtcNow });
                db.Deals.AddRange(
                    Deal(ownedDealId, ownerId, ownedBot.Id, "synthetic-offline"),
                    Deal(foreignDealId, foreignId, foreignBotId, "synthetic-offline"),
                    Deal(Guid.NewGuid(), ownerId, ownedBot.Id, "production"));
                db.FinancialEvents.AddRange(ownerEvent, foreignEvent);
                db.FinancialSettlementReceipts.AddRange(ownerSettlement, foreignSettlement);
                await db.SaveChangesAsync();
            }

            var ownerBots = await ownerWorkspace.ListBotsAsync();
            Assert.Single(ownerBots);
            Assert.Equal(ownedBot.Id, ownerBots[0].Id);
            Assert.Null(await ownerWorkspace.GetBotAsync(foreignBotId));
            Assert.Null(await ownerWorkspace.GetBotAsync(legacyBotId));
            var ownerDeals = await ownerWorkspace.ListDealsAsync();
            Assert.Single(ownerDeals);
            Assert.Equal(ownedDealId, ownerDeals[0].Id);
            Assert.Equal(ownerId, ownerDeals[0].AccountId);
            Assert.Equal(new[] { ownerEvent.Id }, (await ownerWorkspace.ListFinancialEventsAsync()).Select(x => x.Id).ToArray());
            Assert.Equal(new[] { ownerSettlement.Id }, (await ownerWorkspace.ListSettlementsAsync()).Select(x => x.Id).ToArray());
            Assert.Empty(await ownerWorkspace.ListFinancialEventsAsync(foreignDealId));
            Assert.Empty((await ownerWorkspace.ListFinancialEventPageAsync("scope-owner", "synthetic-offline", foreignDealId, 20)).Items);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                ownerWorkspace.ListFinancialEventPageAsync("scope-foreign", "synthetic-offline", ownedDealId, 20));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                ownerWorkspace.ListSettlementPageAsync("scope-owner", "production", ownedDealId, 20));
            await Assert.ThrowsAsync<ProductInputException>(() => ownerWorkspace.UpdateBotAsync(foreignBotId, 1, request));

            var foreignWorkspace = new ProductWorkspaceService(factory, foreignBoundary);
            Assert.Equal(new[] { foreignBotId }, (await foreignWorkspace.ListBotsAsync()).Select(x => x.Id).ToArray());
            Assert.Equal(new[] { foreignDealId }, (await foreignWorkspace.ListDealsAsync()).Select(x => x.Id).ToArray());
            Assert.Equal(new[] { foreignEvent.Id }, (await foreignWorkspace.ListFinancialEventsAsync()).Select(x => x.Id).ToArray());
            Assert.Equal(new[] { foreignSettlement.Id }, (await foreignWorkspace.ListSettlementsAsync()).Select(x => x.Id).ToArray());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static DealRow Deal(Guid id, Guid accountId, Guid botId, string environment) => new()
    {
        Id = id, AccountId = accountId, BotId = botId, Environment = environment, Symbol = "BTCUSDT",
        State = "Active", ConfigurationSnapshotJson = "{}", ConfigurationVersion = 1, Version = 1,
        CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    private static FinancialEventRow Event(Guid id, string accountScope, string environment, Guid dealId) => new()
    {
        Id = id, Source = "Fills", SourceSystemId = "host-access-test", NativeSourceId = id.ToString("N"),
        AccountScope = accountScope, Environment = environment, DealId = dealId, Category = "Fill",
        SourceRevision = "1", SourceObservationId = id.ToString("D"), SourceObservedAtUtc = DateTimeOffset.UtcNow,
        EventIdentity = id.ToString("D"), Dimension = "QuoteNotional", AmountNumerator = "100",
        AmountDenominator = "1", Currency = "USDT", OccurredAtUtc = DateTimeOffset.UtcNow,
        CorrectionTreatment = "None", Attribution = "Resolved", ContractVersion = "test",
        PayloadDigest = new string('a', 64), CanonicalPayloadJson = "{}", EvidenceReferencesJson = "[]",
        EvidenceComplete = true, RecordedAtUtc = DateTimeOffset.UtcNow
    };

    private static FinancialSettlementReceiptRow Settlement(Guid id, string accountScope,
        string environment, Guid dealId) => new()
    {
        Id = id, SettlementIdentity = id.ToString("D"), Revision = 1, AccountScope = accountScope,
        Environment = environment, DealId = dealId, HistoryStartUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
        HistoryEndUtc = DateTimeOffset.UtcNow.AddMinutes(-1), SourceContractRevision = "test",
        RequestDigest = new string('a', 64), InputEventDigest = new string('b', 64),
        CoverageDigest = new string('c', 64), ReceiptDigest = Convert.ToHexString(SHA256.HashData(id.ToByteArray())).ToLowerInvariant(), TotalsJson = "{}",
        CanonicalReceiptJson = "{}", CreatedAtUtc = DateTimeOffset.UtcNow
    };

    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}
