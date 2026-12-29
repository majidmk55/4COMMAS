using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence.Tests;

public sealed class SqliteDatabaseStartupSafetyTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-startup-safety-{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(root, "primary.db");
    private string BootstrapMarkerPath => DatabasePath + ".bootstrap-state";
    private static readonly byte[] ExpectedBootstrapMarker = "4COMMAS-DB-BOOTSTRAP-V1\n"u8.ToArray();

    [Fact]
    public async Task Host_connection_does_not_create_a_missing_database()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection(LocalDatabaseOptions.CreateHostConnectionString(DatabasePath));

        await Assert.ThrowsAsync<SqliteException>(() => connection.OpenAsync());

        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public async Task Host_factory_sets_full_synchronous_on_sync_and_async_connections()
    {
        Directory.CreateDirectory(root);
        var builder = new SqliteConnectionStringBuilder(LocalDatabaseOptions.CreateHostConnectionString(DatabasePath))
        {
            Pooling = false
        };
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(builder.ToString())
            .AddInterceptors(new SqliteFullSynchronousInterceptor())
            .Options;
        var factory = new TestFactory(options);
        await new SqliteDatabaseInitializer(factory).InitializeAsync();

        await using (var asyncContext = await factory.CreateDbContextAsync())
        {
            await asyncContext.Database.OpenConnectionAsync();
            var connection = (SqliteConnection)asyncContext.Database.GetDbConnection();
            Assert.Equal("2", await ReadScalarAsync(connection, "PRAGMA synchronous;"));
            Assert.Equal("1", await ReadScalarAsync(connection, "PRAGMA foreign_keys;"));
        }

        await using (var syncContext = factory.CreateDbContext())
        {
            syncContext.Database.OpenConnection();
            var connection = (SqliteConnection)syncContext.Database.GetDbConnection();
            Assert.Equal("2", ReadScalar(connection, "PRAGMA synchronous;"));
            Assert.Equal("1", ReadScalar(connection, "PRAGMA foreign_keys;"));
        }
    }

    [Fact]
    public async Task Existing_current_database_is_accepted_without_modification()
    {
        Directory.CreateDirectory(root);
        var factory = CreateHostFactory(DatabasePath);
        var initializer = new SqliteDatabaseInitializer(factory);

        await initializer.InitializeAsync();
        Assert.Equal(ExpectedBootstrapMarker, await File.ReadAllBytesAsync(BootstrapMarkerPath));
        var before = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));
        await initializer.InitializeAsync();
        var after = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));

        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Missing_database_with_retained_bootstrap_marker_is_not_recreated()
    {
        Directory.CreateDirectory(root);
        var initializer = new SqliteDatabaseInitializer(CreateHostFactory(DatabasePath));
        await initializer.InitializeAsync();
        var markerBefore = await File.ReadAllBytesAsync(BootstrapMarkerPath);

        File.Delete(DatabasePath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.InitializeAsync());

        Assert.False(File.Exists(DatabasePath));
        Assert.Equal(markerBefore, await File.ReadAllBytesAsync(BootstrapMarkerPath));
    }

    [Fact]
    public async Task Existing_database_without_marker_is_marked_and_validated_without_modification()
    {
        Directory.CreateDirectory(root);
        var initializer = new SqliteDatabaseInitializer(CreateHostFactory(DatabasePath));
        await initializer.InitializeAsync();
        File.Delete(BootstrapMarkerPath);
        var before = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));

        await initializer.InitializeAsync();

        var after = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));
        Assert.Equal(before, after);
        Assert.Equal(ExpectedBootstrapMarker, await File.ReadAllBytesAsync(BootstrapMarkerPath));
    }

    [Fact]
    public async Task Malformed_bootstrap_marker_is_rejected_without_database_creation()
    {
        Directory.CreateDirectory(root);
        var malformedMarker = new byte[] { 0x34, 0x43, 0x4F, 0x4D, 0x4D, 0x41, 0x53 };
        await File.WriteAllBytesAsync(BootstrapMarkerPath, malformedMarker);
        var initializer = new SqliteDatabaseInitializer(CreateHostFactory(DatabasePath));

        await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.InitializeAsync());

        Assert.False(File.Exists(DatabasePath));
        Assert.Equal(malformedMarker, await File.ReadAllBytesAsync(BootstrapMarkerPath));
    }

    [Fact]
    public async Task Malformed_bootstrap_marker_with_existing_database_does_not_modify_database()
    {
        Directory.CreateDirectory(root);
        var initializer = new SqliteDatabaseInitializer(CreateHostFactory(DatabasePath));
        await initializer.InitializeAsync();
        var malformedMarker = new byte[] { 0x34, 0x43, 0x4F, 0x4D, 0x4D, 0x41, 0x53 };
        await File.WriteAllBytesAsync(BootstrapMarkerPath, malformedMarker);
        var before = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));

        await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.InitializeAsync());

        var after = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));
        Assert.Equal(before, after);
        Assert.Equal(malformedMarker, await File.ReadAllBytesAsync(BootstrapMarkerPath));
    }

    [Fact]
    public async Task Bootstrap_marker_directory_is_rejected_without_database_creation()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(BootstrapMarkerPath);
        var initializer = new SqliteDatabaseInitializer(CreateHostFactory(DatabasePath));

        await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.InitializeAsync());

        Assert.False(File.Exists(DatabasePath));
        Assert.True(Directory.Exists(BootstrapMarkerPath));
    }

    [Fact]
    public async Task Existing_schema_mismatch_is_rejected_without_modification()
    {
        Directory.CreateDirectory(root);
        var factory = CreateHostFactory(DatabasePath);
        var initializer = new SqliteDatabaseInitializer(factory);
        await initializer.InitializeAsync();

        var connectionString = new SqliteConnectionStringBuilder(LocalDatabaseOptions.CreateHostConnectionString(DatabasePath))
        {
            Pooling = false
        }.ToString();
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE unapproved_schema_probe (id INTEGER PRIMARY KEY);";
            await command.ExecuteNonQueryAsync();
        }

        var before = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.InitializeAsync());
        var after = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(DatabasePath));

        Assert.Contains("schema or integrity", error.Message);
        Assert.Equal(before, after);
    }
    [Fact]
    public async Task Existing_malformed_database_is_rejected_without_modification()
    {
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(DatabasePath, new byte[] { 0x34, 0x43, 0x4F, 0x4D, 0x4D, 0x41, 0x53 });
        var before = await File.ReadAllBytesAsync(DatabasePath);
        var factory = new TestFactory(new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateHostConnectionString(DatabasePath))
            .AddInterceptors(new SqliteFullSynchronousInterceptor())
            .Options);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new SqliteDatabaseInitializer(factory).InitializeAsync());

        Assert.Equal(before, await File.ReadAllBytesAsync(DatabasePath));
    }

    [Fact]
    public async Task Sidecar_directory_is_rejected_before_database_access()
    {
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(DatabasePath, new byte[] { 0x34, 0x43, 0x4F, 0x4D, 0x4D, 0x41, 0x53 });
        Directory.CreateDirectory(DatabasePath + "-wal");
        var factory = new TestFactory(new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateHostConnectionString(DatabasePath))
            .AddInterceptors(new SqliteFullSynchronousInterceptor())
            .Options);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new SqliteDatabaseInitializer(factory).InitializeAsync());

        Assert.True(Directory.Exists(DatabasePath + "-wal"));
    }

    private TestFactory CreateHostFactory(string path)
    {
        var builder = new SqliteConnectionStringBuilder(LocalDatabaseOptions.CreateHostConnectionString(path))
        {
            Pooling = false
        };
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(builder.ToString())
            .AddInterceptors(new SqliteFullSynchronousInterceptor())
            .Options;
        return new TestFactory(options);
    }
    private static async Task<string> ReadScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string ReadScalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class TestFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);

        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
