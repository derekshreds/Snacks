using System.Security.Cryptography;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Sessions;

/// <summary> Why a playback session ended. </summary>
public enum PlaybackEndReason
{
    /// <summary> The client ended it (<c>DELETE /playback/sessions/{id}</c>) — no event. </summary>
    Deleted,

    /// <summary> No progress report within the lease (60 s) → <c>session.ended {reason: "expired"}</c>. </summary>
    Expired,

    /// <summary>
    ///     The profile ended it from another device (<c>DELETE /me/sessions/{id}</c>), or the device was signed out (its own sign-out, an
    ///     administrator's, a password change or "sign out everywhere"), or the profile was deleted → <c>"revoked"</c>.
    /// </summary>
    Revoked,

    /// <summary> The transcoder replaced or deleted the source → <c>"source_changed"</c>. </summary>
    SourceChanged,

    /// <summary> An administrator ended it → <c>"admin"</c>. </summary>
    Admin,

    /// <summary> The media server was turned off (streams get <c>server.disabled</c>; no session event). </summary>
    Disabled,

    /// <summary> The host is stopping (no event). </summary>
    Shutdown,

    /// <summary>
    ///     The profile's or the device's access changed — its PIN was set, changed or removed, its rating or library
    ///     limits (or household flag) changed, it was disabled, or the device's tokens were minted for another profile, or a save found
    ///     the profile no longer allowed to write the title → <c>"access"</c>: a player recreates the session at its position, and the
    ///     create checks access again.
    /// </summary>
    Access,
}

/// <summary> Tunables of playback sessions. </summary>
public sealed class PlaybackSessionOptions
{
    /// <summary> <c>heartbeatSeconds</c> told to clients: how often they report progress. </summary>
    public int HeartbeatSeconds { get; init; } = 10;

    /// <summary>
    ///     Session lease: a session without a progress report for this long expires. Only progress renews it. The module's own
    ///     instance follows <see cref="MediaServerSettings.PlaybackLeaseSeconds"/> (settable: a saved value applies at the next report).
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary> How often the sweeper looks for expired sessions (wall clock). </summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     How long a create or PATCH that selects an image subtitle waits to check it can be
    ///     burned in (the track's one-time extraction, shared with the chunks, and its index). A malformed, empty or
    ///     over-bounds track found in time answers <c>422 subtitle_burnin_unavailable</c> (a default choice is dropped instead);
    ///     one not checked in time (a multi-GB file) is caught by its first chunk, whose segments then answer the same.
    /// </summary>
    public TimeSpan BurnInCheckWait { get; init; } = TimeSpan.FromMilliseconds(600);

    /// <summary> How long an ended session's id still answers <c>410 session_expired</c> to its owner (then <c>404</c>). </summary>
    public TimeSpan TombstoneLifetime { get; init; } = TimeSpan.FromHours(6);

    /// <summary> Most remembered ended sessions (oldest forgotten first). </summary>
    public int MaxTombstones { get; init; } = 10_000;

    /// <summary>
    ///     After a PATCH replaced a session's renditions, the old ones keep answering this long (requests already on the
    ///     wire finish) before they are closed.
    /// </summary>
    public TimeSpan ReplacedRenditionGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary> Positions under this are not saved as a resume point (a play that just started; mock: 10 s). </summary>
    public double MinimumResumeSeconds { get; init; } = 10;

    /// <summary> Longest the master playlist waits for the Original's init (its codec string) before answering <c>503</c>. </summary>
    public TimeSpan MasterInitTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    ///     How long a Direct Stream create waits for the one-time video packet scan of a Matroska
    ///     file whose index counts container bytes (every interleaved track), so its Original declares, and its rungs are
    ///     planned under, the video's own rate. A longer scan keeps running (and is kept for the file's next sessions) while this
    ///     session plays on the container estimate. A PATCH never waits.
    /// </summary>
    /// <remarks>
    ///     1 s (the start target is 1–2 s on proper hardware) — a fixed wait on the first play of every Matroska title Direct
    ///     Streamed; a scan the measured read rate cannot finish within it is not waited for at all (about 1 GB on this test
    ///     Mac's ffprobe, 2–3 GB on fast NVMe).
    /// </remarks>
    public TimeSpan VideoBytesScanWait { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
///     What a session currently plays: one version of the item, decided for the client's profile and options, with its
///     engine stream set (HLS) and its source lease. Immutable; a PATCH that changes renditions builds a new one and swaps
///     it into <see cref="PlaybackSession.Playback"/>.
/// </summary>
public sealed class SessionPlayback
{
    /// <summary> The version played (a detached snapshot of its <c>LibraryFile</c> row, resolved through the profile's policy). </summary>
    public required LibraryFile File { get; init; }

    /// <summary> Its playback facts. </summary>
    public required PlaybackSource Source { get; init; }

    /// <summary> The decider's verdict. </summary>
    public required PlaybackDecision Decision { get; init; }

    /// <summary> The validated device profile the decision was made for (kept for PATCH). </summary>
    public required DeviceProfile Profile { get; init; }

    /// <summary> Request options (audio, quality, cap) the decision was made with. </summary>
    public required PlaybackOptions Options { get; init; }

    /// <summary> The plan (HLS only). </summary>
    public SegmentPlan? Plan { get; init; }

    /// <summary> The keyframe index the plan came from (HLS with an index; copy bandwidth estimates). </summary>
    public KeyframeIndex? Index { get; init; }

    /// <summary> The engine's renditions (HLS only). </summary>
    public PlaybackStreamSet? Set { get; init; }

    /// <summary> The source lease (disposed when this playback is no longer used). </summary>
    public required IDisposable Lease { get; init; }

    /// <summary> Its share of the admission budgets (released when this playback is discarded or replaced). </summary>
    public IDisposable? Reservation { get; init; }

    /// <summary> <c>encode</c>, <c>bandwidth</c> or <c>cache</c> when admission dropped rungs of its ladder (contract <c>transcode.limitedBy</c>). </summary>
    public string? LimitedBy { get; init; }

    /// <summary> The version's subtitle tracks. </summary>
    public IReadOnlyList<StoredSubtitleStream> Subtitles { get; init; } = [];

    /// <summary> The selected subtitle id, or null for none (a PATCH may change it in place: subtitles are client-side). </summary>
    public string? SubtitleId { get; set; }

    /// <summary> Where this playback started (playback time t). </summary>
    public double StartSeconds { get; init; }

    /// <summary> Credits marker (completion), if known, in this playback's time. </summary>
    public double? CreditsStartSeconds { get; init; }

    /// <summary> The file's detected intro and credits (source timestamps), when its season was matched (<c>MarkerAnalyzer</c>). </summary>
    public Snacks.MediaServer.Playback.Markers.DetectedMarkers? DetectedMarkers { get; init; }

    /// <summary>
    ///     Source PTS of this playback's time 0: the plan's origin for HLS (<c>SegmentPlan.Origin</c>), 0 for Direct Play
    ///     (Chromium shows source PTS). Chapters, markers, the duration and every position of this playback are
    ///     <c>source PTS − TimelineShift</c>.
    /// </summary>
    public double TimelineShift => Plan?.Origin ?? 0;

    /// <summary>
    ///     What to subtract from a position of this playback to get the stored resume position, which is measured from
    ///     the version's container start (<c>source PTS − start_time</c>) so it means the same for every version and
    ///     method and compares with the item's duration.
    /// </summary>
    public double StoreOffset => (Source.StartTimeSeconds is { } start && double.IsFinite(start) ? start : 0) - TimelineShift;

    /// <summary> The end of this playback's timeline (its <c>durationSeconds</c>). </summary>
    public double TimelineEnd => Source.TimelineEnd - TimelineShift;

    /// <summary> A stored resume position as a position of this playback. </summary>
    /// <param name="stored"> Seconds from the container start. </param>
    public double FromStored(double stored) => stored + StoreOffset;

    /// <summary> A position of this playback as a stored resume position. </summary>
    /// <param name="position"> Playback time of this playback. </param>
    public double ToStored(double position) => position - StoreOffset;

    /// <summary> Cancelled when this playback is discarded: background work for it (the subtitle pre-warm) stops. </summary>
    public CancellationTokenSource Lifetime { get; } = new();

    /// <summary> The response view of this playback (the contract session shape, built by the API layer). </summary>
    public object? View { get; set; }

    /// <summary> The master playlist, once built (cached: it never changes for a stream set). </summary>
    internal string? MasterText { get; set; }

    /// <summary> The media playlist every rendition with one <c>EXT-X-MAP</c> shares (same plan), once built. </summary>
    internal string? MediaText { get; set; }

    /// <summary> The media playlist of per-segment-init renditions (<c>init/{n}.mp4</c> before every segment), once built. </summary>
    internal string? PerSegmentMediaText { get; set; }

    /// <summary> Direct Play, Direct Stream or Transcode. </summary>
    public PlaybackMethod Method => Decision.Method;

    /// <summary> Whether this playback is HLS. </summary>
    public bool IsHls => Set != null;

    /// <summary> Same renditions (and method) as <paramref name="other"/>: nothing would change for the client's player. </summary>
    /// <param name="other"> Another playback. </param>
    public bool SameRenditionsAs(SessionPlayback other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Method != other.Method || File.Id != other.File.Id) return false;
        if (Method == PlaybackMethod.DirectPlay) return Decision.SelectedAudioIndex == other.Decision.SelectedAudioIndex;
        if (Set == null || other.Set == null) return false;
        static string Keys(PlaybackStreamSet set) => string.Join('|', set.Video.Select(v => v.VariantId + "=" + v.Key).Concat(set.Audio.Select(a => a.AudioStreamIndex + "=" + a.Key)));
        return Keys(Set) == Keys(other.Set);
    }
}

/// <summary>
///     One in-memory playback session: who plays what on which device, its current
///     <see cref="SessionPlayback"/>, its lease (renewed only by progress reports) and its accounting. Sessions are never
///     persisted; a <c>PlaybackHistory</c> row is written when one ends.
/// </summary>
public sealed class PlaybackSession
{
    private readonly object _sync = new();
    private SessionPlayback _playback;
    private DateTime _expiresAt;
    private double _position;
    private bool _played;
    private bool _countedPlay;
    private int _progressReports;
    private PlaybackEndReason? _endReason;
    private bool? _endTokenRevoked;
    private bool? _endPinRequired;
    private string? _endSignedOut;

    /// <summary> Creates a session. </summary>
    /// <param name="id"> Session id (<see cref="NewId"/>). </param>
    /// <param name="principal"> The creating request's access principal (kept for progress saves and policy queries). </param>
    /// <param name="deviceName"> Its device's name. </param>
    /// <param name="item"> The movie or episode. </param>
    /// <param name="playback"> What it plays first. </param>
    /// <param name="startedAt"> UTC creation time. </param>
    /// <param name="expiresAt"> UTC lease end. </param>
    public PlaybackSession(string id, PlayerPrincipal principal, string deviceName, PlaybackItem item, SessionPlayback playback, DateTime startedAt, DateTime expiresAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(playback);
        Id         = id;
        Principal  = principal;
        DeviceName = deviceName;
        Item       = item;
        _playback  = playback;
        StartedAt  = startedAt;
        StartPosition = playback.StartSeconds;
        _position  = playback.StartSeconds;
        _expiresAt = expiresAt;
        Saved      = new ProgressMark(Math.Max(0, playback.ToStored(playback.StartSeconds)), startedAt);
    }

    /// <summary>
    ///     The stored position this session last wrote — at first the one it started at — and when. A save at
    ///     the same place is skipped (a paused player keeps renewing its lease without moving the profile's resume point),
    ///     and its tombstone keeps the mark for a late final position (<see cref="EndedPlaybackSession.Saved"/>).
    /// </summary>
    public ProgressMark Saved { get; }

    /// <summary> <c>ps_</c> + 22 base62 characters (131 bits): matches the shell's <c>^[A-Za-z0-9_-]{8,128}$</c>. </summary>
    public string Id { get; }

    /// <summary> The creating principal (profile, device, policy). </summary>
    public PlayerPrincipal Principal { get; }

    /// <summary> The profile that owns the session (hot paths compare the request's profile with it). </summary>
    public int UserId => Principal.UserId;

    /// <summary> The device it plays on. </summary>
    public int DeviceId => Principal.DeviceId;

    /// <summary> The device's name (for <c>/me/sessions</c> and <c>stream_limit</c>). </summary>
    public string DeviceName { get; }

    /// <summary> The item played. </summary>
    public PlaybackItem Item { get; }

    /// <summary> UTC creation time. </summary>
    public DateTime StartedAt { get; }

    /// <summary> Where the session started (playback time t). </summary>
    public double StartPosition { get; }

    /// <summary> The current playback. </summary>
    public SessionPlayback Playback
    {
        get { lock (_sync) return _playback; }
    }

    /// <summary> UTC lease end. </summary>
    public DateTime ExpiresAt
    {
        get { lock (_sync) return _expiresAt; }
    }

    /// <summary> Last known position (playback time t). </summary>
    public double Position
    {
        get { lock (_sync) return _position; }
    }

    /// <summary> Whether anything was played (a progress report or a served media request): only then is history written. </summary>
    public bool Played
    {
        get { lock (_sync) return _played; }
    }

    /// <summary> Progress reports received. </summary>
    public int ProgressReports
    {
        get { lock (_sync) return _progressReports; }
    }

    /// <summary> Whether this session already counted its play (a completion counts once per session). </summary>
    public bool CountedPlay
    {
        get { lock (_sync) return _countedPlay; }
    }

    /// <summary> Why it ended, or null while it lives. </summary>
    public PlaybackEndReason? EndReason
    {
        get { lock (_sync) return _endReason; }
    }

    /// <summary> Whether it ended. </summary>
    public bool IsEnded => EndReason != null;

    /// <summary>
    ///     For an end <c>access</c> or <c>revoked</c>, whether the change that ended it revoked this device's
    ///     access token for the session's profile (so a recreate with it answers <c>401</c>: the client re-authenticates first); null for any
    ///     other end, or while it lives.
    /// </summary>
    public bool? EndTokenRevoked
    {
        get { lock (_sync) return _endTokenRevoked; }
    }

    /// <summary>
    ///     With <see cref="EndTokenRevoked"/> true, whether signing back in to the session's profile needs its PIN
    ///     — known when the end came from a change to that profile itself (a PIN set, changed or removed, its limits, …): true when it has a PIN
    ///     now; null otherwise (the change did not touch the profile's PIN: a client's own knowledge of it stands).
    /// </summary>
    public bool? EndPinRequired
    {
        get { lock (_sync) return _endPinRequired; }
    }

    /// <summary>
    ///     With <see cref="EndTokenRevoked"/> true, whether the end left the session's device unable to mint any
    ///     token for its profile — <c>device</c> (the device was signed out) or <c>profile</c> (the device may no longer use the profile); null
    ///     when one can be minted. Never set beside <see cref="EndPinRequired"/>.
    /// </summary>
    public string? EndSignedOut
    {
        get { lock (_sync) return _endSignedOut; }
    }

    /// <summary> When a <c>playing</c> report last moved the position on (by more than <see cref="AdvanceSeconds"/>); null if none did. </summary>
    public DateTime? AdvancedPlayingAt
    {
        get { lock (_sync) return _advancedPlayingAt; }
    }

    /// <summary> How far a <c>playing</c> report must move the position on to count as playing (not stuck). </summary>
    internal const double AdvanceSeconds = 0.5;

    private DateTime? _advancedPlayingAt;
    private Engine.PlaybackClientState? _lastReportState;
    private long _lastReportSequence;
    private static long s_reportSequence;

    /// <summary>
    ///     The state its latest progress report said, and that report's place among every session's reports
    ///     (a sequence: later is larger; 0 = none yet) — the owner's playing rule refuses a renewal while the latest report of a device's live
    ///     sessions of the profile said <c>paused</c>.
    /// </summary>
    public (Engine.PlaybackClientState? State, long Sequence) LastReport
    {
        get { lock (_sync) return (_lastReportState, _lastReportSequence); }
    }

    /// <summary> Records a progress report: position, lease renewal. </summary>
    /// <param name="positionSeconds"> Playback time t. </param>
    /// <param name="expiresAt"> The new lease end. </param>
    /// <param name="playingAt"> When the report said <c>playing</c> (null otherwise). </param>
    /// <param name="state"> The state it said (null: not given). </param>
    internal void Report(double positionSeconds, DateTime expiresAt, DateTime? playingAt = null, Engine.PlaybackClientState? state = null)
    {
        lock (_sync)
        {
            if (state != null)
            {
                _lastReportState    = state;
                _lastReportSequence = Interlocked.Increment(ref s_reportSequence);
            }
            if (playingAt is { } at && positionSeconds > _position + AdvanceSeconds) _advancedPlayingAt = at;
            _position = positionSeconds;
            _expiresAt = expiresAt;
            _played = true;
            _progressReports++;
        }
    }

    /// <summary> Records a position without renewing the lease (PATCH, DELETE). </summary>
    /// <param name="positionSeconds"> Playback time t. </param>
    internal void Move(double positionSeconds)
    {
        lock (_sync) _position = positionSeconds;
    }

    /// <summary> A media request was served (counts as played for history). </summary>
    internal void MarkPlayed()
    {
        lock (_sync) _played = true;
    }

    /// <summary> Marks the play as counted (once per session). </summary>
    internal void MarkCounted()
    {
        lock (_sync) _countedPlay = true;
    }

    /// <summary>
    ///     Whether a progress report at <paramref name="now"/> in <paramref name="state"/> is saved to the database: the
    ///     first one, a changed state (pause, resume) or one at least <see cref="ProgressSaveInterval"/> after the last
    ///     save. Records the save when it says yes.
    /// </summary>
    /// <param name="now"> The session clock. </param>
    /// <param name="state"> The reported client state. </param>
    internal bool ShouldSaveProgress(DateTime now, Engine.PlaybackClientState state)
    {
        lock (_sync)
        {
            if (_lastSavedState == state && now - _lastSavedAt < ProgressSaveInterval) return false;
            _lastSavedAt    = now;
            _lastSavedState = state;
            return true;
        }
    }

    /// <summary> Shortest interval between two progress saves of one session in the same state. </summary>
    internal static readonly TimeSpan ProgressSaveInterval = TimeSpan.FromSeconds(2);

    private DateTime _lastSavedAt = DateTime.MinValue;
    private Engine.PlaybackClientState? _lastSavedState;

    /// <summary> Swaps the playback (PATCH); returns the previous one. Refused once ended. </summary>
    /// <param name="next"> The new playback. </param>
    internal SessionPlayback? Swap(SessionPlayback next)
    {
        lock (_sync)
        {
            if (_endReason != null) return null;
            var previous = _playback;
            _playback = next;
            return previous;
        }
    }

    /// <summary> Marks the session ended; <see langword="false"/> when it already was. </summary>
    /// <param name="reason"> Why. </param>
    /// <param name="tokenRevoked"> <see cref="EndTokenRevoked"/>. </param>
    /// <param name="pinRequired"> <see cref="EndPinRequired"/> (kept only with <paramref name="tokenRevoked"/> true). </param>
    /// <param name="signedOut"> <see cref="EndSignedOut"/> (kept only with <paramref name="tokenRevoked"/> true; then no PIN). </param>
    internal bool TryEnd(PlaybackEndReason reason, bool? tokenRevoked = null, bool? pinRequired = null, string? signedOut = null)
    {
        lock (_sync)
        {
            if (_endReason != null) return false;
            _endReason = reason;
            _endTokenRevoked = tokenRevoked;
            _endSignedOut = tokenRevoked == true ? signedOut : null;
            _endPinRequired = tokenRevoked == true && _endSignedOut == null ? pinRequired : null;
        }
        StartTimeline?.Ended();                                   // its start line, if no media was ever served
        return true;
    }

    /// <summary> The timeline of this session's start (one Information line per session). </summary>
    public PlaybackStartTimeline? StartTimeline { get; internal set; }

    /// <summary> A new session id: <c>ps_</c> + 22 base62 characters from a CSPRNG (≥ 128 bits). </summary>
    public static string NewId() => "ps_" + RandomBase62(22);

    /// <summary> Whether <paramref name="id"/> has the session id shape (checked before any lookup). </summary>
    /// <param name="id"> A URL segment. </param>
    public static bool IsValidId(string? id)
        => id is { Length: 25 } && id.StartsWith("ps_", StringComparison.Ordinal) && id.AsSpan(3).IndexOfAnyExcept(Base62) < 0;

    private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private static string RandomBase62(int length)
    {
        Span<char> chars = stackalloc char[length];
        Span<byte> one = stackalloc byte[1];
        for (var i = 0; i < length;)
        {
            RandomNumberGenerator.Fill(one);
            if (one[0] >= 248) continue;   // 248 = 4 × 62: rejection keeps the alphabet uniform
            chars[i++] = Base62[one[0] % 62];
        }
        return new string(chars);
    }
}

/// <summary> The catalog item a session plays (facts captured at creation; the session never re-reads the catalog). </summary>
/// <param name="Id"> Item id. </param>
/// <param name="Type"> Movie or episode. </param>
/// <param name="Title"> Title (history snapshot). </param>
/// <param name="DurationSeconds"> The item's duration (completion threshold, as the user-state rules use it). </param>
public sealed record PlaybackItem(int Id, CatalogItemType Type, string Title, double? DurationSeconds);

/// <summary> What remains of an ended session: its owner and why it ended (answers <c>410 session_expired</c>). </summary>
/// <param name="UserId"> The owner. </param>
/// <param name="ItemId"> The item it played. </param>
/// <param name="FileId"> The version it played last. </param>
/// <param name="Reason"> Why it ended. </param>
/// <param name="EndedAt"> UTC end. </param>
public sealed record EndedPlaybackSession(int UserId, int ItemId, int FileId, PlaybackEndReason Reason, DateTime EndedAt)
{
    private int _lateFrameTaken;

    /// <summary> The session's id — a late final position it writes names it as its writer. </summary>
    public string? SessionId { get; init; }

    /// <summary> <see cref="PlaybackSession.EndTokenRevoked"/> of the session (the <c>410</c> carries it). </summary>
    public bool? TokenRevoked { get; init; }

    /// <summary> <see cref="PlaybackSession.EndPinRequired"/> of the session (the <c>410</c> carries it). </summary>
    public bool? PinRequired { get; init; }

    /// <summary> <see cref="PlaybackSession.EndSignedOut"/> of the session (the <c>410</c> carries it). </summary>
    public string? SignedOut { get; init; }

    /// <summary> <see cref="SessionPlayback.StoreOffset"/> of the playback that ended (a late final position is converted with it). </summary>
    public double StoreOffset { get; init; }

    /// <summary>
    ///     The ended session's <see cref="PlaybackSession.Saved"/> (the same instance, so a save still in flight when
    ///     it ended is seen). A late final position at that place is skipped, and any other is written only while no other write
    ///     played the title after it (<c>LastPlayedAt</c> not later than <see cref="ProgressMark.At"/>). <see langword="null"/>
    ///     (a tombstone made elsewhere): no such check.
    /// </summary>
    public ProgressMark? Saved { get; init; }

    /// <summary>
    ///     True the first time only — a late final position for this ended session asks for one resume frame,
    ///     however often a client sends one (the position itself is saved every time).
    /// </summary>
    public bool TakeLateFrame() => Interlocked.Exchange(ref _lateFrameTaken, 1) == 0;
}

/// <summary>
///     Where a playback session last wrote the profile's resume point (stored position, from the container start)
///     and when (the session clock, read after the write returned, so the row's <c>LastPlayedAt</c> of that write is never
///     later). Shared by the live session and its tombstone; thread-safe.
/// </summary>
public sealed class ProgressMark
{
    /// <summary> A save closer than this to the last written position does not move the resume point (seconds). </summary>
    public const double Tolerance = 1.0;

    private readonly object _sync = new();
    private double _stored;
    private DateTime _at;

    /// <summary> Creates the mark of a session that starts at <paramref name="stored"/> at <paramref name="at"/>. </summary>
    /// <param name="stored"> The stored position the session starts at. </param>
    /// <param name="at"> When it starts (UTC, session clock). </param>
    public ProgressMark(double stored, DateTime at)
    {
        _stored = stored;
        _at     = at;
    }

    /// <summary> The stored position last written (or started at). </summary>
    public double Stored
    {
        get { lock (_sync) return _stored; }
    }

    /// <summary> When it was written (or the session started). </summary>
    public DateTime At
    {
        get { lock (_sync) return _at; }
    }

    /// <summary> Whether <paramref name="stored"/> is where the session last wrote (within <see cref="Tolerance"/>): nothing to save. </summary>
    /// <param name="stored"> A stored position. </param>
    public bool Unchanged(double stored)
    {
        lock (_sync) return Math.Abs(stored - _stored) < Tolerance;
    }

    /// <summary> Records a write of <paramref name="stored"/> that returned at <paramref name="at"/>. </summary>
    /// <param name="stored"> The stored position written. </param>
    /// <param name="at"> The session clock after the write (UTC). </param>
    public void Record(double stored, DateTime at)
    {
        lock (_sync)
        {
            _stored = stored;
            if (at > _at) _at = at;
        }
    }
}
