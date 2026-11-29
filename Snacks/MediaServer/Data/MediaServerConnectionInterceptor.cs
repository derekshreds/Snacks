using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Snacks.MediaServer.Data;

/// <summary>
///     Applies the per-connection SQLite settings mediaserver.db relies on to <b>every</b> opened
///     connection (pooled connections included): <c>foreign_keys=ON</c> so the explicit delete
///     behaviours (Restrict / SET NULL / Cascade) are enforced, <c>synchronous=NORMAL</c> (safe
///     with WAL, and per-connection — a one-off pragma would reach only one pooled connection),
///     and <c>busy_timeout=5000</c> so concurrent writers wait instead of failing with SQLITE_BUSY.
///     <c>journal_mode=WAL</c> is persistent in the file and is set once at initialization.
///     <para>A connection that opens inside a transaction its last user left open is logged at
///     Error, naming the database, before the pragmas run; their failure ("Safety level may not be changed inside a transaction")
///     still propagates — the open never goes on inside someone else's transaction.</para>
/// </summary>
public sealed class MediaServerConnectionInterceptor : DbConnectionInterceptor
{
    /// <summary> The pragmas executed on every connection open. </summary>
    public const string ConnectionPragmas =
        "PRAGMA foreign_keys=ON; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";

    /// <inheritdoc/>
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ReportOpenTransaction(connection);
        using var command = connection.CreateCommand();
        command.CommandText = ConnectionPragmas;
        command.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        ReportOpenTransaction(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = ConnectionPragmas;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    ///     Logs at Error when <paramref name="connection"/> opened inside a transaction (SQLite
    ///     autocommit off): its native handle came back from the pool with its last user's transaction still open — a pooled handle shared
    ///     by two live connections, or a transaction a caller never ended. It does not throw and does not stop the open: the pragmas
    ///     that follow fail there, and that failure propagates to the caller.
    /// </summary>
    /// <param name="connection"> The connection just opened. </param>
    internal static void ReportOpenTransaction(DbConnection connection)
    {
        if (connection is SqliteConnection { Handle: { IsInvalid: false } handle } sqlite && SQLitePCL.raw.sqlite3_get_autocommit(handle) == 0)
            Log.Error("Media server: a connection to {DataSource} was opened inside a transaction its last user left open; its settings cannot be applied",
                      sqlite.DataSource);
    }
}
