using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.Services;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Builds the administrator's view of the media server (<c>GET /api/media-server/status</c>, the
///     Settings tab and the overview page). Never creates the database or storage directories:
///     while the feature is off it only inspects what already exists.
/// </summary>
public sealed class MediaServerStatusService
{
    private readonly MediaServerFeature                      _feature;
    private readonly MediaServerSettingsStore                _settings;
    private readonly MediaServerPaths                        _paths;
    private readonly MediaServerDatabase                     _database;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly AuthService                             _adminAuth;

    /// <summary> Creates the service. </summary>
    public MediaServerStatusService(
        MediaServerFeature                      feature,
        MediaServerSettingsStore                settings,
        MediaServerPaths                        paths,
        MediaServerDatabase                     database,
        IDbContextFactory<MediaServerDbContext> contextFactory,
        AuthService                             adminAuth)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(adminAuth);
        _feature        = feature;
        _settings       = settings;
        _paths          = paths;
        _database       = database;
        _contextFactory = contextFactory;
        _adminAuth      = adminAuth;
    }

    /// <summary> Current status snapshot (database counts only while enabled). </summary>
    /// <param name="cancellationToken"> Request-aborted token. </param>
    public async Task<MediaServerStatus> GetAsync(CancellationToken cancellationToken = default)
    {
        var settings  = _settings.Current;
        var state     = _feature.State;
        var nodeRole  = _feature.IsNodeRole;
        var authOn    = _adminAuth.IsAuthRequired();
        var dbSize    = _database.GetSizeBytes();

        var metadataPath = _paths.ResolveMetadataPath(settings);
        var cachePath    = _paths.ResolveTranscodeCachePath(settings);

        MediaServerStatus.CountsInfo? counts = null;
        if (state == MediaServerState.On)
        {
            try
            {
                await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
                counts = new MediaServerStatus.CountsInfo
                {
                    Libraries    = await db.Libraries.CountAsync(cancellationToken),
                    CatalogItems = await db.CatalogItems.CountAsync(cancellationToken),
                    Files        = await db.LibraryFiles.CountAsync(cancellationToken),
                    Players      = await db.PlayerUsers.CountAsync(cancellationToken),
                    Devices      = await db.PlayerDevices.CountAsync(d => d.RevokedAt == null, cancellationToken),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Media server: could not read counts for the status view");
            }
        }

        return new MediaServerStatus
        {
            State             = state.ToString().ToLowerInvariant(),
            Enabled           = state == MediaServerState.On,
            ConfiguredEnabled = settings.Enabled,
            NodeRole          = nodeRole,
            Reason            = Reason(state, settings.Enabled, nodeRole),
            Error             = _feature.LastError,
            AdminAuthEnabled  = authOn,
            RemotePlayers     = new MediaServerStatus.RemotePlayersInfo
            {
                Setting   = settings.AllowRemotePlayers,
                Effective = settings.AllowRemotePlayers && authOn,
            },
            Database = new MediaServerStatus.DatabaseInfo
            {
                Path      = _database.DatabasePath,
                Exists    = dbSize != null,
                SizeBytes = dbSize,
            },
            Storage = new MediaServerStatus.StorageInfo
            {
                Metadata       = StorageEntry(MediaServerStorage.Inspect(metadataPath), string.IsNullOrWhiteSpace(settings.MetadataPath)),
                TranscodeCache = StorageEntry(MediaServerStorage.Inspect(cachePath), string.IsNullOrWhiteSpace(settings.TranscodeCachePath)),
            },
            Counts = counts,
        };
    }

    private static string? Reason(MediaServerState state, bool configured, bool nodeRole)
    {
        if (nodeRole)                         return "node_role";
        if (!configured)                      return "disabled";
        if (state == MediaServerState.Error)    return "error";
        if (state == MediaServerState.Starting) return "starting";
        return null;
    }

    private static MediaServerStatus.StorageEntryInfo StorageEntry(StorageCheck check, bool isDefault) => new()
    {
        Path      = check.Path,
        IsDefault = isDefault,
        Exists    = check.Exists,
        Writable  = check.Writable,
        Error     = check.Error,
    };
}

/// <summary> Wire shape of the media-server status (camelCase JSON). </summary>
public sealed class MediaServerStatus
{
    /// <summary> <c>off</c> | <c>starting</c> | <c>on</c> | <c>error</c>. </summary>
    public required string State { get; init; }

    /// <summary> Whether the media server is running. </summary>
    public required bool Enabled { get; init; }

    /// <summary> The <c>enabled</c> setting (file + environment). </summary>
    public required bool ConfiguredEnabled { get; init; }

    /// <summary> Whether this instance is a cluster worker node (media server forced off). </summary>
    public required bool NodeRole { get; init; }

    /// <summary> Why it is not running: <c>disabled</c> | <c>node_role</c> | <c>error</c> | <c>starting</c>; <see langword="null"/> when on. </summary>
    public string? Reason { get; init; }

    /// <summary> Last enable failure. </summary>
    public string? Error { get; init; }

    /// <summary> Whether control-panel sign-in is enabled (needed for remote players and parental controls). </summary>
    public required bool AdminAuthEnabled { get; init; }

    /// <summary> Remote player access. </summary>
    public required RemotePlayersInfo RemotePlayers { get; init; }

    /// <summary> Database file. </summary>
    public required DatabaseInfo Database { get; init; }

    /// <summary> Storage directories. </summary>
    public required StorageInfo Storage { get; init; }

    /// <summary> Row counts (only while enabled). </summary>
    public CountsInfo? Counts { get; init; }

    /// <summary> Remote player access. </summary>
    public sealed class RemotePlayersInfo
    {
        /// <summary> The <c>allowRemotePlayers</c> setting. </summary>
        public required bool Setting { get; init; }

        /// <summary> Whether remote players are actually admitted (setting on and sign-in enabled). </summary>
        public required bool Effective { get; init; }
    }

    /// <summary> Database file. </summary>
    public sealed class DatabaseInfo
    {
        /// <summary> Absolute path of mediaserver.db. </summary>
        public required string Path { get; init; }

        /// <summary> Whether the file exists. </summary>
        public required bool Exists { get; init; }

        /// <summary> Size including the WAL, in bytes. </summary>
        public long? SizeBytes { get; init; }
    }

    /// <summary> Storage directories. </summary>
    public sealed class StorageInfo
    {
        /// <summary> Persistent metadata store. </summary>
        public required StorageEntryInfo Metadata { get; init; }

        /// <summary> Transcode segment cache. </summary>
        public required StorageEntryInfo TranscodeCache { get; init; }
    }

    /// <summary> One storage directory. </summary>
    public sealed class StorageEntryInfo
    {
        /// <summary> Resolved absolute path. </summary>
        public required string Path { get; init; }

        /// <summary> Whether the default location is used. </summary>
        public required bool IsDefault { get; init; }

        /// <summary> Whether the directory exists. </summary>
        public required bool Exists { get; init; }

        /// <summary> Whether it is writable; <see langword="null"/> when it does not exist yet. </summary>
        public bool? Writable { get; init; }

        /// <summary> Why it is unusable. </summary>
        public string? Error { get; init; }
    }

    /// <summary> Row counts. </summary>
    public sealed class CountsInfo
    {
        /// <summary> Libraries. </summary>
        public required int Libraries { get; init; }

        /// <summary> Catalog items (all types). </summary>
        public required int CatalogItems { get; init; }

        /// <summary> Indexed files. </summary>
        public required int Files { get; init; }

        /// <summary> Player accounts. </summary>
        public required int Players { get; init; }

        /// <summary> Signed-in (not revoked) devices. </summary>
        public required int Devices { get; init; }
    }
}
