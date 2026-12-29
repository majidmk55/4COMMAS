using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence.Tests;

public sealed class DurableIntentStoreTests : IDisposable
{
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"4commas-test-{Guid.NewGuid():N}.db");
    private readonly IDbContextFactory<TradingDbContext> factory;

    public DurableIntentStoreTests()
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateConnectionString(databasePath))
            .Options;
        factory = new TestDbContextFactory(options);
    }

    [Fact]
    public async Task Persist_before_dispatch_commits_intent_and_event_together()
    {
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.Database.MigrateAsync();
        }

        var store = new DurableIntentStore(factory);
        var intent = NewIntent("stable-key-1");

        var persisted = await store.PersistBeforeDispatchAsync(intent);

        Assert.Equal(OrderIntentState.Durable, persisted.State);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.OrderIntents.CountAsync());
        Assert.Equal(1, await verify.DomainEvents.CountAsync());
        Assert.Equal("OrderIntentDurable", await verify.DomainEvents.Select(x => x.EventType).SingleAsync());
        Assert.Equal(OrderIntentState.Durable, (await store.FindByIdempotencyKeyAsync("stable-key-1"))?.State);
    }

    [Fact]
    public async Task Duplicate_idempotency_key_does_not_create_second_intent_or_event()
    {
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.Database.MigrateAsync();
        }

        var store = new DurableIntentStore(factory);
        await store.PersistBeforeDispatchAsync(NewIntent("same-key"));

        await Assert.ThrowsAsync<DbUpdateException>(() => store.PersistBeforeDispatchAsync(NewIntent("same-key")));

        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.OrderIntents.CountAsync());
        Assert.Equal(1, await verify.DomainEvents.CountAsync());
    }

    [Fact]
    public async Task Database_initializer_enforces_wal_full_and_supported_native_sqlite()
    {
        var initializer = new SqliteDatabaseInitializer(factory);
        var versionText = await initializer.InitializeAsync();

        Assert.True(Version.TryParse(versionText, out var version));
        Assert.True(version >= new Version(3, 51, 3), $"Loaded SQLite is {versionText}; minimum is 3.51.3.");
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        Assert.Equal("wal", await ReadScalarAsync(connection, "PRAGMA journal_mode;"));
        Assert.Equal("2", await ReadScalarAsync(connection, "PRAGMA synchronous;"));
    }

    private static async Task<string> ReadScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static OrderIntent NewIntent(string key) => OrderIntent.Create(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "btcusdt", OrderIntentKind.Entry, 100m,
        RequestedAmountUnit.QuoteNotional, new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero), key);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = databasePath + suffix;
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}
