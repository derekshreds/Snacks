using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

/// <summary> What the client reports it is doing (the progress report's <c>state</c>). </summary>
public enum PlaybackClientState
{
    /// <summary> Playing: the playhead advances with the wall clock between reports. </summary>
    Playing,

    /// <summary> Paused: the playhead stands still. </summary>
    Paused,

    /// <summary> Buffering: waiting for data (treated like a standing playhead with urgent demand). </summary>
    Buffering,
}

/// <summary> One video variant of a stream set request: a copy (Original) or a transcoded rung. </summary>
/// <param name="VariantId"> <c>orig</c> or the rung id (<c>1080</c> …) — the URL's <c>{variantId}</c>. </param>
/// <param name="Copy"> Copy options (Original). </param>
/// <param name="Transcode"> The rung. </param>
/// <param name="PerSegmentInit"> The rung's playlist names a producer init per segment (<see cref="RenditionDescriptor.PerSegmentInit"/>). </param>
/// <param name="Open">
///     An open rung (<see cref="RenditionDescriptor.IsOpen"/>) — keyed by its declared spec, so producers on cluster nodes
///     may write it; implies <paramref name="PerSegmentInit"/>.
/// </param>
public sealed record VideoRenditionRequest(string VariantId, VideoCopySpec? Copy = null, VideoTranscodeSpec? Transcode = null, bool PerSegmentInit = false, bool Open = false);

/// <summary> Everything the engine needs to serve one playback session's HLS renditions. </summary>
public sealed record PlaybackStreamSetRequest
{
    /// <summary> The owner (the session id) — diagnostics and per-session accounting. </summary>
    public required string OwnerId { get; init; }

    /// <summary> The source, resolved from a <c>LibraryFile</c> the session may play. </summary>
    public required PlaybackInput Input { get; init; }

    /// <summary> The session plan (copy plan for Direct Stream, two-level for transcode-only, fixed without an index). </summary>
    public required SegmentPlan Plan { get; init; }

    /// <summary> <c>PlaybackEnvironment.FfmpegSignature</c> (part of every rendition key). </summary>
    public required string FfmpegSignature { get; init; }

    /// <summary> Video variants (Original copy and/or transcoded rungs). </summary>
    public IReadOnlyList<VideoRenditionRequest> Video { get; init; } = [];

    /// <summary> Audio renditions (every audio track in the playlist). </summary>
    public IReadOnlyList<AudioRenditionSpec> Audio { get; init; } = [];

    /// <summary> Where playback starts (playback time t). </summary>
    public double StartSeconds { get; init; }

    /// <summary> The variant the client will load first (primed at open); null = the first video variant. </summary>
    public string? InitialVariantId { get; init; }

    /// <summary> The audio track the client will load first (ffprobe stream index); null = the first audio rendition. </summary>
    public int? InitialAudioStreamIndex { get; init; }

    /// <summary> The source's class for measured encode speeds (<c>PlaybackEncoderRegistry.SourceClassOf</c>); null = not recorded. </summary>
    public string? SourceClass { get; init; }

    /// <summary>
    ///     For a fixed plan made without a keyframe index (the file's packet scan had not run), reads the index now (joining a
    ///     scan under way). The engine calls it at most once per rendition, when a chunk found no frame to start
    ///     from — keyframes farther apart than any preroll — and seeks by the index from then on. Null = no index can be read.
    /// </summary>
    public Func<CancellationToken, Task<Keyframes.KeyframeIndex?>>? IndexScan { get; init; }
}

/// <summary> One rendition of a stream set, as the session layer addresses it in URLs. </summary>
public sealed class RenditionHandle
{
    internal RenditionHandle(RenditionDescriptor descriptor, string? variantId, int? audioStreamIndex)
    {
        Descriptor       = descriptor;
        VariantId        = variantId;
        AudioStreamIndex = audioStreamIndex;
    }

    /// <summary> The rendition. </summary>
    public RenditionDescriptor Descriptor { get; }

    /// <summary> Cache key = the URL slot <c>{planHash}</c>. </summary>
    public string Key => Descriptor.Key;

    /// <summary> Copy video, transcoded video or audio. </summary>
    public RenditionKind Kind => Descriptor.Kind;

    /// <summary> Video variant id (<c>orig</c>, <c>1080</c> …); null for audio. </summary>
    public string? VariantId { get; }

    /// <summary> ffprobe stream index of an audio rendition; null for video. </summary>
    public int? AudioStreamIndex { get; }
}

/// <summary>
///     The engine's view of one playback session: its renditions and its demand (playhead, window, the video and audio
///     rendition the client is fetching). Obtained from <see cref="PlaybackEngine.Open"/>; closed with
///     <see cref="PlaybackEngine.CloseAsync"/>. Demand members are guarded by the scheduler's lock.
/// </summary>
public sealed class PlaybackStreamSet
{
    internal PlaybackStreamSet(string id, PlaybackStreamSetRequest request, IReadOnlyList<RenditionHandle> video, IReadOnlyList<RenditionHandle> audio)
    {
        Id      = id;
        OwnerId = request.OwnerId;
        SourceClass = request.SourceClass;
        Input   = request.Input;
        Plan    = request.Plan;
        Video   = video;
        Audio   = audio;
    }

    /// <summary> Engine-assigned id (<c>ss_</c> + 22 base62). </summary>
    public string Id { get; }

    /// <summary> The owner (session id). </summary>
    public string OwnerId { get; }

    /// <summary> The source's class for measured encode speeds, if known. </summary>
    public string? SourceClass { get; }

    /// <summary> The source. </summary>
    public PlaybackInput Input { get; }

    /// <summary> The plan every rendition shares. </summary>
    public SegmentPlan Plan { get; }

    /// <summary> Video renditions, in request order. </summary>
    public IReadOnlyList<RenditionHandle> Video { get; }

    /// <summary> Audio renditions, in request order. </summary>
    public IReadOnlyList<RenditionHandle> Audio { get; }

    /// <summary> Whether the set was closed. </summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>
    ///     The video variant the client is fetching now (the engine's active video rendition: the last one requested, or the
    ///     reported <c>variantId</c>); null before any request. A snapshot read outside the scheduler's lock (a burn-in PATCH
    ///     primes the same rung of the new ladder).
    /// </summary>
    public string? ActiveVideoVariantId
    {
        get
        {
            var active = ActiveVideo;
            return active == null ? null : Video.FirstOrDefault(v => string.Equals(v.Key, active.Descriptor.Key, StringComparison.Ordinal))?.VariantId;
        }
    }

    /// <summary> The video rendition of <paramref name="variantId"/> whose key is <paramref name="key"/>, if any. </summary>
    /// <param name="variantId"> URL variant id. </param>
    /// <param name="key"> URL plan-hash slot. </param>
    public RenditionHandle? FindVideo(string variantId, string key)
        => Video.FirstOrDefault(v => string.Equals(v.VariantId, variantId, StringComparison.Ordinal) && string.Equals(v.Key, key, StringComparison.Ordinal));

    /// <summary> The audio rendition of stream <paramref name="streamIndex"/> whose key is <paramref name="key"/>, if any. </summary>
    /// <param name="streamIndex"> URL audio index. </param>
    /// <param name="key"> URL plan-hash slot. </param>
    public RenditionHandle? FindAudio(int streamIndex, string key)
        => Audio.FirstOrDefault(a => a.AudioStreamIndex == streamIndex && string.Equals(a.Key, key, StringComparison.Ordinal));

    /******************************************************************
     *  Demand (scheduler lock)
     ******************************************************************/

    private int _closed;

    internal void MarkClosed() => Volatile.Write(ref _closed, 1);

    /// <summary> Registry records of every rendition, by key. </summary>
    internal Dictionary<string, RenditionState> States { get; } = new(StringComparer.Ordinal);

    internal double Playhead { get; set; }
    internal double PlayheadAt { get; set; }
    internal PlaybackClientState ClientState { get; set; } = PlaybackClientState.Playing;

    /// <summary> The next segment/init request sets the playhead (after open, PATCH and seek). </summary>
    internal bool ResetPending { get; set; } = true;

    /// <summary> The next transcode chunk is a first chunk (1–2 segments) — after open and seeks. </summary>
    internal bool FreshStart { get; set; } = true;

    internal RenditionState? ActiveVideo { get; set; }
    internal RenditionState? ActiveAudio { get; set; }

    /// <summary> When a request last made a video / audio rendition active (scheduler clock; requests win over reports). </summary>
    internal double VideoRequestedAt { get; set; } = double.MinValue;
    internal double AudioRequestedAt { get; set; } = double.MinValue;

    internal double OpenedAt { get; init; }

    /// <summary>
    ///     The last segment index requested per kind (video / audio; every rendition of a set shares the plan), −1 before
    ///     the first: a request at most two segments past it is the client buffering ahead, never a seek.
    /// </summary>
    internal int LastVideoIndex { get; set; } = -1;
    internal int LastAudioIndex { get; set; } = -1;

    /// <summary> When an implicit seek last moved this set's playhead (scheduler clock). </summary>
    internal double LastImplicitSeekAt { get; set; } = double.MinValue;

    /// <summary> The request that made the last implicit seek (a new one may follow at once when it was abandoned). </summary>
    internal SegmentWaiter? ImplicitSeekWaiter { get; set; }

    /// <summary> When an urgent job of this set last stopped another set's encode-ahead (scheduler clock). </summary>
    internal double LastPreemptionAt { get; set; } = double.MinValue;

    /// <summary> When an imminent (non-urgent) chunk of this set last stopped another set's encode-ahead (scheduler clock). </summary>
    internal double LastImminentPreemptionAt { get; set; } = double.MinValue;

    /// <summary> Requests of this set waiting inside the engine now (bounded per set). </summary>
    internal int Waiting { get; set; }

    /// <summary>
    ///     This set's capacity answers by rendition key and index (−1: the init) — when its client is expected back
    ///     (the answer's <c>Retry-After</c> plus a slack, scheduler clock) and whether that expectation still stands (<see cref="PollWindow"/>).
    ///     A rung the client polls is not one it left: the scheduler counts a standing expectation as demand. Guarded by the scheduler's lock.
    /// </summary>
    internal Dictionary<(string Key, int Index), PollWindow> Polls { get; } = [];

    /// <summary>
    ///     A PATCH replaced this set: it still answers requests for a short grace, but gets no encode-ahead of its own.
    /// </summary>
    internal bool Retired { get; set; }

    /// <summary>
    ///     Speed of this set's transcode chunks (media seconds per wall second, EWMA with weight
    ///     <see cref="TranscodeSpeedWeight"/> over the chunks it started that wrote at least two segments, as the device ran
    ///     them — not normalized for sharing); null until one finished. Admin "Now playing" shows it.
    /// </summary>
    internal double? TranscodeSpeed { get; private set; }

    /// <summary> Transcode chunks folded into <see cref="TranscodeSpeed"/>. </summary>
    internal int TranscodeChunksMeasured { get; private set; }

    /// <summary> EWMA weight of a new chunk in <see cref="TranscodeSpeed"/>. </summary>
    internal const double TranscodeSpeedWeight = 0.3;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<PlaybackProducerKey, int> _producers = new();

    /// <summary>
    ///     Transcoded segments this set's chunks wrote, per producer (<c>local</c> or a node's host name) — the history row's
    ///     <c>VideoNode</c>. Safe to read off the scheduler's lock.
    /// </summary>
    public IReadOnlyDictionary<string, int> ProducerSegments
    {
        get
        {
            var byName = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (key, segments) in _producers) byName[key.Producer] = byName.GetValueOrDefault(key.Producer) + segments;
            return byName;
        }
    }

    /// <summary> The producer that wrote most of this set's transcoded segments, or null when none was written. </summary>
    public string? MainProducer
    {
        get
        {
            var byName = ProducerSegments;
            return byName.Count == 0 ? null : byName.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).First().Key;
        }
    }

    /// <summary>
    ///     The same tally per producer <b>and</b> device and encoder (the admin node mix: which node or this host, on
    ///     which device, wrote how many of this set's transcoded segments), most segments first. Safe to read off the lock.
    /// </summary>
    public IReadOnlyList<PlaybackProducerSegments> ProducerMix
        => _producers.Select(p => new PlaybackProducerSegments(p.Key, p.Value))
                     .OrderByDescending(p => p.Segments).ThenBy(p => p.Key.Producer, StringComparer.Ordinal)
                     .ThenBy(p => p.Key.Device, StringComparer.Ordinal).ThenBy(p => p.Key.Encoder, StringComparer.Ordinal).ToList();

    /// <summary> Counts one transcoded segment of <paramref name="producer"/> (bounded: at most 64 producers are told apart). </summary>
    internal void CountProducer(PlaybackProducerKey producer)
    {
        if (_producers.Count >= 64 && !_producers.ContainsKey(producer)) return;
        _producers.AddOrUpdate(producer, 1, (_, n) => n + 1);
    }

    /// <summary> Folds one finished chunk's speed into <see cref="TranscodeSpeed"/> (scheduler lock). </summary>
    /// <param name="speed"> Media seconds per wall second. </param>
    internal void RecordTranscodeSpeed(double speed)
    {
        if (!(speed > 0) || !double.IsFinite(speed)) return;
        TranscodeSpeed = TranscodeSpeed is { } old ? old * (1 - TranscodeSpeedWeight) + speed * TranscodeSpeedWeight : speed;
        TranscodeChunksMeasured++;
    }
}

/// <summary>
///     One capacity answer a stream set's client got for a rendition's segment (or init) — until when (scheduler
///     clock) its retry counts as a retry, and whether the client is still expected back (a fresh request for another rendition of the same
///     kind, or a seek, says it moved on). Guarded by the scheduler's lock.
/// </summary>
internal sealed class PollWindow
{
    /// <summary> The answer's <c>Retry-After</c> plus the slack, after the answer (scheduler clock). </summary>
    public double Until { get; set; }

    /// <summary> Whether the client is still expected back (the scheduler counts it as demand until <see cref="Until"/>). </summary>
    public bool Expected { get; set; }

    /// <summary> Whether the rendition is a video one (a fresh request of another rendition of its kind is a switch). </summary>
    public bool Video { get; init; }

    /// <summary> When it was last answered (scheduler clock): at a set's cap the window answered longest ago gives way. </summary>
    public double AnsweredAt { get; set; }
}
