using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Planning;

namespace Snacks.MediaServer.Playback.Engine;

/// <summary> What a rendition is made of. </summary>
public enum RenditionKind
{
    /// <summary> The source video stream copied (Direct Stream "Original"): a continuous run restartable at k. </summary>
    VideoCopy,

    /// <summary> A transcoded H.264 rung: independent chunk jobs. </summary>
    VideoTranscode,

    /// <summary> An audio rendition, copied or encoded to AAC: a continuous run restartable at k. </summary>
    Audio,
}

/// <summary>
///     One rendition of one file version on one plan: everything needed to produce any of its segments, and the cache
///     key that names them. Two sessions that resolve to the same key share segments (one encode serves both).
/// </summary>
public sealed class RenditionDescriptor
{
    private RenditionDescriptor(string key, RenditionKind kind, PlaybackInput input, SegmentPlan plan,
                                VideoCopySpec? copy, VideoTranscodeSpec? transcode, AudioRenditionSpec? audio, bool perSegmentInit = false, bool open = false)
    {
        PerSegmentInit = perSegmentInit || open;
        IsOpen    = open;
        Key       = key;
        Kind      = kind;
        Input     = input;
        Plan      = plan;
        PlanHash  = plan.Hash;
        Boundaries = plan.Boundaries;
        VideoCopy = copy;
        Transcode = transcode;
        Audio     = audio;
    }

    /// <summary>
    ///     Cache key (<see cref="RenditionKeys"/>): plan hash, file version, byte-relevant parameters, splitter version
    ///     and ffmpeg build. It is also the URL slot <c>{planHash}</c> of the rendition's playlist and segments.
    /// </summary>
    public string Key { get; }

    /// <summary> Copy video, transcoded video or audio. </summary>
    public RenditionKind Kind { get; }

    /// <summary> The source file (version + absolute path). </summary>
    public PlaybackInput Input { get; }

    /// <summary> The segment plan every segment index refers to. </summary>
    public SegmentPlan Plan { get; }

    /// <summary> <see cref="SegmentPlan.Hash"/>, computed once. </summary>
    public string PlanHash { get; }

    /// <summary> Copy options (<see cref="RenditionKind.VideoCopy"/>). </summary>
    public VideoCopySpec? VideoCopy { get; }

    /// <summary> The rung (<see cref="RenditionKind.VideoTranscode"/>). </summary>
    public VideoTranscodeSpec? Transcode { get; }

    /// <summary> The audio rendition (<see cref="RenditionKind.Audio"/>). </summary>
    public AudioRenditionSpec? Audio { get; }

    /// <summary>
    ///     Whether segments of this transcoded rung may come from producers with different inits: each segment records its
    ///     producer's init, and the media playlist names <c>init/{n}.mp4</c> per segment.
    ///     Decided before the playlist is served (an init-unstable encoder, cluster placement) and part of the key, so a rung with
    ///     one shared <c>EXT-X-MAP</c> never receives a second producer's segments.
    /// </summary>
    public bool PerSegmentInit { get; }

    /// <summary>
    ///     An <b>open</b> transcoded rung — keyed by its declared output
    ///     (<see cref="RenditionKeys.OpenVideo"/>), so any capable producer on any cluster node may write its segments (each
    ///     with its own init: always <see cref="PerSegmentInit"/>). A pinned rung (false) is written by this host's encoder only.
    /// </summary>
    public bool IsOpen { get; }

    /// <summary> Number of segments. </summary>
    public int Count => Boundaries.Length;

    /// <summary> Whether segments come from continuous runs (copy video, audio) rather than bounded chunks. </summary>
    public bool IsContinuous => Kind != RenditionKind.VideoTranscode;

    /// <summary> Whether this is a video rendition. </summary>
    public bool IsVideo => Kind != RenditionKind.Audio;

    private double[] Boundaries { get; }

    /// <summary> Playback time where segment <paramref name="n"/> starts. </summary>
    /// <param name="n"> Segment index. </param>
    public double StartOf(int n) => Boundaries[n];

    /// <summary> Playback time where segment <paramref name="n"/> ends. </summary>
    /// <param name="n"> Segment index. </param>
    public double EndOf(int n) => n + 1 < Boundaries.Length ? Boundaries[n + 1] : Plan.Duration;

    /// <summary> A copy (Original) video rendition. Needs a <see cref="SegmentPlanMode.Copy"/> plan. </summary>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> The session plan. </param>
    /// <param name="spec"> Copy options. </param>
    /// <param name="ffmpegSignature"> The ffmpeg build identity (<see cref="PlaybackEnvironment.FfmpegSignature"/>). </param>
    /// <exception cref="ArgumentException"> The plan is not a copy plan (copy runs cut on source keyframes). </exception>
    public static RenditionDescriptor ForCopy(PlaybackInput input, SegmentPlan plan, VideoCopySpec spec, string ffmpegSignature)
    {
        Validate(input, plan);
        ArgumentNullException.ThrowIfNull(spec);
        if (plan.Mode != SegmentPlanMode.Copy)
            throw new ArgumentException($"A copy rendition needs a copy plan (this one is {plan.Mode}).", nameof(plan));
        return new RenditionDescriptor(RenditionKeys.Video(input.Version, plan, spec, ffmpegSignature), RenditionKind.VideoCopy, input, plan, spec, null, null);
    }

    /// <summary> A transcoded rung. </summary>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> The session plan. </param>
    /// <param name="spec"> The rung. </param>
    /// <param name="ffmpegSignature"> The ffmpeg build identity. </param>
    /// <param name="perSegmentInit"> Per-segment producer inits (<see cref="PerSegmentInit"/>). </param>
    /// <param name="open"> An open rung (<see cref="IsOpen"/>: declared-spec key, per-segment inits). </param>
    public static RenditionDescriptor ForTranscode(PlaybackInput input, SegmentPlan plan, VideoTranscodeSpec spec, string ffmpegSignature, bool perSegmentInit = false,
                                                   bool open = false)
    {
        Validate(input, plan);
        ArgumentNullException.ThrowIfNull(spec);
        var key = open
            ? RenditionKeys.OpenVideo(input.Version, plan, spec)
            : RenditionKeys.Video(input.Version, plan, spec, ffmpegSignature + (perSegmentInit ? "|psi" : ""));
        return new RenditionDescriptor(key, RenditionKind.VideoTranscode, input, plan, null, spec, null, perSegmentInit, open);
    }

    /// <summary>
    ///     The same rendition (key, input, plan) with its rung <b>as executed</b> by another producer: the encoder a
    ///     node runs (its B-frames follow from it). Only an open rung's key does not name the encoder, so only an open rung may be
    ///     re-targeted; the key stays the declared one.
    /// </summary>
    /// <param name="encoder"> The producer's encoder (same codec family). </param>
    /// <exception cref="InvalidOperationException"> Not an open transcoded rung, or another codec family. </exception>
    public RenditionDescriptor ExecutedBy(string encoder)
    {
        ArgumentException.ThrowIfNullOrEmpty(encoder);
        if (!IsOpen || Transcode is not { } spec) throw new InvalidOperationException("Only an open rung runs on another producer.");
        if (encoder == spec.Encoder) return this;
        var executed = spec with { Encoder = encoder };
        if (executed.VideoCodec != spec.VideoCodec) throw new InvalidOperationException("A producer must emit the rung's codec family.");
        return new RenditionDescriptor(Key, Kind, Input, Plan, null, executed, null, true, true);
    }

    /// <summary> An audio rendition (per file version, track and plan — never per session). </summary>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> The session plan. </param>
    /// <param name="spec"> The rendition. </param>
    /// <param name="ffmpegSignature"> The ffmpeg build identity. </param>
    public static RenditionDescriptor ForAudio(PlaybackInput input, SegmentPlan plan, AudioRenditionSpec spec, string ffmpegSignature)
    {
        Validate(input, plan);
        ArgumentNullException.ThrowIfNull(spec);
        return new RenditionDescriptor(RenditionKeys.Audio(input.Version, plan, spec, ffmpegSignature), RenditionKind.Audio, input, plan, null, null, spec);
    }

    private static void Validate(PlaybackInput input, SegmentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(plan);
        if (!Path.IsPathFullyQualified(input.Path)) throw new ArgumentException("The source path must be absolute.", nameof(input));
        if (plan.Count == 0) throw new ArgumentException("The plan has no segments.", nameof(plan));
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Kind}:{Key}";
}
