using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Playback.Decisions;

namespace Snacks.MediaServer.Api.Playback;

/******************************************************************
 *  Requests
 ******************************************************************/

/// <summary> <c>POST /playback/sessions</c> body. </summary>
public sealed record CreateSessionRequest
{
    /// <summary> The movie or episode. </summary>
    public int ItemId { get; init; }

    /// <summary> A version of it (a <c>Version.id</c>); null = the server picks. </summary>
    public int? VersionId { get; init; }

    /// <summary> Where to start (playback time t); null = resume per the profile's state. </summary>
    public double? StartPositionSeconds { get; init; }

    /// <summary> ffprobe index of the audio stream; null = from preferences. </summary>
    public int? AudioIndex { get; init; }

    /// <summary> Subtitle id, <c>off</c>, or null = from preferences. </summary>
    public string? SubtitleId { get; init; }

    /// <summary> <c>auto</c> | <c>original</c> | <c>2160</c> | <c>1080</c> | <c>720</c> | <c>480</c>. </summary>
    public string? Quality { get; init; }

    /// <summary> Bitrate cap (bits/s), if any. </summary>
    public long? MaxBitrate { get; init; }

    /// <summary> The device profile. </summary>
    public DeviceProfileRequest? Profile { get; init; }
}

/// <summary> <c>POST /playback/sessions/{id}/progress</c> body. </summary>
public sealed record ProgressRequest
{
    /// <summary> Playback time t. </summary>
    public double? PositionSeconds { get; init; }

    /// <summary> <c>playing</c> | <c>paused</c> | <c>buffering</c>. </summary>
    public string? State { get; init; }

    /// <summary> The variant hls.js plays. </summary>
    public string? VariantId { get; init; }

    /// <summary> Seconds buffered ahead (diagnostics). </summary>
    public double? BufferedSeconds { get; init; }
}

/******************************************************************
 *  Responses
 ******************************************************************/

/// <summary> The contract session shape, returned by create and PATCH. </summary>
public sealed record SessionView
{
    /// <summary> <c>ps_…</c>. </summary>
    public required string SessionId { get; init; }

    /// <summary> The item. </summary>
    public required int ItemId { get; init; }

    /// <summary> The version played. </summary>
    public required int VersionId { get; init; }

    /// <summary> <c>directPlay</c> | <c>directStream</c> | <c>transcode</c>. </summary>
    public required string Method { get; init; }

    /// <summary> <c>…/master.m3u8</c> or <c>…/file</c>. </summary>
    public required string PlaybackUrl { get; init; }

    /// <summary> MIME type of <see cref="PlaybackUrl"/>. </summary>
    public required string MimeType { get; init; }

    /// <summary> End of the playback timeline (container start + duration). </summary>
    public required double DurationSeconds { get; init; }

    /// <summary> Where playback starts (playback time t). </summary>
    public required double StartPositionSeconds { get; init; }

    /// <summary> Video variants, best first. </summary>
    public required IReadOnlyList<VariantView> Variants { get; init; }

    /// <summary> Audio tracks. </summary>
    public required IReadOnlyList<AudioTrackView> AudioTracks { get; init; }

    /// <summary> Subtitle tracks. </summary>
    public required IReadOnlyList<SubtitleTrackViewForSession> SubtitleTracks { get; init; }

    /// <summary> Chapters (playback time). </summary>
    public required IReadOnlyList<ChapterView> Chapters { get; init; }

    /// <summary> Intro / credits markers from chapter titles. </summary>
    public required MarkersView Markers { get; init; }

    /// <summary> Trickplay manifest (null when this version has none). </summary>
    public string? TrickplayUrl { get; init; }

    /// <summary>
    ///     The version's font attachments (<c>{fonts: [{name, contentType, size, url}]}</c>) for its ASS scripts;
    ///     present only when a subtitle track has an <c>assUrl</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SubtitleFontsUrl { get; init; }

    /// <summary> The next episode, if any. </summary>
    public ItemSummaryView? Next { get; init; }

    /// <summary> How often to report progress. </summary>
    public required int HeartbeatSeconds { get; init; }

    /// <summary> Lease end (UTC). </summary>
    public required DateTime ExpiresAt { get; init; }

    /// <summary>
    ///     The session's lease in seconds (backward-compatible) — the configured
    ///     <see cref="Playback.Sessions.PlaybackSessionOptions.Lease"/>, which every progress report renews (<c>expiresAt</c> = the report's
    ///     <c>serverTime</c> + this).
    /// </summary>
    public required int LeaseSeconds { get; init; }

    /// <summary> The server's clock when it answered (UTC, ms; backward-compatible) — a client's skew estimate. </summary>
    public required DateTime ServerTime { get; init; }

    /// <summary> Why the file is not direct-played (null for Direct Play). </summary>
    public TranscodeInfoView? Transcode { get; init; }

    /// <summary>
    ///     Playback time of the file's first picture (backward-compatible) — its container start on
    ///     this session's timeline (0 for most files; e.g. 10 for a Matroska file whose clock starts at 10 s, whose segment 0
    ///     holds the first frame as a still until then). A player may start there instead of at 0.
    /// </summary>
    public double FirstFrameSeconds { get; init; }
}

/// <summary> <c>variants[]</c>. </summary>
/// <param name="Id"> <c>orig</c> or the rung height. </param>
/// <param name="Label"> Display label. </param>
/// <param name="Height"> Height as served. </param>
/// <param name="Bitrate"> Video bitrate (bits/s). </param>
/// <param name="Codec"> <c>h264</c>, <c>hevc</c> … </param>
/// <param name="Hdr"> <c>hdr10</c>, <c>hlg</c> … or null. </param>
/// <param name="Quality">
///     The quality class (backward-compatible) — <c>original</c>, or the standard rung <c>1080</c> |
///     <c>720</c> | <c>480</c> whose box holds the rung (a 2.39:1 rung 1280×536 is <c>720</c>): what a <c>quality</c> PATCH names.
/// </param>
public sealed record VariantView(string Id, string Label, int Height, long Bitrate, string Codec, string? Hdr, string Quality = "original");

/// <summary> <c>audioTracks[]</c>. </summary>
/// <param name="Index"> ffprobe stream index. </param>
/// <param name="Label"> Display label (<c>English · 5.1</c>). </param>
/// <param name="Language"> Language tag. </param>
/// <param name="Codec"> The source codec. </param>
/// <param name="Channels"> Source channels. </param>
/// <param name="Selected"> Whether it plays. </param>
/// <param name="InPlaylist"> Whether the client can switch to it itself (HLS: always; Direct Play: with audio track switching). </param>
public sealed record AudioTrackView(int Index, string Label, string? Language, string Codec, int Channels, bool Selected, bool InPlaylist);

/// <summary> <c>subtitleTracks[]</c>. </summary>
/// <param name="Id"> Subtitle id. </param>
/// <param name="Label"> Display label. </param>
/// <param name="Language"> Language. </param>
/// <param name="Forced"> Forced flag. </param>
/// <param name="ImageBased"> Image subtitles (burned in). </param>
/// <param name="Selected"> Whether it is the session's selection. </param>
/// <param name="Url"> WebVTT URL (text tracks), null for image tracks. </param>
/// <param name="AssUrl">
///     An ASS/SSA track's original script (positions, colours, fonts, signs kept), for a player that renders it
///     itself; omitted for every other track. <see cref="Url"/> stays the default.
/// </param>
/// <param name="Styled">
///     Whether that script is styled — override tags beyond bold/italic/underline, or a style not at the bottom
///     centre — once the server has extracted it (omitted until then; the <c>.ass</c> answer says it too).
/// </param>
/// <param name="Codec">
///     The track's codec (backward-compatible), as the version's <c>subtitles[].codec</c> names it
///     (<c>subrip</c>, <c>ass</c>, <c>hdmv_pgs_subtitle</c>, <c>dvd_subtitle</c>, <c>dvb_subtitle</c> …), so a player can label an image track
///     by its format.
/// </param>
public sealed record SubtitleTrackViewForSession(string Id, string Label, string? Language, bool Forced, bool ImageBased, bool Selected, string? Url,
                                                 [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                                 string? AssUrl = null,
                                                 [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                                 bool? Styled = null,
                                                 [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                                 string? Codec = null);

/// <summary> <c>GET …/sessions/{id}/fonts</c>. </summary>
/// <param name="Fonts"> The version's font attachments. </param>
public sealed record SubtitleFontsView(IReadOnlyList<SubtitleFontView> Fonts);

/// <summary> One font attachment. </summary>
/// <param name="Name"> Its file name (display only). </param>
/// <param name="ContentType"> <c>font/ttf</c>, <c>font/otf</c>, <c>font/collection</c>, <c>font/woff</c> or <c>font/woff2</c>. </param>
/// <param name="Size"> Bytes. </param>
/// <param name="Url"> <c>…/sessions/{id}/fonts/{n}</c>. </param>
public sealed record SubtitleFontView(string Name, string ContentType, long Size, string Url);

/// <summary> <c>markers</c> (members null when unknown). </summary>
/// <param name="IntroStartSeconds"> Intro start. </param>
/// <param name="IntroEndSeconds"> Intro end. </param>
/// <param name="CreditsStartSeconds"> Credits start. </param>
public sealed record MarkersView(double? IntroStartSeconds, double? IntroEndSeconds, double? CreditsStartSeconds);

/// <summary> <c>transcode</c>: why the file is not direct-played, and where chunks run (cluster nodes). </summary>
/// <param name="Reason"> Human-readable reason. </param>
/// <param name="Nodes"> Cluster nodes producing chunks (empty when every chunk runs on this server). </param>
/// <param name="LimitedBy">
///     <c>encode</c>, <c>bandwidth</c> or <c>cache</c> when the server's capacity left this session fewer qualities than
///     the device could play (the ladder's top rungs were dropped at create/PATCH); null otherwise.
/// </param>
public sealed record TranscodeInfoView(string? Reason, IReadOnlyList<string> Nodes, string? LimitedBy = null);

/// <summary> <c>POST …/progress</c> answer. </summary>
/// <param name="ExpiresAt"> The renewed lease end (UTC). </param>
/// <param name="ServerTime"> The server's clock when it answered (UTC, ms; backward-compatible); <c>expiresAt</c> − the lease. </param>
/// <param name="Stored">
///     Whether this report wrote the profile's state (its position, or the title's completion; backward-compatible).
///     <c>false</c> when it wrote nothing: a report within 2 s of the last saved one in the same state, a position where the session last
///     wrote, one below the resume threshold, or a save that failed without ending the session.
/// </param>
/// <param name="LastPlayedAt">
///     When <see cref="Stored"/> (backward-compatible), the stored state's <c>lastPlayedAt</c> — the stamp the
///     <c>userState.changed</c> of this write carries; omitted otherwise.
/// </param>
public sealed record ProgressView(DateTime ExpiresAt, DateTime ServerTime, bool Stored,
                                  [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                                  DateTime? LastPlayedAt = null);

/// <summary> <c>/me/sessions[]</c> and <c>stream_limit.activeSessions[]</c> entries. </summary>
public sealed record ActiveSessionView
{
    /// <summary> Session id. </summary>
    public required string SessionId { get; init; }

    /// <summary> The device it plays on. </summary>
    public required string DeviceName { get; init; }

    /// <summary> What it plays (null if the title is no longer visible). </summary>
    public ItemSummaryView? Item { get; init; }

    /// <summary> UTC start. </summary>
    public required DateTime StartedAt { get; init; }

    /// <summary> <c>directPlay</c> | <c>directStream</c> | <c>transcode</c>. </summary>
    public required string Method { get; init; }
}

/// <summary> One session for the administration API (<c>GET /api/media-server/sessions</c>). </summary>
public sealed record AdminSessionView
{
    /// <summary> Session id. </summary>
    public required string SessionId { get; init; }

    /// <summary> The profile. </summary>
    public required int UserId { get; init; }

    /// <summary> The device. </summary>
    public required int DeviceId { get; init; }

    /// <summary> The device's name. </summary>
    public required string DeviceName { get; init; }

    /// <summary> The item. </summary>
    public required int ItemId { get; init; }

    /// <summary> Its title. </summary>
    public required string Title { get; init; }

    /// <summary> The version played. </summary>
    public required int VersionId { get; init; }

    /// <summary> <c>directPlay</c> | <c>directStream</c> | <c>transcode</c>. </summary>
    public required string Method { get; init; }

    /// <summary> Why it is not direct-played. </summary>
    public string? TranscodeReason { get; init; }

    /// <summary> Last known position. </summary>
    public required double PositionSeconds { get; init; }

    /// <summary> UTC start. </summary>
    public required DateTime StartedAt { get; init; }

    /// <summary> UTC lease end. </summary>
    public required DateTime ExpiresAt { get; init; }

    /* What the engine does for the session (the "Now playing" page). */

    /// <summary> Segment plan: <c>copy</c> (Direct Stream), <c>twoLevel</c> (transcode), <c>fixed</c> (no keyframe index yet); null for Direct Play. </summary>
    public string? PlanMode { get; init; }

    /// <summary> The source's speed class (<c>{height class}-{codec}-{sdr|hdr}</c>, e.g. <c>2160-hevc-hdr</c>). </summary>
    public string? SourceClass { get; init; }

    /// <summary> <c>VIDEO-RANGE</c> of the session's ladder: <c>SDR</c>, <c>PQ</c> or <c>HLG</c> (one per session). </summary>
    public string? VideoRange { get; init; }

    /// <summary> Tone mapper of the ladder's rungs (<c>videotoolbox</c>, <c>zscale</c> …); null when nothing is tone-mapped. </summary>
    public string? ToneMapper { get; init; }

    /// <summary> The image subtitle burned into every rung (its subtitle id); null when none. </summary>
    public string? BurnInSubtitleId { get; init; }

    /// <summary> ffprobe index of the audio stream played. </summary>
    public int? AudioIndex { get; init; }

    /// <summary> The selected subtitle (text or burned image); null when none. </summary>
    public string? SubtitleId { get; init; }

    /// <summary> <c>encode</c>, <c>bandwidth</c> or <c>cache</c> when admission left the session fewer rungs than its device could play. </summary>
    public string? LimitedBy { get; init; }

    /// <summary> The variant the client fetches now (engine: last request or reported <c>variantId</c>); <c>orig</c> for Direct Play; null before any request. </summary>
    public string? ActiveVariantId { get; init; }

    /// <summary>
    ///     Pipeline of the active variant (else the top one): <c>direct</c> (Direct Play), <c>copy</c> (the copied Original),
    ///     <c>plain</c>, <c>burnin</c>, <c>tonemap-{mapper}</c> or <c>tonemap-{mapper}+burnin</c> (the admission speed key).
    /// </summary>
    public string? Pipeline { get; init; }

    /// <summary> Measured speed of this session's transcode chunks (× realtime, EWMA, as run); null until a chunk finished. </summary>
    public double? MeasuredSpeed { get; init; }

    /// <summary> Chunks averaged into <see cref="MeasuredSpeed"/>. </summary>
    public int MeasuredChunks { get; init; }

    /// <summary> The client's last reported state (<c>playing</c>, <c>paused</c>, <c>buffering</c>); null for Direct Play. </summary>
    public string? ClientState { get; init; }

    /// <summary> The engine's extrapolated playhead (playback time t); null for Direct Play. </summary>
    public double? Playhead { get; init; }

    /// <summary> The session's queued or running production jobs. </summary>
    public int Jobs { get; init; }

    /// <summary> Every variant of the session's ladder, best first. </summary>
    public IReadOnlyList<AdminVariantView> Variants { get; init; } = [];

    /// <summary> Its share of the admission budgets (encode device and share, upload, cache); null when it holds none. </summary>
    public Snacks.MediaServer.Playback.Sessions.AdmissionShare? Reservation { get; init; }

    /* The per-session node mix (the "Now playing" page). */

    /// <summary>
    ///     Who produced the session's transcoded segments so far — this server (<c>local</c>) or cluster nodes, per device and
    ///     encoder — with each one's share and the chunks it runs for the session now, most segments first. Empty for Direct
    ///     Play and before the first transcoded segment (a producer with a running chunk and no segment yet is listed with 0).
    /// </summary>
    public IReadOnlyList<AdminProducerView> Producers { get; init; } = [];

    /// <summary> The producer that wrote most of the session's transcoded segments (<c>local</c> or a node's host name); null before any. </summary>
    public string? MainProducer { get; init; }

    /// <summary>
    ///     The cluster nodes that may produce the session's open rungs now (what the player's <c>transcode.nodes</c> lists at
    ///     create and PATCH, re-evaluated live); empty when this server produces it alone.
    /// </summary>
    public IReadOnlyList<string> TranscodeNodes { get; init; } = [];

    /* What the "Now playing" page needs besides (profile name, the title's length, the server-side buffer). */

    /// <summary> The profile's display name (else its username); null when the profile row is gone. </summary>
    public string? ProfileName { get; init; }

    /// <summary> The item's type (<c>movie</c>, <c>episode</c> …). </summary>
    public string? ItemType { get; init; }

    /// <summary> An episode's show title (as the catalog has it now); null otherwise. </summary>
    public string? ShowTitle { get; init; }

    /// <summary> An episode's season number; null otherwise. </summary>
    public int? SeasonNumber { get; init; }

    /// <summary> An episode's number; null otherwise. </summary>
    public int? EpisodeNumber { get; init; }

    /// <summary> The item's duration in seconds, when known (the page's position bar). </summary>
    public double? DurationSeconds { get; init; }

    /// <summary>
    ///     Seconds of the active video rendition ready on this server past <see cref="Playhead"/> without a gap (the server-side
    ///     buffer: segments made or copied ahead of the player); null for Direct Play and before the first video request.
    /// </summary>
    public double? ReadyAheadSeconds { get; init; }
}

/// <summary> One producer of a session's transcoded segments for the administration API. </summary>
/// <param name="Producer"> <c>local</c> (this server) or the node's host name. </param>
/// <param name="NodeId"> The node's cluster id; null for this server. </param>
/// <param name="Device"> The device it encodes on (<c>apple</c>, <c>cpu</c>, <c>nvidia</c> …), when known. </param>
/// <param name="Encoder"> The encoder as executed (<c>h264_videotoolbox</c>, <c>libx264</c> …), when known. </param>
/// <param name="Segments"> Transcoded segments it wrote for the session. </param>
/// <param name="Share"> <paramref name="Segments"/> ÷ all of the session's transcoded segments (0–1, 3 decimals). </param>
/// <param name="RunningChunks"> Transcode chunks of the session it runs now. </param>
public sealed record AdminProducerView(string Producer, string? NodeId, string? Device, string? Encoder, int Segments, double Share, int RunningChunks);

/// <summary> One variant of a session's ladder for the administration API. </summary>
/// <param name="Id"> <c>orig</c> or the rung height. </param>
/// <param name="Width"> Width as served. </param>
/// <param name="Height"> Height as served. </param>
/// <param name="Bitrate"> Video bitrate (bits/s; Original: the file's). </param>
/// <param name="Codec"> <c>h264</c>, <c>hevc</c> … </param>
/// <param name="FrameRate"> Frame rate as served. </param>
/// <param name="Encoder"> The rung's encoder (<c>h264_videotoolbox</c>, <c>libx264</c> …); null for the Original. </param>
/// <param name="Pipeline"> <c>direct</c>, <c>copy</c>, <c>plain</c>, <c>burnin</c>, <c>tonemap-{mapper}[+burnin]</c>. </param>
/// <param name="ToneMapper"> Its tone mapper; null when it is not tone-mapped. </param>
/// <param name="BurnIn"> The burned image subtitle's id; null when none. </param>
/// <param name="Device"> Admission device of its encoder (<c>videotoolbox</c>, <c>cpu</c> …); null for the Original. </param>
/// <param name="ExpectedSpeed"> Encode speed admission expects (× realtime, device alone); null for the Original. </param>
/// <param name="SpeedBasis"> <c>measured</c>, <c>benchmark</c> or <c>default</c>; null for the Original. </param>
public sealed record AdminVariantView(string Id, int Width, int Height, long Bitrate, string Codec, double FrameRate, string? Encoder, string Pipeline,
                                      string? ToneMapper, string? BurnIn, string? Device, double? ExpectedSpeed, string? SpeedBasis);

/// <summary> Helpers shared by the playback views. </summary>
public static class PlaybackNames
{
    /// <summary> The contract name of a method. </summary>
    /// <param name="method"> The method. </param>
    public static string Method(PlaybackMethod method) => method switch
    {
        PlaybackMethod.DirectPlay   => "directPlay",
        PlaybackMethod.DirectStream => "directStream",
        _                           => "transcode",
    };

    private static readonly Lazy<Dictionary<string, string>> LanguageNames = new(() =>
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures))
        {
            if (string.IsNullOrEmpty(culture.Name)) continue;
            if (Library.Classification.SubtitleLanguages.TryNormalize(culture.ThreeLetterISOLanguageName, out var code) && code.Length == 3)
                names.TryAdd(code, culture.EnglishName);
        }
        return names;
    });

    /// <summary> English name of a language tag (<c>eng</c> → English), or null. </summary>
    /// <param name="tag"> A language tag as stored. </param>
    public static string? LanguageName(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var primary = tag.Trim().Split('-', '_')[0];
        if (!Library.Classification.SubtitleLanguages.TryNormalize(primary, out var code) || code == "und") return null;
        return LanguageNames.Value.TryGetValue(code, out var name) ? name : null;
    }

    /// <summary> <c>2.0</c>, <c>5.1</c>, <c>7.1</c> … </summary>
    /// <param name="channels"> Channel count. </param>
    public static string Layout(int channels) => channels switch
    {
        1 => "Mono", 2 => "Stereo", 3 => "2.1", 6 => "5.1", 7 => "6.1", 8 => "7.1",
        _ => channels.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ch",
    };
}
