using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Snacks.MediaServer.Data;

/// <summary>
///     Lifecycle of <c>mediaserver.db</c>: initialization when the media server is enabled and
///     connection release when it is disabled. Nothing here runs while the feature is off, so a
///     transcoder-only install never gets the file. Callers serialize access
///     (<see cref="MediaServerFeature"/> single-flights enable/disable).
/// </summary>
public sealed class MediaServerDatabase
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly MediaServerPaths                       _paths;
    private readonly TimeProvider                           _clock;

    /// <summary> Creates the database lifecycle helper. </summary>
    /// <param name="contextFactory"> Factory registered by <c>AddSnacksMediaServer</c>. </param>
    /// <param name="paths"> Resolves the database location. </param>
    /// <param name="clock"> The module's clock (a re-probe is due "now" on it); the system clock when absent. </param>
    public MediaServerDatabase(IDbContextFactory<MediaServerDbContext> contextFactory, MediaServerPaths paths, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(paths);
        _contextFactory = contextFactory;
        _paths          = paths;
        _clock          = clock ?? TimeProvider.System;
    }

    /// <summary> Absolute path of the database file. </summary>
    public string DatabasePath => _paths.DatabasePath;

    /// <summary>
    ///     Brings the database to the current schema: makes the file (and its WAL and shared-memory files) readable by this
    ///     user only, clears a stale EF migration lock left by a crash during a previous (runtime) enable, applies
    ///     pending migrations, switches the file to WAL, and queues the files whose probed facts an older probe mapping got
    ///     wrong (<see cref="ReprobeForMappingAsync"/>). Per-connection pragmas come from
    ///     <see cref="MediaServerConnectionInterceptor"/>.
    /// </summary>
    /// <param name="cancellationToken"> Cancels the initialization. </param>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        RestrictFileModes(DatabasePath);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Snacks is single-instance per work directory (Program.cs holds an exclusive lock), so
        // a lock row at this point can only be a leftover from a crash mid-migration.
        try
        {
            await context.Database.ExecuteSqlRawAsync("DELETE FROM \"__EFMigrationsLock\";", cancellationToken);
        }
        catch (SqliteException) { /* table does not exist yet on a fresh database */ }

        await context.Database.MigrateAsync(cancellationToken);

        // WAL persists in the file: concurrent readers during writes, crash-safe with
        // synchronous=NORMAL (set on every connection by the interceptor).
        await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
        await ReprobeForMappingAsync(context, _clock.GetUtcNow().UtcDateTime, cancellationToken);
    }

    /// <summary>
    ///     On Unix, creates <paramref name="databasePath"/> (empty — SQLite takes a zero-length file as an empty
    ///     database) with mode 0600 before anything opens it, and narrows an existing database and its <c>-wal</c>/<c>-shm</c>
    ///     files to 0600 (SQLite gives those files the database's mode, but an existing one keeps its own). The file holds PIN
    ///     hashes, which only the file mode protects (a 4-digit PIN space is searched in minutes). Best effort: a file another
    ///     user owns (a mapped volume) is left as it is, with a warning. Nothing on Windows (per-user ACLs).
    /// </summary>
    /// <param name="databasePath"> The database file. </param>
    internal static void RestrictFileModes(string databasePath)
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            if (!File.Exists(databasePath))
            {
                try
                {
                    using var created = new FileStream(databasePath, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.ReadWrite, UnixCreateMode = OwnerOnly,
                    });
                }
                catch (IOException) when (File.Exists(databasePath))
                {
                    // Created meanwhile: narrowed below.
                }
            }
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path) && (File.GetUnixFileMode(path) & ~OwnerOnly) != 0) File.SetUnixFileMode(path, OwnerOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Media server: could not make {Path} readable by this user only: {Reason}", databasePath, ex.Message);
        }
    }

    /// <summary>
    ///     Once per <see cref="Snacks.MediaServer.Library.Probing.ProbeFactsMapper.Revision"/> (kept in SQLite's <c>user_version</c>,
    ///     which EF never uses — no migration), marks due for a probe the present video files an older mapping may have given a
    ///     wrong duration: Matroska/WebM files with subtitle tracks (an open last subtitle event stretched the container's
    ///     duration) and any video file over a day long. The library's probe worker re-probes them in the background, as after a
    ///     rescan, and the catalog's durations follow — no manual rescan.
    /// </summary>
    /// <param name="context"> An open context. </param>
    /// <param name="now"> UTC now (the probe is due at once). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    /// <returns> Files queued. </returns>
    internal static async Task<int> ReprobeForMappingAsync(MediaServerDbContext context, DateTime now, CancellationToken cancellationToken)
    {
        var applied = await context.Database.SqlQueryRaw<int>("SELECT user_version AS \"Value\" FROM pragma_user_version").SingleAsync(cancellationToken);
        if (applied >= Snacks.MediaServer.Library.Probing.ProbeFactsMapper.Revision) return 0;
        var queued = 0;
        if (applied < 2)
        {
            queued = await context.LibraryFiles
                .Where(f => f.Kind == LibraryFileKind.Video && f.ProbedAt != null && f.MissingSince == null && f.NextProbeAt == null
                            && (((f.Container == "matroska" || f.Container == "webm") && f.SubtitleStreamsJson != null && f.SubtitleStreamsJson != "[]")
                                || f.DurationSeconds > 86_400))
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.NextProbeAt, now).SetProperty(f => f.ProbeAttempts, 0), cancellationToken);
        }
        // A pragma takes no parameters; the value is a constant of this assembly.
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA user_version = " + Snacks.MediaServer.Library.Probing.ProbeFactsMapper.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
        if (queued > 0)
            Log.Information("Media server: probing {Count} video files again (their durations now come from the video and audio streams)", queued);
        return queued;
    }

    /// <summary> Size of the database including its WAL, or <see langword="null"/> when it does not exist. </summary>
    public long? GetSizeBytes()
    {
        try
        {
            var db = new FileInfo(DatabasePath);
            if (!db.Exists) return null;
            var wal = new FileInfo(DatabasePath + "-wal");
            return db.Length + (wal.Exists ? wal.Length : 0);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary> Test hook: called as <see cref="ReleaseConnections"/> starts. Null in production. </summary>
    internal Action? ConnectionsReleasing { get; set; }

    /// <summary>
    ///     Closes idle pooled connections to the database (after disable), so the file is not held
    ///     open by a feature that is off. <see cref="MediaServerFeature"/> calls it only once no worker run is left.
    /// </summary>
    public void ReleaseConnections()
    {
        ConnectionsReleasing?.Invoke();
        try
        {
            using var connection = new SqliteConnection(_paths.ConnectionString);
            SqliteConnection.ClearPool(connection);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Media server: clearing the connection pool failed");
        }
    }
}
