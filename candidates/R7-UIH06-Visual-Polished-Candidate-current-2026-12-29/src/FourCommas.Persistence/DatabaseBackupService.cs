using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FourCommas.Persistence;

public sealed record BackupArtifact(string Path, string Sha256, DateTimeOffset CreatedAtUtc);

/// <summary>Creates current-user DPAPI-encrypted SQLite snapshots and restores only to a new file.</summary>
public sealed class DatabaseBackupService(string liveDatabasePath, string backupDirectory)
{
    private static readonly byte[] Header = Encoding.ASCII.GetBytes("4COMMAS-BACKUP-v1\n");
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("4COMMAS|local-backup|v1");
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<BackupArtifact> CreateBackupAsync(CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        await gate.WaitAsync(cancellationToken);
        string? plaintextPath = null;
        string? encryptedPartialPath = null;
        byte[]? plaintext = null;
        byte[]? protectedBytes = null;
        try
        {
            if (!File.Exists(liveDatabasePath))
            {
                throw new FileNotFoundException("The local trading journal database is missing.", liveDatabasePath);
            }

            Directory.CreateDirectory(backupDirectory);
            var createdAt = DateTimeOffset.UtcNow;
            var name = $"4commas-{createdAt.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff'Z'", CultureInfo.InvariantCulture)}.4cbak";
            var finalPath = Path.Combine(backupDirectory, name);
            plaintextPath = Path.Combine(backupDirectory, $".{name}.{Guid.NewGuid():N}.sqlite.tmp");
            encryptedPartialPath = finalPath + ".partial";

            await CopyConsistentSnapshotAsync(plaintextPath, cancellationToken);
            plaintext = await File.ReadAllBytesAsync(plaintextPath, cancellationToken);
            protectedBytes = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser)
                : throw new PlatformNotSupportedException("Local backup encryption uses Windows DPAPI CurrentUser.");
            await WriteEncryptedArtifactAsync(encryptedPartialPath, protectedBytes, cancellationToken);
            File.Move(encryptedPartialPath, finalPath, overwrite: false);

            var digest = Convert.ToHexString(SHA256.HashData(protectedBytes));
            return new BackupArtifact(finalPath, digest, createdAt);
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
            DeleteIfExists(plaintextPath);
            DeleteIfExists(encryptedPartialPath);
            gate.Release();
        }
    }

    public async Task RestoreToNewFileAsync(string backupPath, string newDatabasePath, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (Path.GetFullPath(newDatabasePath).Equals(Path.GetFullPath(liveDatabasePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Restore must target a separate file and never overwrite the live database.");
        }

        if (File.Exists(newDatabasePath))
        {
            throw new IOException("Restore target already exists; choose a new, empty path.");
        }

        byte[]? protectedBytes = null;
        byte[]? plaintext = null;
        byte[]? encryptedPayload = null;
        string? restorePartialPath = null;
        try
        {
            protectedBytes = await File.ReadAllBytesAsync(backupPath, cancellationToken);
            if (protectedBytes.Length <= Header.Length || !protectedBytes.AsSpan(0, Header.Length).SequenceEqual(Header))
            {
                throw new InvalidDataException("Backup format/version header is invalid.");
            }

            encryptedPayload = protectedBytes.AsSpan(Header.Length).ToArray();
            plaintext = OperatingSystem.IsWindows()
                ? ProtectedData.Unprotect(encryptedPayload, Entropy, DataProtectionScope.CurrentUser)
                : throw new PlatformNotSupportedException("Local backup decryption uses Windows DPAPI CurrentUser.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(newDatabasePath))!);
            restorePartialPath = newDatabasePath + $".{Guid.NewGuid():N}.restore.tmp";
            await File.WriteAllBytesAsync(restorePartialPath, plaintext, cancellationToken);
            await VerifySqliteIntegrityAsync(restorePartialPath, cancellationToken);
            File.Move(restorePartialPath, newDatabasePath, overwrite: false);
        }
        finally
        {
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (encryptedPayload is not null) CryptographicOperations.ZeroMemory(encryptedPayload);
            DeleteIfExists(restorePartialPath);
        }
    }

    private async Task CopyConsistentSnapshotAsync(string destinationPath, CancellationToken cancellationToken)
    {
        var sourceBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = liveDatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };
        var destinationBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };

        await using var source = new SqliteConnection(sourceBuilder.ToString());
        await using var destination = new SqliteConnection(destinationBuilder.ToString());
        await source.OpenAsync(cancellationToken);
        await destination.OpenAsync(cancellationToken);
        source.BackupDatabase(destination);
        await VerifySqliteIntegrityAsync(destinationPath, cancellationToken);
    }

    private static async Task VerifySqliteIntegrityAsync(string path, CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        var result = (string?)await command.ExecuteScalarAsync(cancellationToken);
        if (!string.Equals(result, "ok", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"SQLite integrity check failed: {result ?? "no result"}.");
        }
    }

    private static async Task WriteEncryptedArtifactAsync(string path, byte[] protectedBytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(Header, cancellationToken);
        await stream.WriteAsync(protectedBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static void DeleteIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            {
                if (File.Exists(candidate)) File.Delete(candidate);
            }
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Local backup encryption uses Windows DPAPI CurrentUser.");
        }
    }
}
