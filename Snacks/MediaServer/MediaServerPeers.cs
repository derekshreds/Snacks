using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Realtime;

namespace Snacks.MediaServer;

/// <summary>
///     Module services that depend on the very service that reads them — one facade for this direction (module →
///     module), each resolved on its first use, instead of an <see cref="IServiceProvider"/> held by each reader:
///     <list type="bullet">
///         <item><see cref="Jobs"/>: the resume-frame handler drops replaced frames through the media-job service, which takes
///         every handler in its constructor.</item>
///         <item><see cref="Backfills"/>: the media-job service asks its idle-work suppliers, which enqueue through it.</item>
///         <item><see cref="SourceTokens"/>: placement names a node's refused media-source reads; the token table
///         depends on more of the module than placement does.</item>
///     </list>
///     A resolution that fails is tried again at the next read (as each reader did before); one that succeeds is kept.
/// </summary>
public sealed class MediaServerPeers
{
    private readonly Lazy<MediaJobService?> _jobs;
    private readonly Lazy<IReadOnlyList<IMediaJobBackfill>> _backfills;
    private readonly Lazy<ClusterMediaSourceTokens?> _sourceTokens;

    /// <summary> Creates the facade (DI); resolves nothing yet. </summary>
    /// <param name="services"> The root service provider. </param>
    public MediaServerPeers(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _jobs         = new Lazy<MediaJobService?>(services.GetService<MediaJobService>, LazyThreadSafetyMode.PublicationOnly);
        _backfills    = new Lazy<IReadOnlyList<IMediaJobBackfill>>(() => services.GetServices<IMediaJobBackfill>().ToList(), LazyThreadSafetyMode.PublicationOnly);
        _sourceTokens = new Lazy<ClusterMediaSourceTokens?>(services.GetService<ClusterMediaSourceTokens>, LazyThreadSafetyMode.PublicationOnly);
    }

    /// <summary> The media-job service, or null where the host has none. </summary>
    public MediaJobService? Jobs => _jobs.Value;

    /// <summary> The idle-work suppliers of the media-job service (none where the host registers none). </summary>
    public IReadOnlyList<IMediaJobBackfill> Backfills => _backfills.Value;

    /// <summary> The media-source token table, or null where the host has none. </summary>
    public ClusterMediaSourceTokens? SourceTokens => _sourceTokens.Value;
}
