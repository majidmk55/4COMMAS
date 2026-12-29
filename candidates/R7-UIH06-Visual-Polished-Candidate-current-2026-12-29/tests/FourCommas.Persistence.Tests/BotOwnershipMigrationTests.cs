using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FourCommas.Persistence.Tests;

public sealed class BotOwnershipMigrationTests
{
    [Fact]
    public async Task Upgrade_preserves_legacy_bot_unassigned_and_scoped_queries_exclude_it()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-bot-owner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var options = new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "test.db"), Pooling = false }.ToString()).Options;
            var legacyId = Guid.NewGuid();
            var legacyDealId = Guid.NewGuid();
            var account = Guid.NewGuid();
            var otherAccount = Guid.NewGuid();
            var missingAccount = Guid.NewGuid();
            var now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
            await using (var db = new TradingDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261214010000_AddScopedFinancialHistoryIndexes");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO bots (Id, Name, ConfigurationJson, ConfigurationVersion, CreatedAtUtc) VALUES ({legacyId}, {"legacy"}, {"{}"}, {1}, {now})");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO deals (Id, BotId, AccountId, Symbol, State, ConfigurationSnapshotJson, ConfigurationVersion, Version, CreatedAtUtc, UpdatedAtUtc) VALUES ({legacyDealId}, {legacyId}, {account}, {"BTCUSDT"}, {"WaitingForSignal"}, {"{}"}, {1}, {1}, {now}, {now})");
                await migrator.MigrateAsync();
                Assert.Contains("20261215010000_AddBotOwnership", await db.Database.GetAppliedMigrationsAsync());
                var legacy = await db.Bots.AsNoTracking().SingleAsync();
                Assert.Equal(legacyId, legacy.Id);
                Assert.Equal("legacy", legacy.Name);
                Assert.Null(legacy.AccountId);
                Assert.Null(legacy.Environment);
                var legacyDeal = await db.Deals.AsNoTracking().SingleAsync();
                Assert.Equal(legacyDealId, legacyDeal.Id);
                Assert.Equal(account, legacyDeal.AccountId);
                Assert.Null(legacyDeal.Environment);
                db.Bots.AddRange(
                    new BotRow { Id = Guid.NewGuid(), Name = "scoped", AccountId = account, Environment = "Synthetic", ConfigurationJson = "{}", ConfigurationVersion = 1, CreatedAtUtc = now },
                    new BotRow { Id = Guid.NewGuid(), Name = "other account", AccountId = otherAccount, Environment = "Synthetic", ConfigurationJson = "{}", ConfigurationVersion = 1, CreatedAtUtc = now },
                    new BotRow { Id = Guid.NewGuid(), Name = "other environment", AccountId = account, Environment = "Other", ConfigurationJson = "{}", ConfigurationVersion = 1, CreatedAtUtc = now });
                db.Deals.AddRange(
                    new DealRow { Id = Guid.NewGuid(), BotId = legacyId, AccountId = account, Environment = "Synthetic", Symbol = "BTCUSDT", ConfigurationSnapshotJson = "{}", ConfigurationVersion = 1, Version = 1, CreatedAtUtc = now, UpdatedAtUtc = now },
                    new DealRow { Id = Guid.NewGuid(), BotId = legacyId, AccountId = otherAccount, Environment = "Synthetic", Symbol = "BTCUSDT", ConfigurationSnapshotJson = "{}", ConfigurationVersion = 1, Version = 1, CreatedAtUtc = now, UpdatedAtUtc = now },
                    new DealRow { Id = Guid.NewGuid(), BotId = legacyId, AccountId = account, Environment = "Other", Symbol = "BTCUSDT", ConfigurationSnapshotJson = "{}", ConfigurationVersion = 1, Version = 1, CreatedAtUtc = now, UpdatedAtUtc = now });
                await db.SaveChangesAsync();
            }
            await using (var reopened = new TradingDbContext(options))
            {
                var all = await reopened.Bots.AsNoTracking().ToListAsync();
                Assert.Equal(4, all.Count);
                var legacy = Assert.Single(all, x => x.Id == legacyId);
                Assert.Null(legacy.AccountId);
                Assert.Null(legacy.Environment);
                var visible = await reopened.Bots.AsNoTracking()
                    .Where(x => x.AccountId == account && x.Environment == "Synthetic").ToListAsync();
                Assert.Equal("scoped", Assert.Single(visible).Name);
                Assert.Empty(await reopened.Bots.AsNoTracking()
                    .Where(x => x.AccountId == missingAccount && x.Environment == "Synthetic").ToListAsync());
                var allDeals = await reopened.Deals.AsNoTracking().ToListAsync();
                Assert.Equal(4, allDeals.Count);
                Assert.Null(Assert.Single(allDeals, x => x.Id == legacyDealId).Environment);
                var visibleDeals = await reopened.Deals.AsNoTracking()
                    .Where(x => x.AccountId == account && x.Environment == "Synthetic").ToListAsync();
                Assert.Single(visibleDeals);
                Assert.DoesNotContain(visibleDeals, x => x.Id == legacyDealId);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
