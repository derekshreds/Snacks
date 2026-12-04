using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Playback sessions for the control panel (<c>/api/media-server/sessions</c>): what plays right now and the
///     administrator's "end playback". The control panel's "Now playing" page reads it once, then again while sessions
///     exist and the page is visible (every 2 s), and whenever <see cref="MediaPlaybackStatusBroadcaster"/> says sessions
///     started or ended. Answers <c>404 server_disabled</c> while the media server is off.
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/sessions")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaSessionsController : ControllerBase
{
    private readonly PlaybackSessionManager _sessions;
    private readonly PlaybackEncoderRegistry _encoders;
    private readonly PlaybackAdmissionController _admission;
    private readonly Realtime.ClusterChunkPlacement? _placement;
    private readonly Realtime.ClusterMediaSourceTokens? _tokens;
    private readonly IDbContextFactory<MediaServerDbContext>? _contexts;
    private readonly Playback.Music.MusicListeningTracker? _music;

    /// <summary> Creates the controller. </summary>
    /// <param name="sessions"> Playback sessions. </param>
    /// <param name="encoders"> Encode speeds (expected speed of each rung). </param>
    /// <param name="admission"> Admission budgets (each session's share). </param>
    /// <param name="placement"> Cluster chunk placement (the node mix); absent in hosts composed without the Realtime area. </param>
    /// <param name="tokens"> Media-source tokens (live count, bytes served per node); absent likewise. </param>
    /// <param name="contexts"> mediaserver.db (the sessions' profile names); absent → no names. </param>
    /// <param name="music"> What devices stream of the music library (music has no playback session); absent → none listed. </param>
    public MediaSessionsController(PlaybackSessionManager sessions, PlaybackEncoderRegistry encoders, PlaybackAdmissionController admission,
                                   Realtime.ClusterChunkPlacement? placement = null, Realtime.ClusterMediaSourceTokens? tokens = null,
                                   IDbContextFactory<MediaServerDbContext>? contexts = null, Playback.Music.MusicListeningTracker? music = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(encoders);
        ArgumentNullException.ThrowIfNull(admission);
        _sessions  = sessions;
        _encoders  = encoders;
        _admission = admission;
        _placement = placement;
        _tokens    = tokens;
        _contexts  = contexts;
        _music     = music;
    }

    /// <summary>
    ///     <c>{ items: [AdminSessionView], created, ended, admission, engine, cluster }</c>: every live session, oldest first
    ///     (who, what, method, position, and what the engine does for it: plan, ladder with each rung's encoder, pipeline, tone
    ///     mapper, burn-in and expected speed, the active variant, measured chunk speed, admission share, and which
    ///     producers made its transcoded segments), the counts since the server started, the admission budgets with what is
    ///     reserved, the playback engine's snapshot (jobs with where each chunk runs, slots, queue, cache, counters, producers)
    ///     and the cluster's playback placement (this server and every node that accepts playback chunks: state, slots,
    ///     source route; live media-source tokens). <c>cluster</c> is null in a host without cluster placement. Each item
    ///     adds <c>profileName</c>, <c>itemType</c>, an episode's <c>showTitle</c>/<c>seasonNumber</c>/<c>episodeNumber</c>,
    ///     <c>durationSeconds</c> and <c>readyAheadSeconds</c>; the names are one indexed read (two while an episode plays), made
    ///     only while sessions exist (an idle poll touches no database).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List()
    {
        var engine = _sessions.Engine.GetMetrics();
        var sets = engine.Sets.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var live = _sessions.All();
        var listening = _music?.Snapshot() ?? [];
        var names = await ProfileNamesAsync(live.Select(s => s.UserId).Concat(listening.Select(m => m.UserId)).Distinct().ToArray(), HttpContext.RequestAborted);
        var devices = await DeviceNamesAsync(listening.Select(m => m.DeviceId).Distinct().ToArray(), HttpContext.RequestAborted);
        var tracks = await TracksAsync(listening.Select(m => m.ItemId).Distinct().ToArray(), HttpContext.RequestAborted);
        var music = listening.Select(m =>
        {
            var track = tracks.GetValueOrDefault(m.ItemId);
            return m with
            {
                Title = track.Title ?? m.Title, Artist = track.Artist ?? m.Artist, Album = track.Album ?? m.Album,
                ProfileName = names.GetValueOrDefault(m.UserId), DeviceName = devices.GetValueOrDefault(m.DeviceId),
            };
        }).ToList();
        var episodes = await EpisodesAsync(live.Where(s => s.Item.Type == CatalogItemType.Episode).Select(s => s.Item.Id).Distinct().ToArray(),
                                           HttpContext.RequestAborted);
        var items = live.Select(s =>
        {
            var view = View(s, sets, engine.Jobs) with { ProfileName = names.GetValueOrDefault(s.UserId) };
            return episodes.TryGetValue(s.Item.Id, out var e) ? view with { ShowTitle = e.Show, SeasonNumber = e.Season, EpisodeNumber = e.Episode } : view;
        }).ToList();
        var (created, ended) = _sessions.Totals;
        var budget = _admission.Budget;
        var admission = new
        {
            throughputShare     = budget.ThroughputShare,
            egressBitsPerSecond = budget.EgressBitsPerSecond,
            cacheBytes          = budget.CacheBytes,
            reserved            = _admission.Snapshot(),
        };
        // Progress saves that failed without ending their session (answered 200 stored: false).
        return Ok(new { items, music, created, ended, progressSaveFailures = _sessions.ProgressSaveFailures, admission, engine, cluster = Cluster() });
    }

    /// <summary> Title, artist and album of the tracks devices stream; one read, only while music streams. </summary>
    private async Task<IReadOnlyDictionary<int, (string? Title, string? Artist, string? Album)>> TracksAsync(int[] itemIds, CancellationToken cancellationToken)
    {
        if (itemIds.Length == 0 || _contexts == null) return new Dictionary<int, (string?, string?, string?)>();
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var rows = await (from track in db.CatalogItems.AsNoTracking()
                          where itemIds.Contains(track.Id)
                          join album in db.CatalogItems.AsNoTracking() on track.ParentId equals album.Id into albums
                          from album in albums.DefaultIfEmpty()
                          join artist in db.CatalogItems.AsNoTracking() on track.GrandparentId equals artist.Id into artists
                          from artist in artists.DefaultIfEmpty()
                          select new { track.Id, track.Title, track.ArtistName, Album = album == null ? null : album.Title, Artist = artist == null ? null : artist.Title })
                         .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id, r => ((string?)r.Title, r.ArtistName ?? r.Artist, r.Album));
    }

    /// <summary> Device names of <paramref name="deviceIds"/> (music streams); empty without any or a database. </summary>
    private async Task<IReadOnlyDictionary<int, string>> DeviceNamesAsync(int[] deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Length == 0 || _contexts == null) return new Dictionary<int, string>();
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.PlayerDevices.AsNoTracking().Where(d => deviceIds.Contains(d.Id)).Select(d => new { d.Id, d.Name }).ToListAsync(cancellationToken);
        return rows.ToDictionary(d => d.Id, d => d.Name);
    }

    /// <summary> Display names (else usernames) of <paramref name="userIds"/>; empty without sessions or a database. </summary>
    private async Task<IReadOnlyDictionary<int, string>> ProfileNamesAsync(int[] userIds, CancellationToken cancellationToken)
    {
        if (userIds.Length == 0 || _contexts == null) return new Dictionary<int, string>();
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.PlayerUsers.AsNoTracking().Where(u => userIds.Contains(u.Id))
                           .Select(u => new { u.Id, u.DisplayName, u.Username }).ToListAsync(cancellationToken);
        return rows.ToDictionary(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName);
    }

    /// <summary> Show, season and number of the episodes among the sessions; one read, only when an episode plays. </summary>
    private async Task<IReadOnlyDictionary<int, (string? Show, int? Season, int? Episode)>> EpisodesAsync(int[] itemIds, CancellationToken cancellationToken)
    {
        if (itemIds.Length == 0 || _contexts == null) return new Dictionary<int, (string?, int?, int?)>();
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var rows = await (from item in db.CatalogItems.AsNoTracking()
                          where itemIds.Contains(item.Id)
                          join show in db.CatalogItems.AsNoTracking() on item.GrandparentId equals show.Id into shows
                          from show in shows.DefaultIfEmpty()
                          select new { item.Id, item.ParentIndex, item.Index, Show = show == null ? null : show.Title }).ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id, r => ((string?)r.Show, r.ParentIndex, r.Index));
    }

    /// <summary> The cluster's playback placement with the media-source token figures; null without placement. </summary>
    private Realtime.ClusterPlaybackView? Cluster()
    {
        if (_placement == null) return null;
        var view = _placement.Describe();
        if (_tokens == null) return view;
        var egress = _tokens.Egress;
        return view with
        {
            MediaSourceTokens = _tokens.Count,
            MediaSourceBytes  = egress.TotalBytes,
            Nodes             = view.Nodes.Select(n => n with { SourceBytes = egress.BytesFor(n.NodeId) }).ToList(),
        };
    }

    /// <summary>
    ///     A session's producers — its stream set's tally per producer, device and encoder, plus the chunks of the session
    ///     each runs now (a producer with a running chunk and no segment yet is listed with 0 segments).
    /// </summary>
    internal static List<AdminProducerView> Producers(PlaybackStreamSetInfo? set, IReadOnlyList<PlaybackJobInfo> jobs)
    {
        if (set == null) return [];
        var running = jobs.Where(j => j.Owner == set.Owner && j.Status == "running" && j.Producer != null)
                          .GroupBy(j => new PlaybackProducerKey(j.Producer!, j.NodeId, j.Device, j.Encoder))
                          .ToDictionary(g => g.Key, g => g.Count());
        var total = set.Producers.Sum(p => p.Segments);
        var listed = set.Producers.Select(p => new AdminProducerView(p.Key.Producer, p.Key.NodeId, p.Key.Device, p.Key.Encoder, p.Segments,
                                                                    total == 0 ? 0 : Math.Round(p.Segments / (double)total, 3), running.GetValueOrDefault(p.Key)))
                                  .ToList();
        foreach (var (key, count) in running)
            if (!set.Producers.Any(p => p.Key == key)) listed.Add(new AdminProducerView(key.Producer, key.NodeId, key.Device, key.Encoder, 0, 0, count));
        return listed;
    }

    /// <summary>
    ///     "Re-test encoders" — forgets every playback encoder self-test and tone-mapper
    ///     validation of this ffmpeg build and runs them (with the micro-benchmark) again in the background; <c>202</c>
    ///     <c>{forgotten}</c>. A failure that may pass on another try (the encoder busy, a timeout) also runs again by itself
    ///     after an hour and at every media server start.
    /// </summary>
    [HttpPost("/api/media-server/encoders/retest")]
    public IActionResult RetestEncoders() => StatusCode(StatusCodes.Status202Accepted, new { forgotten = _encoders.Retest() });

    /// <summary> One session's admin view, with what the engine does for it and its producers. </summary>
    private AdminSessionView View(PlaybackSession s, IReadOnlyDictionary<string, PlaybackStreamSetInfo> sets, IReadOnlyList<PlaybackJobInfo> jobs)
    {
        var playback = s.Playback;
        var decision = playback.Decision;
        var direct = playback.Method == PlaybackMethod.DirectPlay;
        var sourceClass = PlaybackEncoderRegistry.SourceClassOf(playback.Source);
        var source = playback.Source;
        // Direct Play serves the file itself: one "orig" entry, as the session view lists it.
        var variants = direct || decision.Variants.Count == 0
            ? [new AdminVariantView(PlaybackDecider.OriginalVariantId, source.DisplayWidth ?? 0, source.DisplayHeight ?? 0, source.Bitrate ?? 0,
                                    PlaybackDecider.Normalize(source.VideoCodec), Math.Round(source.FrameRate ?? 0, 3), null, "direct", null, null, null, null, null)]
            : decision.Variants.Select(v => Variant(v, sourceClass)).ToList();
        PlaybackStreamSetInfo? set = null;
        if (playback.Set is { } open) sets.TryGetValue(open.Id, out set);
        var active = direct ? PlaybackDecider.OriginalVariantId : set?.ActiveVideoVariantId;
        var shown = variants.FirstOrDefault(v => v.Id == active) ?? variants.FirstOrDefault();
        var rungs = decision.Rungs;
        return new AdminSessionView
        {
            SessionId        = s.Id,
            UserId           = s.UserId,
            DeviceId         = s.DeviceId,
            DeviceName       = s.DeviceName,
            ItemId           = s.Item.Id,
            Title            = s.Item.Title,
            VersionId        = playback.File.Id,
            Method           = PlaybackNames.Method(playback.Method),
            TranscodeReason  = decision.Reason,
            PositionSeconds  = Math.Round(s.Position, 3),
            StartedAt        = s.StartedAt,
            ExpiresAt        = s.ExpiresAt,
            PlanMode         = playback.Plan is { } plan ? PlanModeName(plan.Mode) : null,
            SourceClass      = sourceClass,
            VideoRange       = RangeName(decision.Variants.Count > 0 && !direct ? decision.Variants[0].Range : PlaybackDecider.RangeOf(source)),
            ToneMapper       = rungs.FirstOrDefault(r => r.ToneMap) is { } mapped ? ToneMappers.Name(mapped.ToneMapper) : null,
            BurnInSubtitleId = rungs.FirstOrDefault(r => r.BurnIn != null)?.BurnIn!.Id,
            AudioIndex       = decision.SelectedAudioIndex,
            SubtitleId       = playback.SubtitleId,
            LimitedBy        = playback.LimitedBy,
            ActiveVariantId  = active,
            Pipeline         = shown?.Pipeline,
            MeasuredSpeed    = set?.TranscodeSpeed,
            MeasuredChunks   = set?.TranscodeChunksMeasured ?? 0,
            ClientState      = set == null ? null : StateName(set.State),
            Playhead         = set == null ? null : Math.Round(set.Playhead, 3),
            Jobs             = set?.Jobs ?? 0,
            Variants         = variants,
            Reservation      = _admission.Describe(playback.Reservation),
            Producers        = Producers(set, jobs),
            MainProducer     = playback.Set?.MainProducer,
            TranscodeNodes   = TranscodeNodes(playback),
            ItemType         = Api.Browse.ItemSummaries.TypeName(s.Item.Type),
            DurationSeconds  = s.Item.DurationSeconds is { } duration && double.IsFinite(duration) && duration > 0 ? Math.Round(duration, 3) : null,
            ReadyAheadSeconds = direct ? null : set?.ReadyAheadSeconds,
        };
    }

    /// <summary> The nodes that may produce the session's open rungs now (the player's <c>transcode.nodes</c>, live, by host name — players see opaque labels). </summary>
    private IReadOnlyList<string> TranscodeNodes(SessionPlayback playback)
    {
        if (_placement == null || playback.Set is not { } set) return [];
        return set.Video.Where(v => v.Descriptor is { IsOpen: true, Transcode: not null })
                        .SelectMany(v => _placement.NodeNamesFor(v.Descriptor.Transcode!))
                        .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary> One ladder entry: the copied Original or a rung with its encoder, pipeline and expected speed. </summary>
    private AdminVariantView Variant(PlannedVariant v, string sourceClass)
    {
        if (v.Transcode is not { } rung)
            return new AdminVariantView(v.Id, v.Width, v.Height, v.Bitrate, v.Codec, Math.Round(v.FrameRate, 3), null, "copy", null, null, null, null, null);
        var estimate = _encoders.Estimate(rung.Encoder, sourceClass, rung);
        return new AdminVariantView(v.Id, v.Width, v.Height, v.Bitrate, v.Codec, Math.Round(v.FrameRate, 3), rung.Encoder, PlaybackEncoderRegistry.PipelineOf(rung),
                                    rung.ToneMap ? ToneMappers.Name(rung.ToneMapper) : null, rung.BurnIn?.Id, PlaybackEncoderRegistry.DeviceOf(rung.Encoder),
                                    Math.Round(estimate.Speed, 3), estimate.Basis);
    }

    private static string PlanModeName(SegmentPlanMode mode) => mode switch
    {
        SegmentPlanMode.Copy     => "copy",
        SegmentPlanMode.TwoLevel => "twoLevel",
        _                        => "fixed",
    };

    private static string RangeName(VideoRange range) => range switch
    {
        VideoRange.Pq  => "PQ",
        VideoRange.Hlg => "HLG",
        _              => "SDR",
    };

    private static string StateName(PlaybackClientState state) => state switch
    {
        PlaybackClientState.Paused    => "paused",
        PlaybackClientState.Buffering => "buffering",
        _                             => "playing",
    };

    /// <summary> Ends a session (its player hears <c>session.ended {reason: "admin"}</c>) → <c>204</c>; unknown → <c>404</c>. </summary>
    /// <param name="sessionId"> Session id. </param>
    [HttpDelete("{sessionId}")]
    public async Task<IActionResult> End(string sessionId)
    {
        var session = _sessions.Get(sessionId);
        if (session == null) return MediaApiError.NotFound("No such playback session.");
        await _sessions.EndAsync(session, PlaybackEndReason.Admin);
        return NoContent();
    }
}
