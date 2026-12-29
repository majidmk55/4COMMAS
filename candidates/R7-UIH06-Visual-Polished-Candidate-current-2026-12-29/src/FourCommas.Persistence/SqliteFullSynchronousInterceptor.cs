using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FourCommas.Persistence;

public sealed class SqliteFullSynchronousInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        SetAndVerifyFullSynchronous(connection);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await SetAndVerifyFullSynchronousAsync(connection, cancellationToken);
    }

    private static void SetAndVerifyFullSynchronous(DbConnection connection)
    {
        if (connection is not SqliteConnection sqlite)
            throw new InvalidOperationException("The Host database connection must be SQLite.");

        using var command = sqlite.CreateCommand();
        command.CommandText = "PRAGMA synchronous=FULL;";
        _ = command.ExecuteNonQuery();
        command.CommandText = "PRAGMA synchronous;";
        if (Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 2)
            throw new InvalidOperationException("SQLite synchronous mode is not FULL.");
    }

    private static async Task SetAndVerifyFullSynchronousAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        if (connection is not SqliteConnection sqlite)
            throw new InvalidOperationException("The Host database connection must be SQLite.");

        await using var command = sqlite.CreateCommand();
        command.CommandText = "PRAGMA synchronous=FULL;";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "PRAGMA synchronous;";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) != 2)
            throw new InvalidOperationException("SQLite synchronous mode is not FULL.");
    }
}