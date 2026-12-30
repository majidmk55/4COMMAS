using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence;

public sealed class SqliteDatabaseInitializer(IDbContextFactory<TradingDbContext> contextFactory)
{
    private const string BootstrapMarkerSuffix = ".bootstrap-state";
    private static ReadOnlySpan<byte> BootstrapMarkerContent => "4COMMAS-DB-BOOTSTRAP-V1\n"u8;

    public async Task<string> InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (context.Database.GetDbConnection() is not SqliteConnection configured)
            throw new InvalidOperationException("A SQLite connection is required.");

        var options = new SqliteConnectionStringBuilder(configured.ConnectionString);
        if (string.IsNullOrWhiteSpace(options.DataSource) || !Path.IsPathFullyQualified(options.DataSource))
            throw new InvalidOperationException("An absolute local database path is required.");

        var path = Path.GetFullPath(options.DataSource);
        options.DataSource = path;
        options.Mode = SqliteOpenMode.ReadWrite;
        configured.ConnectionString = options.ToString();
        RequireSafeDatabasePath(path);
        var bootstrapMarkerPath = path + BootstrapMarkerSuffix;
        RequireSafeDatabasePath(bootstrapMarkerPath);

        var databaseExisted = File.Exists(path);
        var markerExisted = File.Exists(bootstrapMarkerPath);
        var createdMarkerThisInvocation = false;
        if (markerExisted)
        {
            ValidateBootstrapMarker(bootstrapMarkerPath);
            if (!databaseExisted)
                throw new InvalidOperationException("The bootstrap marker exists but the database is missing; explicit recovery is required.");
        }
        else if (databaseExisted)
        {
            // Mark a legacy database before validation so later accidental loss cannot look like first install.
            CreateBootstrapMarker(bootstrapMarkerPath);
        }

        // Build the expected schema in private memory, never against an existing product database.
        await using var reference = new SqliteConnection("Data Source=:memory:;Pooling=False;Foreign Keys=True");
        await reference.OpenAsync(cancellationToken);
        var versionText = await ScalarAsync(reference, "SELECT sqlite_version();", cancellationToken);
        if (!Version.TryParse(versionText, out var version) || version < new Version(3, 51, 3))
            throw new InvalidOperationException($"SQLite {versionText ?? "unknown"} is below the approved minimum 3.51.3.");

        var referenceOptions = new DbContextOptionsBuilder<TradingDbContext>().UseSqlite(reference).Options;
        await using var referenceContext = new TradingDbContext(referenceOptions);
        var expectedMigrations = referenceContext.Database.GetMigrations().ToArray();
        if (expectedMigrations.Length == 0)
            throw new InvalidOperationException("No compiled database migrations are available.");
        await referenceContext.Database.MigrateAsync(cancellationToken);
        var expectedSchema = await ReadSchemaAsync(reference, cancellationToken);

        RequireNoSidecars(path);
        var fresh = !databaseExisted;
        if (fresh)
        {
            // Only this invocation, which successfully creates the marker, may create a fresh database.
            CreateBootstrapMarker(bootstrapMarkerPath);
            createdMarkerThisInvocation = true;
        }

        if (fresh && !createdMarkerThisInvocation)
            throw new InvalidOperationException("Fresh database creation requires a bootstrap marker created by this invocation.");

        // CreateNew cannot overwrite a file created concurrently. Keep the handle open through bootstrap.
        using var heldFile = new FileStream(path, fresh ? FileMode.CreateNew : FileMode.Open,
            fresh ? FileAccess.ReadWrite : FileAccess.Read, fresh ? FileShare.ReadWrite : FileShare.Read);
        RequireSafeDatabasePath(path);
        RequireNoSidecars(path);
        if (fresh)
        {
            await context.Database.MigrateAsync(cancellationToken);
        }
        else
        {
            var header = new byte[20];
            if (heldFile.Length < header.Length)
                throw new InvalidOperationException("Existing database file is truncated.");
            heldFile.ReadExactly(header);
            if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 2 || header[19] != 2)
                throw new InvalidOperationException("Existing database is not a supported WAL database.");

            var readOnlyOptions = new SqliteConnectionStringBuilder
            {
                DataSource = new Uri(path).AbsoluteUri + "?immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            };
            await using var readOnly = new SqliteConnection(readOnlyOptions.ToString());
            await readOnly.OpenAsync(cancellationToken);
            await ValidateAsync(readOnly, expectedMigrations, expectedSchema, cancellationToken);
            RequireNoSidecars(path);
            heldFile.Dispose();
            return versionText!;
        }

        await context.Database.OpenConnectionAsync(cancellationToken);
        await using (var journalCommand = configured.CreateCommand())
        {
            journalCommand.CommandText = "PRAGMA journal_mode=WAL;";
            _ = await journalCommand.ExecuteScalarAsync(cancellationToken);
        }
        if (!string.Equals(await ScalarAsync(configured, "PRAGMA journal_mode;", cancellationToken), "wal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database must use WAL mode.");
        await ValidateAsync(configured, expectedMigrations, expectedSchema, cancellationToken);

        await using (var syncCommand = configured.CreateCommand())
        {
            syncCommand.CommandText = "PRAGMA synchronous=FULL;";
            _ = await syncCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var foreignKeysCommand = configured.CreateCommand())
        {
            foreignKeysCommand.CommandText = "PRAGMA foreign_keys=ON;";
            _ = await foreignKeysCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        return versionText!;
    }

    private static void CreateBootstrapMarker(string path)
    {
        using (var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            marker.Write(BootstrapMarkerContent);
            marker.Flush(flushToDisk: true);
        }

        ValidateBootstrapMarker(path);
    }

    private static void ValidateBootstrapMarker(string path)
    {
        RequireSafeDatabasePath(path);
        using var marker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (marker.Length != BootstrapMarkerContent.Length)
            throw new InvalidOperationException("Database bootstrap marker is malformed; initialization refused.");

        var content = new byte[BootstrapMarkerContent.Length];
        marker.ReadExactly(content);
        if (!content.AsSpan().SequenceEqual(BootstrapMarkerContent))
            throw new InvalidOperationException("Database bootstrap marker is malformed; initialization refused.");

        // Recheck the path after opening; this remains a path-based check, not an atomic handle-chain guarantee.
        RequireSafeDatabasePath(path);
    }

    private static void RequireNoSidecars(string path)
    {
        foreach (var sidecar in new[] { path + "-wal", path + "-shm", path + "-journal" })
        {
            try
            {
                var attributes = File.GetAttributes(sidecar);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidOperationException("Database sidecar path is a directory or reparse point; initialization refused.");
                throw new InvalidOperationException("Database sidecars require separate reconciliation; initialization refused.");
            }
            catch (FileNotFoundException)
            {
                // Only an explicitly missing entry is considered absent.
            }
            catch (DirectoryNotFoundException)
            {
                // Only an explicitly missing parent/entry is considered absent.
            }
        }
    }

    private static void RequireSafeDatabasePath(string path)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Database parent directory is unavailable.");
        var root = Path.GetPathRoot(directory)
            ?? throw new InvalidOperationException("Database path root is unavailable.");
        var current = root;
        foreach (var segment in directory[root.Length..].Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Database parent path contains a non-directory or reparse point.");
        }

        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidOperationException("Database path is a directory or reparse point.");
        }
        catch (FileNotFoundException)
        {
            // A missing database is permitted; InitializeAsync creates it with CreateNew.
        }
        catch (DirectoryNotFoundException)
        {
            // Parent existence is checked above; only a missing entry is permitted.
        }
    }
    private static async Task<string?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (await command.ExecuteScalarAsync(token))?.ToString();
    }

    private static async Task<List<(string Type, string Name, string Table, string? Sql)>> ReadSchemaAsync(
        SqliteConnection connection, CancellationToken token)
    {
        var rows = new List<(string, string, string, string?)>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema ORDER BY type COLLATE BINARY, name COLLATE BINARY;";
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    private static async Task ValidateAsync(SqliteConnection connection, string[] expectedMigrations,
        List<(string Type, string Name, string Table, string? Sql)> expectedSchema, CancellationToken token)
    {
        if (!(await ReadSchemaAsync(connection, token)).SequenceEqual(expectedSchema) ||
            !string.Equals(await ScalarAsync(connection, "PRAGMA integrity_check;", token), "ok", StringComparison.Ordinal))
            throw new InvalidOperationException("Database schema or integrity does not match the current version; no upgrade was performed.");

        var actualMigrations = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId COLLATE BINARY;";
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) actualMigrations.Add(reader.GetString(0));
        }
        if (!actualMigrations.SequenceEqual(expectedMigrations, StringComparer.Ordinal))
            throw new InvalidOperationException("Database migration history does not match the current version; no upgrade was performed.");

        var lockTable = await ScalarAsync(connection,
            "SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name='__EFMigrationsLock';", token);
        if (string.Equals(lockTable, "1", StringComparison.Ordinal))
        {
            var lockRows = await ScalarAsync(connection, "SELECT COUNT(*) FROM __EFMigrationsLock;", token);
            if (!string.Equals(lockRows, "0", StringComparison.Ordinal))
                throw new InvalidOperationException("An outstanding migration lock requires separate reconciliation.");
        }

        await using var foreignKeys = connection.CreateCommand();
        foreignKeys.CommandText = "PRAGMA foreign_key_check;";
        await using var violations = await foreignKeys.ExecuteReaderAsync(token);
        if (await violations.ReadAsync(token))
            throw new InvalidOperationException("Database foreign key integrity failed.");
    }
}

public static class LocalDatabaseOptions
{
    public static string GetDatabasePath(string? localApplicationData = null)
    {
        var root = localApplicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException("Per-user local application data directory is unavailable.");
        }

        var folder = Path.Combine(root, "4Commas");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, "4commas.db");
    }

    public static string CreateConnectionString(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = true,
        DefaultTimeout = 5,
        ForeignKeys = true
    }.ToString();

    public static string CreateHostConnectionString(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWrite,
        Cache = SqliteCacheMode.Private,
        Pooling = true,
        DefaultTimeout = 5,
        ForeignKeys = true
    }.ToString();
}
