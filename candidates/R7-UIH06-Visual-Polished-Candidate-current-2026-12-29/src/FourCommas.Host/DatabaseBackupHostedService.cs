using FourCommas.Persistence;

namespace FourCommas.Host;

public sealed class DatabaseBackupHostedService(
    BackupHealthState healthState,
    ILogger<DatabaseBackupHostedService> logger,
    IConfiguration configuration,
    IHostEnvironment environment) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var configuredRoot = environment.IsDevelopment() ? configuration["LocalDataRoot"] : null;
        var root = string.IsNullOrWhiteSpace(configuredRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : configuredRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            healthState.RecordFailure("BACKUP_ROOT_UNAVAILABLE");
            logger.LogError("Local backup health failure: {FailureCode}", "BACKUP_ROOT_UNAVAILABLE");
            return;
        }

        var databasePath = LocalDatabaseOptions.GetDatabasePath(root);
        var backupDirectory = Path.Combine(root, "4Commas", "Backups");
        var backupService = new DatabaseBackupService(databasePath, backupDirectory);

        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var artifact = await backupService.CreateBackupAsync(stoppingToken);
                BackupRetentionPolicy.Prune(backupDirectory, DateTimeOffset.UtcNow);
                healthState.RecordSuccess(artifact.CreatedAtUtc);
                logger.LogInformation("Local backup completed; artifact hash {ArtifactHash}", artifact.Sha256);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                healthState.RecordFailure("BACKUP_WRITE_OR_ENCRYPTION_FAILED");
                logger.LogWarning("Local backup failed: {FailureCode}", "BACKUP_WRITE_OR_ENCRYPTION_FAILED");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken))
            {
                break;
            }
        }
        while (!stoppingToken.IsCancellationRequested);
    }
}
