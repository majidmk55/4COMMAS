using System.Text;
using System.Globalization;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence.Tests;

public sealed class DatabaseBackupServiceTests
{
    [Fact]
    public void Retention_keeps_rolling_daily_and_monthly_snapshots_and_deletes_expired_or_invalid_files()
    {
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var paths = new List<string>();
        for (var day = 0; day < 400; day++)
        {
            var timestamp = now.AddDays(-day);
            paths.Add($"4commas-{timestamp.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff'Z'", CultureInfo.InvariantCulture)}.4cbak");
            paths.Add($"4commas-{timestamp.AddMinutes(-1).UtcDateTime.ToString("yyyyMMdd-HHmmss-fff'Z'", CultureInfo.InvariantCulture)}.4cbak");
        }
        paths.Add("unrelated.4cbak");
        paths.Add("4commas-invalid-date.4cbak");
        var futureSnapshot = $"4commas-{now.AddDays(2).UtcDateTime.ToString("yyyyMMdd-HHmmss-fff'Z'", CultureInfo.InvariantCulture)}.4cbak";
        paths.Add(futureSnapshot);

        var deleted = BackupRetentionPolicy.SelectForDeletion(paths, now);
        var kept = paths.Except(deleted).ToArray();

        Assert.Contains(paths[0], kept);
        Assert.Contains(paths[1], kept);
        Assert.Contains(paths[2], kept);
        Assert.DoesNotContain("unrelated.4cbak", deleted);
        Assert.DoesNotContain("4commas-invalid-date.4cbak", deleted);
        var latestNovember = paths.Where(path => path.Contains("202511", StringComparison.Ordinal)).Max(StringComparer.Ordinal)!;
        var oldestOctober = paths.Where(path => path.Contains("202510", StringComparison.Ordinal)).Max(StringComparer.Ordinal)!;
        Assert.Contains(latestNovember, kept);
        Assert.DoesNotContain(oldestOctober, kept);
        Assert.Contains(futureSnapshot, kept);
    }

    [Fact]
    public async Task Backup_is_dpapi_encrypted_and_restores_to_a_new_verified_copy()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"4commas-backup-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "live.db");
        var restorePath = Path.Combine(root, "restored.db");
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateConnectionString(databasePath))
            .Options;
        var factory = new TestDbContextFactory(options);

        try
        {
            await using (var context = await factory.CreateDbContextAsync())
            {
                await context.Database.MigrateAsync();
            }

            var store = new DurableIntentStore(factory);
            await store.PersistBeforeDispatchAsync(OrderIntent.Create(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BTCUSDT", OrderIntentKind.Entry, 25m,
                RequestedAmountUnit.QuoteNotional,
                new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero), "backup-fixture-key"));

            var service = new DatabaseBackupService(databasePath, Path.Combine(root, "backups"));
            var backup = await service.CreateBackupAsync();
            var encrypted = await File.ReadAllBytesAsync(backup.Path);

            Assert.StartsWith("4COMMAS-BACKUP-v1\n", Encoding.ASCII.GetString(encrypted));
            Assert.DoesNotContain(Encoding.ASCII.GetBytes("SQLite format 3"), encrypted);

            await service.RestoreToNewFileAsync(backup.Path, restorePath);

            var restoredConnection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = restorePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await using (restoredConnection)
            {
                await restoredConnection.OpenAsync();
                await using var command = restoredConnection.CreateCommand();
                command.CommandText = "SELECT count(*) FROM order_intents;";
                Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreToNewFileAsync(backup.Path, databasePath));
            Assert.DoesNotContain(Directory.GetFiles(Path.Combine(root, "backups")), path =>
                path.Contains(".sqlite.tmp", StringComparison.Ordinal) || path.EndsWith(".partial", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Two_consecutive_backup_failures_block_new_risk_and_success_clears_failure_state()
    {
        var health = new BackupHealthState();
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

        Assert.False(health.Snapshot(now).CanIncreaseRisk);
        health.RecordSuccess(now);
        Assert.True(health.Snapshot(now).CanIncreaseRisk);
        health.RecordFailure("BACKUP_FAILED");
        Assert.True(health.Snapshot(now.AddMinutes(5)).CanIncreaseRisk);
        health.RecordFailure("BACKUP_FAILED");
        Assert.False(health.Snapshot(now.AddMinutes(10)).CanIncreaseRisk);
        health.RecordSuccess(now.AddMinutes(11));
        Assert.True(health.Snapshot(now.AddMinutes(11)).CanIncreaseRisk);
        Assert.Equal(0, health.Snapshot(now.AddMinutes(11)).ConsecutiveFailures);
    }

    private sealed class TestDbContextFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TradingDbContext(options));
    }
}
