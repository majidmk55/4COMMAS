using System.Globalization;
using FourCommas.Host;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FourCommas.Domain.Tests;

public sealed class ScopedFinancialHistoryTests
{
    [Fact]
    public async Task Existing_database_upgrades_and_scoped_queries_use_indexes_on_larger_history()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-history-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var options = new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "history.db"), Pooling = false }.ToString()).Options;
            var factory = new Factory(options);
            var deal = Guid.NewGuid();
            var accountId = Guid.NewGuid();
            var epoch = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await using (var db = factory.CreateDbContext())
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261213090500_PreserveB06ConflictEventEvidence");
                Assert.DoesNotContain("20261214010000_AddScopedFinancialHistoryIndexes", await db.Database.GetAppliedMigrationsAsync());
                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO deals (Id, BotId, AccountId, Symbol, State, ConfigurationSnapshotJson,
                        ConfigurationVersion, Version, CreatedAtUtc, UpdatedAtUtc)
                    VALUES ({deal}, {Guid.NewGuid()}, {accountId}, 'BTCUSDT', 'Active', '{{}}', 1, 1,
                        {epoch.ToString("O", CultureInfo.InvariantCulture)}, {epoch.ToString("O", CultureInfo.InvariantCulture)})");
                for (var i = 0; i < 600; i++)
                {
                    var time = epoch.AddTicks(i / 3);
                    db.FinancialEvents.Add(Event(i, "acct-a", "test", deal, time));
                    db.FinancialSettlementReceipts.Add(Settlement(i, "acct-a", "test", deal, time));
                }
                await db.SaveChangesAsync();
                await migrator.MigrateAsync();
                Assert.Contains("20261214010000_AddScopedFinancialHistoryIndexes", await db.Database.GetAppliedMigrationsAsync());
                await db.Deals.Where(x => x.Id == deal).ExecuteUpdateAsync(s => s.SetProperty(x => x.Environment, "test"));
                Assert.Equal(600, await db.FinancialEvents.CountAsync());
                Assert.Equal(600, await db.FinancialSettlementReceipts.CountAsync());
                await db.Database.OpenConnectionAsync();
                foreach (var (table, timeColumn, index) in new[] {
                    ("financial_events", "OccurredAtUtc", "IX_financial_events_scoped_page"),
                    ("financial_settlement_receipts", "CreatedAtUtc", "IX_financial_settlements_scoped_page") })
                {
                    await using var command = db.Database.GetDbConnection().CreateCommand();
                    command.CommandText = $"EXPLAIN QUERY PLAN SELECT * FROM {table} WHERE AccountScope = @account AND Environment = @environment AND DealId = @deal AND ({timeColumn}, Id) < (@timestamp, @id) ORDER BY {timeColumn} DESC, Id DESC LIMIT 17";
                    foreach (var (name, value) in new[] { ("@account", "acct-a"), ("@environment", "test"), ("@deal", deal.ToString("D").ToUpperInvariant()), ("@timestamp", "2026-01-01T00:00:00.0001000+00:00"), ("@id", Guid.NewGuid().ToString("D").ToUpperInvariant()) })
                    {
                        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                    }
                    await using var reader = await command.ExecuteReaderAsync();
                    var plan = new List<string>();
                    while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
                    Assert.Contains(plan, x => x.Contains(index, StringComparison.Ordinal));
                    Assert.Contains(plan, x => x.Contains("SEARCH", StringComparison.OrdinalIgnoreCase));
                    Assert.Contains(plan, x => x.Contains(timeColumn, StringComparison.Ordinal));
                    Assert.DoesNotContain(plan, x => x.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
                }
                foreach (var (table, timeColumn, index) in new[] {
                    ("financial_events", "OccurredAtUtc", "IX_financial_events_recent_page"),
                    ("financial_settlement_receipts", "CreatedAtUtc", "IX_financial_settlements_recent_page") })
                {
                    await using var command = db.Database.GetDbConnection().CreateCommand();
                    command.CommandText = $"EXPLAIN QUERY PLAN SELECT * FROM {table} ORDER BY {timeColumn} DESC, Id DESC LIMIT 100";
                    await using var reader = await command.ExecuteReaderAsync();
                    var plan = new List<string>();
                    while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
                    Assert.Contains(plan, x => x.Contains(index, StringComparison.Ordinal));
                    Assert.DoesNotContain(plan, x => x.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
                }
            }
            var service = new ProductWorkspaceService(factory, new LocalAccountBoundary(accountId, "acct-a", "test"));
            var eventIds = new HashSet<Guid>();
            HistoryCursor? cursor = null;
            do
            {
                var page = await service.ListFinancialEventPageAsync("acct-a", "test", deal, 17, cursor);
                foreach (var item in page.Items) Assert.True(eventIds.Add(item.Id));
                cursor = page.NextCursor;
            } while (cursor is not null && eventIds.Count <= 600);
            Assert.Null(cursor);
            Assert.Equal(600, eventIds.Count);
            var settlementIds = new HashSet<Guid>();
            cursor = null;
            do
            {
                var page = await service.ListSettlementPageAsync("acct-a", "test", deal, 17, cursor);
                foreach (var item in page.Items) Assert.True(settlementIds.Add(item.Id));
                cursor = page.NextCursor;
            } while (cursor is not null && settlementIds.Count <= 600);
            Assert.Null(cursor);
            Assert.Equal(600, settlementIds.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Scoped_pages_preserve_exact_values_and_traverse_timestamp_ties_without_duplicates()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "history.db");
            var options = new DbContextOptionsBuilder<TradingDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()).Options;
            var factory = new Factory(options);
            var deal = Guid.NewGuid();
            var otherDeal = Guid.NewGuid();
            var accountId = Guid.NewGuid();
            var otherAccountId = Guid.NewGuid();
            var epoch = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var times = new[] { epoch, epoch.AddTicks(1), epoch.AddTicks(1), epoch.AddMilliseconds(120), epoch.AddMilliseconds(120) };
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.MigrateAsync();
                db.Deals.AddRange(OwnedDeal(deal, accountId, "test"), OwnedDeal(otherDeal, accountId, "test"),
                    OwnedDeal(Guid.NewGuid(), otherAccountId, "test"));
                for (var i = 0; i < times.Length; i++)
                {
                    db.FinancialEvents.Add(Event(i, "acct-a", "test", deal, times[i]));
                    db.FinancialSettlementReceipts.Add(Settlement(i, "acct-a", "test", deal, times[i]));
                }
                db.FinancialEvents.Add(Event(10, "acct-b", "test", deal, epoch));
                db.FinancialEvents.Add(Event(11, "acct-a", "other", deal, epoch));
                db.FinancialEvents.Add(Event(12, "acct-a", "test", otherDeal, epoch));
                db.FinancialSettlementReceipts.Add(Settlement(10, "acct-b", "test", deal, epoch));
                db.FinancialSettlementReceipts.Add(Settlement(11, "acct-a", "other", deal, epoch));
                db.FinancialSettlementReceipts.Add(Settlement(12, "acct-a", "test", otherDeal, epoch));
                await db.SaveChangesAsync();
            }
            var service = new ProductWorkspaceService(factory, new LocalAccountBoundary(accountId, "acct-a", "test"));
            var events = new List<FinancialEventView>();
            HistoryCursor? cursor = null;
            do
            {
                var page = await service.ListFinancialEventPageAsync("acct-a", "test", deal, 2, cursor);
                Assert.InRange(page.Items.Count, 0, 2);
                events.AddRange(page.Items);
                cursor = page.NextCursor;
            } while (cursor is not null && events.Count <= 5);
            Assert.Null(cursor);
            Assert.Equal(5, events.Count);
            Assert.Equal(5, events.Select(x => x.Id).Distinct().Count());
            Assert.All(events, x => { Assert.Equal(deal, x.DealId); Assert.Equal("123456789012345678901", x.AmountNumerator); Assert.Equal("7", x.AmountDenominator); });
            Assert.Equal(events.OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id.ToString("D"), StringComparer.Ordinal).Select(x => x.Id), events.Select(x => x.Id));

            var settlements = new List<SettlementView>();
            cursor = null;
            do
            {
                var page = await service.ListSettlementPageAsync("acct-a", "test", deal, 2, cursor);
                Assert.InRange(page.Items.Count, 0, 2);
                settlements.AddRange(page.Items);
                cursor = page.NextCursor;
            } while (cursor is not null && settlements.Count <= 5);
            Assert.Null(cursor);
            Assert.Equal(5, settlements.Count);
            Assert.Equal(5, settlements.Select(x => x.Id).Distinct().Count());
            Assert.All(settlements, x => Assert.Equal(deal, x.DealId));
            Assert.Equal(settlements.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id.ToString("D"), StringComparer.Ordinal).Select(x => x.Id), settlements.Select(x => x.Id));
            Assert.Empty((await service.ListFinancialEventPageAsync("acct-a", "test", Guid.NewGuid(), 2)).Items);
            Assert.Empty((await service.ListSettlementPageAsync("acct-a", "test", Guid.NewGuid(), 2)).Items);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListFinancialEventPageAsync("acct-b", "test", deal, 2));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListSettlementPageAsync("acct-a", "other", deal, 2));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.ListFinancialEventPageAsync("acct-a", "test", deal, 0));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.ListSettlementPageAsync("acct-a", "test", deal, 101));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static FinancialEventRow Event(int i, string account, string environment, Guid deal, DateTimeOffset time) => new()
    {
        Id = Guid.NewGuid(), Source = "Fills", SourceSystemId = "fixture", NativeSourceId = $"native-{i}",
        AccountScope = account, Environment = environment, DealId = deal, Category = "Fill",
        SourceRevision = "1", SourceObservationId = $"observation-{i}", EventIdentity = $"event-{i}",
        Dimension = "QuoteNotional", AmountNumerator = "123456789012345678901", AmountDenominator = "7",
        Currency = "USDT", SourceObservedAtUtc = time, OccurredAtUtc = time, CorrectionTreatment = "None",
        Attribution = "Resolved", ContractVersion = "fixture", PayloadDigest = new string('a', 64),
        CanonicalPayloadJson = "{}", EvidenceReferencesJson = "[]", EvidenceComplete = true, RecordedAtUtc = time
    };

    private static DealRow OwnedDeal(Guid dealId, Guid accountId, string environment) => new()
    {
        Id = dealId, BotId = Guid.NewGuid(), AccountId = accountId, Environment = environment,
        Symbol = "BTCUSDT", State = "Active", ConfigurationSnapshotJson = "{}",
        ConfigurationVersion = 1, Version = 1, CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    private static FinancialSettlementReceiptRow Settlement(int i, string account, string environment, Guid deal, DateTimeOffset time) => new()
    {
        Id = Guid.NewGuid(), SettlementIdentity = $"settlement-{i}", Revision = 1,
        AccountScope = account, Environment = environment, DealId = deal,
        HistoryStartUtc = time.AddSeconds(-2), HistoryEndUtc = time.AddSeconds(-1),
        SourceContractRevision = "fixture", RequestDigest = new string('a', 64), InputEventDigest = new string('b', 64),
        CoverageDigest = new string('c', 64), ReceiptDigest = i.ToString("x64"), TotalsJson = "{}",
        CanonicalReceiptJson = "{}", CreatedAtUtc = time
    };

    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}
