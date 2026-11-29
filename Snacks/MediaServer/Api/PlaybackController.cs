using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;

namespace Snacks.MediaServer.Api;

/// <summary>
///     Video playback sessions: create, PATCH, progress, DELETE, and the session's HLS playlists, init and media segments,
///     the Direct Play file, WebVTT subtitles and the trickplay manifest.
///     <para><b>Hot paths</b> (playlists, init, segments, file, WebVTT) are authorized in memory: the gate validated the
///     bearer through the token cache, and the session must belong to that profile — no database or policy query per
///     request. Someone else's or an unknown session id answers <c>404 not_found</c>; the owner of an
///     ended one gets <c>410 session_expired</c>. A segment that is not ready within ~20 s answers <c>503 capacity</c>
///     with <c>Retry-After</c> (never 404/410 while the session lives).</para>
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see PlayerEndpointAttribute) ApiExplorer would skip it.
[PlayerEndpoint]
[PlayerAuth(PlayerAuthClass.Access)]
[Route("api/media/v1/playback/sessions")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class PlaybackController : ControllerBase
{
    private readonly PlaybackSessionService _service;
    private readonly PlaybackSessionManager _sessions;
    private readonly PlaybackEngine         _engine;
    private readonly VttService             _vtt;

    /// <summary> Creates the controller. </summary>
    /// <param name="service"> Session business. </param>
    /// <param name="vtt"> WebVTT conversion. </param>
    public PlaybackController(PlaybackSessionService service, VttService vtt)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(vtt);
        _service  = service;
        _sessions = service.Manager;
        _engine   = service.Manager.Engine;
        _vtt      = vtt;
    }

    private PlayerPrincipal Principal => HttpContext.GetPlayerPrincipal()!;

    /******************************************************************
     *  Session
     ******************************************************************/

    /// <summary>
    ///     Creates a session → the contract session shape. Every answer carries <c>Server-Timing: create;dur=&lt;ms&gt;</c>, the
    ///     server's own time, so a client can tell it from its network and its socket pool — written by
    ///     <see cref="PlayerRequestGate"/> (<see cref="ServerTimingAttribute"/>) for every status, a malformed body's <c>400</c>
    ///     (refused before this action runs) and the gate's own answers included.
    /// </summary>
    /// <param name="body"> <c>{ itemId, versionId?, startPositionSeconds?, audioIndex?, subtitleId?, quality?, maxBitrate?, profile }</c>. </param>
    [HttpPost]
    [ServerTiming("create")]
    public async Task<IActionResult> Create([FromBody] JsonElement body)
    {
        CreateSessionRequest? request;
        try { request = body.ValueKind == JsonValueKind.Object ? body.Deserialize<CreateSessionRequest>(PlayerJson.Options) : null; }
        catch (JsonException ex) { return MediaApiError.BadRequest("The body is not a valid session request: " + ex.Message); }
        if (request == null) return MediaApiError.BadRequest("The body must be a JSON object.");
        return await _service.CreateAsync(Principal, request, HttpContext.RequestAborted);
    }

    /// <summary>
    ///     Changes what a session plays when the client cannot do it itself: an audio track not in the playlist, a
    ///     bitrate cap, <c>original</c>, another version → the full session shape (reload when <c>playbackUrl</c> or the
    ///     renditions changed). Image subtitles answer <c>400</c> until burn-in ships.
    /// </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="body"> <c>{ audioIndex?, subtitleId?, quality?, maxBitrate?, versionId?, positionSeconds }</c>. </param>
    [HttpPatch("{sessionId}")]
    public async Task<IActionResult> Patch(string sessionId, [FromBody] JsonElement body)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        return await _service.PatchAsync(Principal, session, body, HttpContext.RequestAborted);
    }

    /// <summary> Progress report: renews the lease (60 s) and saves the resume point → <c>{ expiresAt }</c>. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="body"> <c>{ positionSeconds, state: "playing"|"paused"|"buffering", variantId?, bufferedSeconds? }</c>. </param>
    /// <remarks>
    ///     The body is read before the action runs, so a report already sent when its session ended can
    ///     find the session ended — its position is still saved when its request began before the end and its body came within
    ///     <see cref="PlaybackSessionService.LateReportWindow"/> after it (<see cref="PlaybackSessionService.ProgressOfEndedAsync"/>); the
    ///     answer is the same <c>410</c>.
    /// </remarks>
    [HttpPost("{sessionId}/progress")]
    [ProgressStart]
    public async Task<IActionResult> Progress(string sessionId, [FromBody] JsonElement body)
    {
        var (live, ended) = _sessions.Find(sessionId, Principal.UserId);
        if (live != null) return await _service.ProgressAsync(live, body, HttpContext.RequestAborted);
        if (ended == null) return MediaApiError.NotFound("No such playback session.");
        return await _service.ProgressOfEndedAsync(Principal, ended, body, ProgressStartAttribute.Of(HttpContext), HttpContext.RequestAborted);
    }

    /// <summary> Ends a session (saving <c>positionSeconds</c> when sent) → <c>204</c>. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="positionSeconds"> Final position (playback time). </param>
    [HttpDelete("{sessionId}")]
    public async Task<IActionResult> Delete(string sessionId, [FromQuery] string? positionSeconds)
    {
        double? position = null;
        if (!string.IsNullOrEmpty(positionSeconds))
        {
            if (!double.TryParse(positionSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0)
                return MediaApiError.BadRequest("positionSeconds must be a number ≥ 0.");
            position = value;
        }
        var (live, ended) = _sessions.Find(sessionId, Principal.UserId);
        if (live != null)
        {
            await _service.DeleteAsync(live, position, HttpContext.RequestAborted);
            return NoContent();
        }
        if (ended == null) return MediaApiError.NotFound("No such playback session.");
        if (position is { } final) await _service.SaveEndedAsync(Principal, ended, final, HttpContext.RequestAborted);
        return NoContent();
    }

    /******************************************************************
     *  HLS (hot paths: in-memory authorization)
     ******************************************************************/

    /// <summary> The master playlist (variants + audio group). </summary>
    /// <param name="sessionId"> Session id. </param>
    [HttpGet("{sessionId}/master.m3u8")]
    public async Task<IActionResult> Master(string sessionId)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        var playback = session.Playback;
        if (!playback.IsHls) return MediaApiError.NotFound("This session plays the file directly.");
        var (text, outcome, retry, reason, readyIn) = await _service.MasterAsync(playback, HttpContext.RequestAborted);
        if (text != null)
        {
            session.StartTimeline?.Master();                      // the start timeline
            return Playlist(text);
        }
        // The Original's init answer — its reason, and its estimate in the header as on a segment.
        if (reason == CapacityReasons.Preparing && readyIn is { } eta)
            Response.Headers[ReadyInHeader] = ((int)Math.Ceiling(Math.Max(0, eta))).ToString(CultureInfo.InvariantCulture);
        return Outcome(session, outcome, retry, reason, readyIn, StartRequest.Master);
    }

    /// <summary> A video variant's media playlist. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="variantId"> <c>orig</c> or a rung id. </param>
    /// <param name="planHash"> The rendition key from the master. </param>
    [HttpGet("{sessionId}/video/{variantId}/{planHash}/index.m3u8")]
    public IActionResult VideoPlaylist(string sessionId, string variantId, string planHash)
    {
        var (session, playback, handle, failure) = Video(sessionId, variantId, planHash);
        return handle == null ? failure! : Playlist(PlaybackSessionService.MediaPlaylist(playback!, handle));
    }

    /// <summary> A video variant's init segment. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="variantId"> Variant id. </param>
    /// <param name="planHash"> Rendition key. </param>
    [HttpGet("{sessionId}/video/{variantId}/{planHash}/init.mp4")]
    public async Task<IActionResult> VideoInit(string sessionId, string variantId, string planHash)
    {
        var (session, playback, handle, failure) = Video(sessionId, variantId, planHash);
        if (handle == null) return failure!;
        var result = await _engine.GetInitAsync(playback!.Set!, handle, HttpContext.RequestAborted);
        return Serve(session!, result, PlaylistWriter.InitMimeType, StartRequest.Video);
    }

    /// <summary> The init of the producer of segment <c>n</c> (the rung's own init unless it records one per segment). </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="variantId"> Variant id. </param>
    /// <param name="planHash"> Rendition key. </param>
    /// <param name="n"> Segment index. </param>
    [HttpGet("{sessionId}/video/{variantId}/{planHash}/init/{n}.mp4")]
    public async Task<IActionResult> VideoSegmentInit(string sessionId, string variantId, string planHash, string n)
    {
        var (session, playback, handle, failure) = Video(sessionId, variantId, planHash);
        if (handle == null) return failure!;
        if (SegmentIndex(n, handle) is not { } index) return MediaApiError.NotFound("No such segment.");
        var result = await _engine.GetSegmentInitAsync(playback!.Set!, handle, index, HttpContext.RequestAborted);
        return Serve(session!, result, PlaylistWriter.InitMimeType, StartRequest.Video);
    }

    /// <summary> A video media segment (<c>{n}.m4s</c>; waits up to ~20 s, then <c>503 capacity</c>). </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="variantId"> Variant id. </param>
    /// <param name="planHash"> Rendition key. </param>
    /// <param name="n"> Segment index. </param>
    [HttpGet("{sessionId}/video/{variantId}/{planHash}/{n}.m4s")]
    public async Task<IActionResult> VideoSegment(string sessionId, string variantId, string planHash, string n)
    {
        var (session, playback, handle, failure) = Video(sessionId, variantId, planHash);
        if (handle == null) return failure!;
        if (SegmentIndex(n, handle) is not { } index) return MediaApiError.NotFound("No such segment.");
        var result = await _engine.GetSegmentAsync(playback!.Set!, handle, index, HttpContext.RequestAborted);
        return Serve(session!, result, PlaylistWriter.SegmentMimeType, StartRequest.Video);
    }

    /// <summary> An audio rendition's media playlist. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="index"> ffprobe stream index of the audio track. </param>
    /// <param name="planHash"> Rendition key. </param>
    [HttpGet("{sessionId}/audio/{index}/{planHash}/index.m3u8")]
    public IActionResult AudioPlaylist(string sessionId, string index, string planHash)
    {
        var (session, playback, handle, failure) = Audio(sessionId, index, planHash);
        return handle == null ? failure! : Playlist(PlaybackSessionService.MediaPlaylist(playback!, handle));
    }

    /// <summary> An audio rendition's init segment. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="index"> Audio stream index. </param>
    /// <param name="planHash"> Rendition key. </param>
    [HttpGet("{sessionId}/audio/{index}/{planHash}/init.mp4")]
    public async Task<IActionResult> AudioInit(string sessionId, string index, string planHash)
    {
        var (session, playback, handle, failure) = Audio(sessionId, index, planHash);
        if (handle == null) return failure!;
        var result = await _engine.GetInitAsync(playback!.Set!, handle, HttpContext.RequestAborted);
        return Serve(session!, result, "audio/mp4", StartRequest.Audio);
    }

    /// <summary> An audio media segment. </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="index"> Audio stream index. </param>
    /// <param name="planHash"> Rendition key. </param>
    /// <param name="n"> Segment index. </param>
    [HttpGet("{sessionId}/audio/{index}/{planHash}/{n}.m4s")]
    public async Task<IActionResult> AudioSegment(string sessionId, string index, string planHash, string n)
    {
        var (session, playback, handle, failure) = Audio(sessionId, index, planHash);
        if (handle == null) return failure!;
        if (SegmentIndex(n, handle) is not { } segment) return MediaApiError.NotFound("No such segment.");
        var result = await _engine.GetSegmentAsync(playback!.Set!, handle, segment, HttpContext.RequestAborted);
        return Serve(session!, result, PlaylistWriter.SegmentMimeType, StartRequest.Audio);
    }

    /******************************************************************
     *  Direct Play and subtitles (hot paths)
     ******************************************************************/

    /// <summary> The original file of a Direct Play session (Range requests honoured). </summary>
    /// <param name="sessionId"> Session id. </param>
    [HttpGet("{sessionId}/file")]
    [HttpHead("{sessionId}/file")]
    public IActionResult DirectPlayFile(string sessionId)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        var playback = session.Playback;
        if (playback.IsHls) playback = _sessions.RetiredOf(session).LastOrDefault(p => !p.IsHls) ?? playback;
        if (playback.IsHls) return MediaApiError.NotFound("This session plays through HLS.");

        FileStream stream;
        try
        {
            stream = new FileStream(playback.File.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                    FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PlaybackSessionService.Unavailable();
        }
        var length = stream.Length;
        if (!MediaStreamController.RangeSatisfiable(Request.Headers.Range.ToString(), length))
        {
            stream.Dispose();
            Response.Headers.ContentRange = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
            return MediaApiError.Result(StatusCodes.Status416RangeNotSatisfiable, MediaApiErrorCodes.BadRequest, "The requested range is outside the file.");
        }
        session.MarkPlayed();
        if (!HttpMethods.IsHead(Request.Method)) session.StartTimeline?.FirstByte();   // the start timeline
        Response.Headers.CacheControl = "no-store";
        var file = playback.File;
        var etag = new EntityTagHeaderValue("\"v" + file.Id.ToString(CultureInfo.InvariantCulture) + "-" + file.Size.ToString(CultureInfo.InvariantCulture)
                                            + "-" + file.Mtime.ToString(CultureInfo.InvariantCulture) + "\"");
        return File(stream, PlaybackSessionService.VideoContentType(file), new DateTimeOffset(new DateTime(file.Mtime, DateTimeKind.Utc)), etag,
                    enableRangeProcessing: true);
    }

    /// <summary> A text subtitle track as WebVTT (cue times in playback time). </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="subtitleId"> Subtitle id (from <c>subtitleTracks[].url</c>). </param>
    [HttpGet("{sessionId}/subtitles/{subtitleId}.vtt")]
    public async Task<IActionResult> Subtitles(string sessionId, string subtitleId)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        var playback = session.Playback;
        var track = playback.Subtitles.FirstOrDefault(t => t.Id == subtitleId);
        if (track == null || track.ImageBased || !VttService.IsConvertible(track)) return MediaApiError.NotFound("No such text subtitle.");
        string path;
        try
        {
            path = await _vtt.GetPathAsync(playback.File, track, playback.TimelineShift, HttpContext.RequestAborted);
        }
        catch (SubtitleFailedException)
        {
            // For good (ffmpeg refused the track, a linked or missing sidecar): not worth retrying.
            return MediaApiError.NotFound("These subtitles cannot be shown.");
        }
        catch (SubtitleUnavailableException)
        {
            return PlaybackSessionService.Capacity("The subtitles could not be converted right now.", 10);
        }
        Response.Headers.CacheControl = "no-store";
        return PhysicalFile(path, "text/vtt; charset=utf-8");
    }

    /// <summary>
    ///     A text track's original ASS/SSA script (<c>text/x-ssa</c>; from <c>subtitleTracks[].assUrl</c>), on the
    ///     same clock as its WebVTT, for a player that renders styled subtitles itself (libass) with the file's fonts
    ///     (<see cref="Fonts"/>); <c>X-Snacks-Subtitle-Styled</c> says whether it is styled. Session-authorized like the WebVTT.
    /// </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="subtitleId"> Subtitle id (an ASS/SSA track of the session's version). </param>
    [HttpGet("{sessionId}/subtitles/{subtitleId}.ass")]
    public async Task<IActionResult> AssSubtitles(string sessionId, string subtitleId)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        var playback = session.Playback;
        var track = playback.Subtitles.FirstOrDefault(t => t.Id == subtitleId);
        if (track == null || !VttService.IsAss(track)) return MediaApiError.NotFound("No such ASS subtitle.");
        string path;
        try
        {
            path = await _vtt.GetAssPathAsync(playback.File, track, playback.TimelineShift, HttpContext.RequestAborted);
        }
        catch (SubtitleFailedException)
        {
            return MediaApiError.NotFound("These subtitles cannot be shown.");
        }
        catch (SubtitleUnavailableException)
        {
            return PlaybackSessionService.Capacity("The subtitles could not be extracted right now.", 10);
        }
        Response.Headers.CacheControl = "no-store";
        if (_vtt.Styled(path) is { } styled) Response.Headers["X-Snacks-Subtitle-Styled"] = styled ? "true" : "false";
        return PhysicalFile(path, "text/x-ssa; charset=utf-8");
    }

    /// <summary>
    ///     The fonts the session's version carries as attachments (what its ASS scripts' styles name):
    ///     <c>{fonts: [{name, contentType, size, url}]}</c>, in the file's order, capped in number and size; empty when it has none.
    /// </summary>
    /// <param name="sessionId"> Session id. </param>
    [HttpGet("{sessionId}/fonts")]
    public async Task<IActionResult> Fonts(string sessionId)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        var fonts = await _vtt.GetFontsAsync(session.Playback.File, HttpContext.RequestAborted);
        var basePath = "/api/media/v1/playback/sessions/" + session.Id + "/fonts/";
        Response.Headers.CacheControl = "private, no-store";
        return PlayerJson.Ok(new SubtitleFontsView(fonts.Select(f => new SubtitleFontView(f.Name, f.ContentType, f.Size,
                                                                                            basePath + f.Ordinal.ToString(CultureInfo.InvariantCulture))).ToList()));
    }

    /// <summary> One font of <see cref="Fonts"/>, by its position in that list (never by a name a client sends). </summary>
    /// <param name="sessionId"> Session id. </param>
    /// <param name="ordinal"> Its position in the list. </param>
    [HttpGet("{sessionId}/fonts/{ordinal}")]
    public async Task<IActionResult> Font(string sessionId, int ordinal)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        var fonts = await _vtt.GetFontsAsync(session.Playback.File, HttpContext.RequestAborted);
        // By ordinal, not list index: an attachment that turned out to be no font leaves the list.
        if (fonts.FirstOrDefault(f => f.Ordinal == ordinal) is not { } font) return MediaApiError.NotFound("No such font.");
        string path;
        try
        {
            path = await _vtt.GetFontPathAsync(session.Playback.File, font, HttpContext.RequestAborted);
        }
        catch (SubtitleFailedException)
        {
            return MediaApiError.NotFound("This font cannot be read.");
        }
        catch (SubtitleUnavailableException)
        {
            return PlaybackSessionService.Capacity("The font could not be read right now.", 10);
        }
        Response.Headers.CacheControl = "private, no-store";
        return PhysicalFile(path, font.ContentType);
    }

    /******************************************************************
     *  Trickplay (hot path: in-memory authorization and state)
     ******************************************************************/

    /// <summary>
    ///     The session's trickplay manifest <c>{intervalSeconds, tileWidth, tileHeight, columns, rows, sheets}</c>:
    ///     ready → 200; still being made → waits up to 10 s, then <c>503 capacity</c> + <c>Retry-After</c>; cannot be made for this
    ///     version → <c>404 not_found</c>. Thumbnail n shows this session's playback time n·<c>intervalSeconds</c>.
    /// </summary>
    /// <param name="sessionId"> Session id. </param>
    [HttpGet("{sessionId}/trickplay.json")]
    public async Task<IActionResult> Trickplay(string sessionId)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return failure!;
        if (_service.Trickplay is not { } trickplay) return MediaApiError.NotFound("This session has no trickplay thumbnails.");
        var result = await trickplay.ManifestAsync(session.Playback, Snacks.MediaServer.Playback.Extras.TrickplayService.ManifestWait, HttpContext.RequestAborted);
        switch (result.State)
        {
            case Snacks.MediaServer.Playback.Extras.TrickplayManifestState.Ready:
                Response.Headers.CacheControl = "no-store";
                return PlayerJson.Ok(result.Manifest!);
            case Snacks.MediaServer.Playback.Extras.TrickplayManifestState.Pending:
                return PlaybackSessionService.Capacity("The seek thumbnails are still being made. Try again shortly.", Math.Max(1, result.RetryAfterSeconds));
            default:
                return MediaApiError.NotFound("This title has no seek thumbnails.");
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> The caller's live session, or the error: <c>410</c> for its ended session, <c>404</c> otherwise. </summary>
    private (PlaybackSession? Session, IActionResult? Failure) Live(string sessionId)
    {
        var (live, ended) = _sessions.Find(sessionId, Principal.UserId);
        if (live != null) return (live, null);
        return (null, ended != null ? PlaybackSessionService.SessionExpired(ended) : MediaApiError.NotFound("No such playback session."));
    }

    private (PlaybackSession? Session, SessionPlayback? Playback, RenditionHandle? Handle, IActionResult? Failure) Video(string sessionId, string variantId, string planHash)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return (null, null, null, failure);
        foreach (var playback in Playbacks(session))
            if (playback.Set?.FindVideo(variantId, planHash) is { } handle) return (session, playback, handle, null);
        return (session, null, null, MediaApiError.NotFound("No such rendition in this session."));
    }

    private (PlaybackSession? Session, SessionPlayback? Playback, RenditionHandle? Handle, IActionResult? Failure) Audio(string sessionId, string index, string planHash)
    {
        var (session, failure) = Live(sessionId);
        if (session == null) return (null, null, null, failure);
        if (int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var streamIndex))
            foreach (var playback in Playbacks(session))
                if (playback.Set?.FindAudio(streamIndex, planHash) is { } handle) return (session, playback, handle, null);
        return (session, null, null, MediaApiError.NotFound("No such rendition in this session."));
    }

    /// <summary> The current playback, then those a PATCH just replaced (their requests on the wire still finish). </summary>
    private IEnumerable<SessionPlayback> Playbacks(PlaybackSession session)
    {
        yield return session.Playback;
        foreach (var retired in _sessions.RetiredOf(session)) yield return retired;
    }

    private static int? SegmentIndex(string n, RenditionHandle handle)
    {
        if (n.Length is 0 or > 9 || !n.All(char.IsAsciiDigit)) return null;
        var index = int.Parse(n, NumberStyles.None, CultureInfo.InvariantCulture);
        return index < handle.Descriptor.Count ? index : null;
    }

    private IActionResult Playlist(string text)
    {
        Response.Headers.CacheControl = "no-store";
        return Content(text, PlaylistWriter.PlaylistMimeType);
    }

    /// <summary> The header naming who produced a media segment (<c>local</c> or an opaque node label). </summary>
    public const string ProducerHeader = "X-Snacks-Producer";

    /// <summary>
    ///     Streams a Ready file, else maps the engine outcome (never 404/410 while the session lives). A segment
    ///     (and the init of segment n) whose producer is known names it in <see cref="ProducerHeader"/>.
    /// </summary>
    /// <remarks>
    ///     The start timeline's "init" and "first media byte" are the session's <b>video</b> (main) rendition's —
    ///     <paramref name="kind"/> is the route's, never read from the content type: an audio rendition's init (<c>audio/mp4</c>) and segments
    ///     (the same <c>video/iso.segment</c> type) come first on most HLS starts (hls.js loads them in parallel), and stamping them
    ///     would report the audio's first byte as the start's (live: 238 ms where the video's first segment came at 1229 ms).
    /// </remarks>
    private IActionResult Serve(PlaybackSession session, PlaybackFileResult result, string contentType, StartRequest kind)
    {
        var media = contentType == PlaylistWriter.SegmentMimeType;     // the start timeline (an init, or the first media byte)
        var timeline = kind == StartRequest.Video ? session.StartTimeline : null;
        if (result.Outcome == SegmentWaitOutcome.Ready && result.Stream != null)
        {
            session.MarkPlayed();
            Response.Headers.CacheControl = "no-store";
            if (result.Producer is { } producer) Response.Headers[ProducerHeader] = producer;
            if (media) timeline?.FirstByte(result.Producer);
            else timeline?.Init();
            return File(result.Stream, contentType);
        }
        result.Dispose();
        // A segment being prepared names the server's estimate of when it is ready (whole seconds).
        if (result.Reason == CapacityReasons.Preparing && result.ReadyInSeconds is { } readyIn)
            Response.Headers[ReadyInHeader] = ((int)Math.Ceiling(Math.Max(0, readyIn))).ToString(CultureInfo.InvariantCulture);
        return Outcome(session, result.Outcome, result.RetryAfter, result.Reason, result.ReadyInSeconds, kind);
    }

    /// <summary>
    ///     On a <c>503 capacity</c> with <c>reason: "preparing"</c>, the server's estimate of the seconds until the
    ///     segment is ready (from its producer's decode progress; absent when it has none). Also in the body as <c>readyInSeconds</c>.
    /// </summary>
    public const string ReadyInHeader = "X-Snacks-Ready-In";

    /// <remarks>
    ///     A <c>503 capacity</c> names its cause in the additive <c>reason</c> —
    ///     <see cref="CapacityReasons.Busy"/> when the wait ran out (every producer occupied), <see cref="CapacityReasons.NoEncoder"/>
    ///     when no encoder that makes this quality is online; none for a production failure. Every
    ///     <c>503</c> answered here — and only a <c>503</c>: not a <c>410</c>/<c>404</c> for a closed rendition, not a <c>422</c> — counts in
    ///     the start timeline as <paramref name="kind"/>'s (the master's included).
    /// </remarks>
    private static IActionResult Outcome(PlaybackSession session, SegmentWaitOutcome outcome, TimeSpan retryAfter, string? reason, double? readyIn, StartRequest kind)
    {
        if (outcome == SegmentWaitOutcome.Closed)
        {
            // The session ended under the request → 410; a rendition a PATCH replaced (its grace passed) → 404.
            return session.IsEnded ? PlaybackSessionService.SessionExpired(session) : MediaApiError.NotFound("This rendition was replaced; reload the master playlist.");
        }
        if (outcome == SegmentWaitOutcome.Unavailable)
        {
            // The burned-in subtitle track cannot be burned in for good (malformed, empty, over the
            // structure bounds) — terminal, unlike 503 capacity; the client turns the subtitle off or picks another track.
            return MediaApiError.Result(StatusCodes.Status422UnprocessableEntity, MediaApiErrorCodes.SubtitleBurnInUnavailable,
                                        "This subtitle track cannot be burned in. Choose another subtitle track or turn subtitles off.");
        }
        var seconds = (int)Math.Ceiling(Math.Max(1, retryAfter.TotalSeconds));
        reason ??= outcome == SegmentWaitOutcome.Timeout ? CapacityReasons.Busy : null;
        session.StartTimeline?.CapacityAnswer(kind);                // a 503, counted where it is made
        if (reason == CapacityReasons.Preparing)
        {
            // Additive — reason "preparing" and, when known, readyInSeconds (the X-Snacks-Ready-In header).
            return MediaApiError.Result(StatusCodes.Status503ServiceUnavailable, MediaApiErrorCodes.Capacity,
                                        "This part of the video is being prepared. Keep this quality and try again shortly.", seconds,
                                        readyIn is { } eta
                                            ? new Dictionary<string, object?> { ["reason"] = reason, ["readyInSeconds"] = (int)Math.Ceiling(Math.Max(0, eta)) }
                                            : new Dictionary<string, object?> { ["reason"] = reason });
        }
        return reason == CapacityReasons.NoEncoder
            ? PlaybackSessionService.Capacity("No encoder that can make this quality is online right now. Choose a lower quality or try again shortly.", seconds, reason)
            : PlaybackSessionService.Capacity("This part of the video is still being prepared. Try again shortly.", seconds, reason);
    }
}
