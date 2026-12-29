using System.Text.Json;
using System.Text.Json.Serialization;
using FourCommas.Host;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Domain.Tests;

public sealed class ProductWorkspaceCurrencyTests
{
    [Fact]
    public async Task Normal_and_degraded_bot_responses_keep_unverified_currency_null()
    {
        var root = Path.Combine(Path.GetTempPath(), $"4commas-currency-{Guid.NewGuid():N}");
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
            var accountId = Guid.NewGuid();
            var workspace = new ProductWorkspaceService(factory,
                new LocalAccountBoundary(accountId, "scope-test", "synthetic-offline"));
            var normal = await workspace.CreateBotAsync(new BotConfigurationRequest(
                "Normal bot", "ABCXYZ", "100", "10", 0, "Position", "FixedOrderValue", null, null, null));
            var invalidId = Guid.NewGuid();
            await using (var db = factory.CreateDbContext())
            {
                db.Bots.Add(new BotRow { Id = invalidId, AccountId = accountId, Environment = "synthetic-offline",
                    Name = "Invalid bot", ConfigurationJson = "{", ConfigurationVersion = 1,
                    CreatedAtUtc = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }
            var degraded = (await workspace.ListBotsAsync()).Single(x => x.Id == invalidId);
            Assert.Empty(degraded.Plan.Orders);
            AssertCurrencyNull(normal);
            AssertCurrencyNull(degraded);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void AssertCurrencyNull(BotConfigurationView view)
    {
        Assert.Null(view.Plan.Currency);
        foreach (var ignoreNull in new[] { false, true })
        {
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            if (ignoreNull) jsonOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(view, jsonOptions));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("plan").GetProperty("currency").ValueKind);
        }
    }

    private sealed class Factory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}