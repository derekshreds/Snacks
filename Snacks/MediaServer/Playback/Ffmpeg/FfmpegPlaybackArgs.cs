using System.Globalization;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary> One ffmpeg invocation of the playback engine and how its output is re-packed. </summary>
/// <param name="Arguments"> The argv (never a shell string). </param>
/// <param name="Splitter"> Splitter options for the primary output (<c>pipe:1</c>). </param>
/// <param name="Secondary"> Splitter options for the second output of a single-demux Direct Stream run, if any. </param>
public sealed record PlaybackRun(FfmpegArgumentList Arguments, BoxSplitterOptions Splitter, BoxSplitterOptions? Secondary = null)
{
    /// <summary>
    ///     Files the argv reads an option's value from (<c>-/option file:…</c>, FFmpeg 7.0 and later), each with the exact text
    ///     the option would have had on the command line. The executor writes them before ffmpeg starts and deletes them when
    ///     it ends. Empty for every run whose options all fit on the command line.
    /// </summary>
    public IReadOnlyList<PlaybackSideFile> SideFiles { get; init; } = [];

    /// <summary>
    ///     Whether the argv carries the decode-progress tap (<see cref="FfmpegPlaybackArgs.DecodeProgressTap"/>): ffmpeg then
    ///     prints the source time it has decoded to on stderr while it decodes a chunk's lead
    ///     (<see cref="FfmpegPlaybackArgs.TryParseDecodePosition"/>).
    /// </summary>
    public bool ReportsDecodeProgress { get; init; }
}

/// <summary> One option value an argv reads from a file (<see cref="PlaybackRun.SideFiles"/>). </summary>
/// <param name="Path"> Absolute path of the file (the argv names it as a <c>file:</c> URL). </param>
/// <param name="Content"> The option's value, byte for byte (ASCII). </param>
public sealed record PlaybackSideFile(string Path, string Content);

/// <summary>
///     A transcode chunk's last frame held to its end (<see cref="FfmpegPlaybackArgs.PadOf"/>).
/// </summary>
/// <param name="Until"> Source time no frame reaches (the chunk's read end; the plan's end for the last chunk). </param>
/// <param name="Duration"> Seconds the pad may add after the input's last frame (at least the span from the seek to <paramref name="Until"/>). </param>
public sealed record ChunkPad(double Until, double Duration);

/// <summary>
///     Builds the playback engine's ffmpeg argument lists, together with the box-splitter options that re-pack the output.
///     Inputs are absolute <c>file:</c> URLs; output is always one fragmented MP4 on <c>pipe:1</c> (plus <c>pipe:N</c>-style
///     secondary for the single-demux Direct Stream run). Pure.
/// </summary>
public static class FfmpegPlaybackArgs
{
    /// <summary> Fragmented-MP4 flags of every video output. </summary>
    private const string VideoMovFlags = "frag_keyframe+empty_moov+default_base_moof+frag_discont+negative_cts_offsets";

    /// <summary> Audio has no keyframe-driven fragmentation, so it fragments by duration. </summary>
    private const string AudioMovFlags = "empty_moov+default_base_moof+frag_discont+negative_cts_offsets";

    /// <summary>
    ///     A copied AC-3 / E-AC-3 track: its <c>dac3</c>/<c>dec3</c> box is read from the first frame, so the init waits for it
    ///     (<c>delay_moov</c>; without it the muxer refuses: "Cannot write moov atom before AC3 packets"). Measured: the init is
    ///     the same from any start, and its edit list is the identity (media time 0, no duration).
    /// </summary>
    private const string DolbyAudioMovFlags = AudioMovFlags + "+delay_moov";

    /******************************************************************
     *  COPY variant
     ******************************************************************/

    /// <summary>
    ///     A continuous video copy run that writes plan segments <c>[k, end)</c> (default: to the end). Restartable at
    ///     any <paramref name="k"/>: it seeks one plan segment early and the splitter drops GOPs before <c>k</c>, so
    ///     segments from runs started anywhere are byte-identical.
    /// </summary>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> A <see cref="SegmentPlanMode.Copy"/> plan. </param>
    /// <param name="k"> First segment to write. </param>
    /// <param name="spec"> Copy options. </param>
    /// <param name="end"> Exclusive end segment; null = the plan's end. </param>
    public static PlaybackRun VideoCopyRun(PlaybackInput input, SegmentPlan plan, int k, VideoCopySpec spec, int? end = null)
    {
        Validate(input, plan, k);
        ArgumentNullException.ThrowIfNull(spec);
        if (plan.Mode != SegmentPlanMode.Copy) throw new ArgumentException("Copy runs need a copy plan.", nameof(plan));
        var args = Head();
        AddCopySeek(args, plan, k);
        AddInput(args, input);
        args.Add("-map", "0:V:0")                                      // primary video (not an attached picture)
            .Add("-c:v", "copy");
        AddCopyVideoTags(args, spec);
        AddVideoMux(args, plan);
        args.Add("pipe:1");
        return new PlaybackRun(args, VideoSplitter(plan, k, end ?? plan.Count, plan.KeyframeAt.Select(x => (double?)x).ToArray()));
    }

    /******************************************************************
     *  AUDIO renditions
     ******************************************************************/

    /// <summary>
    ///     A continuous audio rendition run for plan segments <c>[k, end)</c>: AAC copied (seeking one segment early like
    ///     copy video), or anything else encoded to AAC-LC on the global 1024-sample grid starting two frames before
    ///     <c>Boundaries[k]</c>. The splitter snaps frames to the grid and assigns them by midpoint.
    /// </summary>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> The session plan (any mode). </param>
    /// <param name="k"> First segment to write. </param>
    /// <param name="spec"> The rendition. </param>
    /// <param name="end"> Exclusive end segment; null = the plan's end. </param>
    public static PlaybackRun AudioRun(PlaybackInput input, SegmentPlan plan, int k, AudioRenditionSpec spec, int? end = null)
    {
        Validate(input, plan, k);
        ArgumentNullException.ThrowIfNull(spec);
        var args = Head();
        if (spec.Mode == AudioRenditionMode.Copy)
        {
            AddCopySeek(args, plan, k);
            AddInput(args, input);
            args.Add("-map", "0:" + spec.StreamIndex.ToString(CultureInfo.InvariantCulture))
                .Add("-vn").Add("-sn").Add("-dn")
                .Add("-c:a", "copy");                                  // AAC (or a Dolby track to a device that plays it) copied
        }
        else
        {
            // G0 on the global grid of t, as source samples (the origin is a whole number of AAC frames).
            var g0 = AacGridStart(k == 0 ? FirstAudioFrom(plan) : plan.Boundaries[k]) + PlaybackTimeline.ToAudioSamples(plan.Origin);
            // An accurate seek to G0 trims at G0 + the container start under -copyts (nothing at all for a TS recording
            // starting at 600 s): seek to the packet at or before G0 instead; aresample's first_pts trims the decoded
            // samples to G0 exactly.
            // A timestamp-searched container (MPEG-TS …) lands only near the target: start a margin earlier; the trim to G0
            // makes the encoded frames the same either way.
            var seek = (double)g0 / PlaybackTimeline.AudioSampleRate;
            if (plan.SeekBySearch) seek = Math.Max(0, seek - PlaybackTimeline.SearchSeekMargin);
            args.Add("-noaccurate_seek")
                .Add("-seek_timestamp", "1")                           // -ss is absolute PTS
                .Add("-ss", PlaybackTimeline.Seconds(seek))            // at or before G0
                .Add("-copyts");                                       // original timestamps
            AddInput(args, input);
            args.Add("-map", "0:" + spec.StreamIndex.ToString(CultureInfo.InvariantCulture))
                .Add("-vn").Add("-sn").Add("-dn");
            AddAacEncode(args, spec, g0);
        }
        AddAudioMux(args, plan, spec);
        args.Add("pipe:1");
        return new PlaybackRun(args, AudioSplitter(plan, k, end ?? plan.Count, spec.FrameSamples));
    }

    /// <summary>
    ///     Where transcoded audio from the start of the file begins (playback time): at t = 0 (silence over the lead, which
    ///     the video's anchor filler covers too) when the first frame is more than <see cref="PlaybackTimeline.MaxJumpableLead"/>
    ///     in — hls.js jumps no larger start gap after a seek back into it; otherwise at the first frame, leaving a short lead
    ///     hls.js jumps like Direct Play (and never hours of silence for a recording whose clock starts late — those have an
    ///     origin, so their lead is at most an AAC frame).
    /// </summary>
    /// <param name="plan"> The plan. </param>
    public static double FirstAudioFrom(SegmentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var first = plan.KeyframeAt[0];
        return first > PlaybackTimeline.MaxJumpableLead ? 0 : Math.Max(0, first);
    }

    /// <summary>
    ///     The first sample of a transcoded audio run, on the global 1024-sample grid, two frames before
    ///     <paramref name="boundary"/> so the encoder is warm (the splitter drops frames before the boundary).
    /// </summary>
    /// <param name="boundary"> Playback time of the run's first segment. </param>
    public static long AacGridStart(double boundary)
        => Math.Max(0, (long)Math.Floor(boundary * PlaybackTimeline.AudioSampleRate / PlaybackTimeline.AacFrameSamples) - PlaybackTimeline.AacWarmupFrames)
           * PlaybackTimeline.AacFrameSamples;

    /******************************************************************
     *  Single demux: video copy + one AAC rendition
     ******************************************************************/

    /// <summary>
    ///     One demuxing ffmpeg with two outputs: video copy on <c>pipe:1</c> and an AAC rendition on <paramref name="audioOutput"/>
    ///     (a second pipe the caller provides — e.g. a FIFO on POSIX). Segments are identical to separate runs. A copied AAC track too
    ///     (<see cref="AudioRenditionMode.Copy"/>: the same one-segment-early keyframe seek as <see cref="AudioRun"/>'s copy and
    ///     <c>-c:a copy</c>), so every Direct Stream session is one resident process, not two.
    /// </summary>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> A copy plan. </param>
    /// <param name="k"> First segment. </param>
    /// <param name="video"> Copy options. </param>
    /// <param name="audio"> The audio rendition: encoded to AAC, or a copied AAC track. </param>
    /// <param name="audioOutput"> ffmpeg output URL of the audio (e.g. <c>file:/tmp/x.fifo</c>). </param>
    public static PlaybackRun DirectStreamRun(PlaybackInput input, SegmentPlan plan, int k, VideoCopySpec video, AudioRenditionSpec audio, string audioOutput)
    {
        Validate(input, plan, k);
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentException.ThrowIfNullOrEmpty(audioOutput);
        if (plan.Mode != SegmentPlanMode.Copy) throw new ArgumentException("Direct Stream runs need a copy plan.", nameof(plan));
        var args = Head().Add("-y");                                       // the FIFO exists already: ffmpeg must open it, not refuse
        AddCopySeek(args, plan, k);
        AddInput(args, input);
        args.Add("-map", "0:V:0").Add("-c:v", "copy");
        AddCopyVideoTags(args, video);
        AddVideoMux(args, plan);
        args.Add("pipe:1");
        args.Add("-map", "0:" + audio.StreamIndex.ToString(CultureInfo.InvariantCulture));
        if (audio.Mode == AudioRenditionMode.Copy)
        {
            // An AAC source copied — the input's copy seek is the one the separate copy run makes (AudioRun), so its packets
            // and fragments are the same.
            args.Add("-c:a", "copy");
        }
        else
        {
            // G = a grid point ≥ 1 s before any audio of the run, so the padding is dropped by the splitter; from the
            // start, where the separate AAC run starts (FirstAudioFrom).
            var g = (k == 0 ? AacGridStart(FirstAudioFrom(plan))
                            : Math.Max(0, (long)Math.Floor((plan.KeyframeAt[k - 1] - 1) * PlaybackTimeline.AudioSampleRate / PlaybackTimeline.AacFrameSamples))
                              * PlaybackTimeline.AacFrameSamples)
                    + PlaybackTimeline.ToAudioSamples(plan.Origin);
            AddAacEncode(args, audio, g);
        }
        AddAudioMux(args, plan, audio);
        args.Add(audioOutput);
        var end = plan.Count;
        return new PlaybackRun(args, VideoSplitter(plan, k, end, plan.KeyframeAt.Select(x => (double?)x).ToArray()), AudioSplitter(plan, k, end, audio.FrameSamples));
    }

    /******************************************************************
     *  TRANSCODE chunk
     ******************************************************************/

    /// <summary>
    ///     An independent transcode chunk for plan segments <c>[k, k + m)</c>: seeks to the boundary keyframe (no
    ///     preroll; accurate for open-GOP adjusted and fixed plans), reads 0.5 s past the chunk end, forces an IDR
    ///     0.5 ms before every boundary, and emits one fragmented MP4 the splitter cuts at those IDRs.
    /// </summary>
    /// <remarks>
    ///     <para><b>Any start segment.</b> <paramref name="k"/> need not be a <see cref="SegmentPlan.ChunkStart"/>:
    ///     a chunk starting at a two-level sub-boundary decodes from the keyframe of its copy segment and trims to the
    ///     sub-boundary (an accurate start), so a chunk that follows a stopped one begins exactly where that one ended instead
    ///     of re-encoding segments already Ready. A <i>no-preroll</i> seek to a sub-boundary would not do: it lands on the
    ///     next source keyframe.</para>
    ///     <para><b>Seek preroll.</b> A fixed plan without a keyframe index seeks <paramref name="seekPreroll"/> (default
    ///     <see cref="FixedSeekPreroll"/>) before the boundary: a timestamp-searched container with GOPs longer than that
    ///     lands in the GOP before the boundary's and decodes from the keyframe after the boundary. Such a start is
    ///     reported (<see cref="SplitterIssue.LateStart"/>, one frame of tolerance while the preroll can still grow) and
    ///     the engine retries with a doubled preroll.</para>
    /// </remarks>
    /// <param name="input"> Source. </param>
    /// <param name="plan"> The session plan. </param>
    /// <param name="k"> First segment. </param>
    /// <param name="m"> Segments in the chunk (clamped to the plan). </param>
    /// <param name="spec"> The rung. </param>
    /// <param name="seekPreroll"> Seconds a fixed plan without an index seeks before the boundary; null = <see cref="FixedSeekPreroll"/>. </param>
    /// <param name="burnIn">
    ///     The chunk's re-timed subtitle file — required exactly when <paramref name="spec"/> burns a track in (its first
    ///     display set must be at or before the chunk's first output frame, <c>Boundaries[k]</c>).
    /// </param>
    /// <param name="httpInput">
    ///     The source read over HTTP instead of <paramref name="input"/>'s path (a cluster node reading the master's
    ///     media source). Only the video input changes — its <c>-i</c> and the protocol options before it
    ///     (<see cref="PlaybackHttpInput.Options"/>); every seek, trim, read limit, filter and encoder option is the same
    ///     argv, so the chunk's frames are the same. <paramref name="input"/>'s path is then not used.
    /// </param>
    /// <param name="encoderDevice">
    ///     The device a VAAPI or Quick Sync encoder opens on the producing host (its transcoder's detection); ignored by every
    ///     other encoder. Null = the transcoder's default render node.
    /// </param>
    /// <param name="decodeProgress">
    ///     An accurate start that decodes a lead before its first kept frame reports how far decoding got
    ///     (<see cref="DecodeProgressTap"/>; frames, forced keyframes and every other option unchanged). Ignored without a lead.
    /// </param>
    /// <param name="forcedKeyframesFile">
    ///     Where a list of more than <see cref="MaxInlineForcedKeyframes"/> forced keyframes is read from (<c>-/force_key_frames file:…</c>,
    ///     <see cref="PlaybackRun.SideFiles"/>) instead of the command line, which Windows bounds at 32 767 characters. Null keeps every
    ///     list on the command line (a node's chunks: at most 65 entries).
    /// </param>
    public static PlaybackRun TranscodeChunk(PlaybackInput input, SegmentPlan plan, int k, int m, VideoTranscodeSpec spec, double? seekPreroll = null,
                                             BurnInChunk? burnIn = null, PlaybackHttpInput? httpInput = null, PlaybackEncoderDevice? encoderDevice = null,
                                             bool decodeProgress = false, string? forcedKeyframesFile = null)
    {
        if (forcedKeyframesFile != null && !Path.IsPathFullyQualified(forcedKeyframesFile)) throw new ArgumentException("A side file needs an absolute path.", nameof(forcedKeyframesFile));
        Validate(input, plan, k);
        ArgumentNullException.ThrowIfNull(spec);
        if (m < 1) throw new ArgumentOutOfRangeException(nameof(m));
        if (seekPreroll is { } wanted && !(wanted > 0 && double.IsFinite(wanted))) throw new ArgumentOutOfRangeException(nameof(seekPreroll));
        if ((spec.BurnIn == null) != (burnIn == null))
            throw new ArgumentException("A burn-in rung needs its chunk's subtitle file, and only a burn-in rung takes one.", nameof(burnIn));
        if (burnIn != null && !(double.IsFinite(burnIn.OffsetSeconds) && burnIn.OffsetSeconds >= 0)) throw new ArgumentOutOfRangeException(nameof(burnIn));
        if (spec.Deinterlace && spec.ToneMapper == ToneMapper.VideoToolbox)
            throw new ArgumentException("bwdif takes software frames: an interlaced source is never tone-mapped on VideoToolbox frames.", nameof(spec));
        var (end, accurate, ss, stop, readFor) = ReadWindow(plan, k, m, seekPreroll);
        // Seek, read limit and forced keyframes are source times: playback time t plus the plan's origin.
        var origin   = plan.Origin;
        var keys     = new List<string>();
        for (var n = k; n < Math.Min(end + 1, plan.Count); n++)
            keys.Add(n == k && k == 0 ? PlaybackTimeline.KeyframeTime(0) : PlaybackTimeline.KeyframeTime(plan.Boundaries[n] - PlaybackTimeline.ForcedKeyframeLead + origin));

        // An accurate start (open-GOP adjusted, fixed and close-keyframe boundaries, two-level sub-boundaries) is a
        // keyframe seek plus a trim of the decoded frames on their source timestamps: ffmpeg's own accurate seek
        // (-ss without -noaccurate_seek) trims at ss + the container start under -copyts, so on a file starting at
        // 1.4 s every such chunk would begin 1.4 s late (and on a TS recording starting at 600 s, never). Same frames, same cost.
        double? trimFrom = accurate ? plan.Boundaries[k] - PlaybackTimeline.ForcedKeyframeLead + origin : null;
        var pad = PadOf(plan, k, end, ss, stop);
        // Only a start that decodes more than its first frame's worth before the trim reports its lead.
        var tap = decodeProgress && trimFrom is { } leadEnd && leadEnd - ss > DecodeProgressStepSeconds ? DecodeProgressTap(leadEnd) : null;
        var args = Head();
        AddToneMapperDevices(args, spec.ToneMapper);                       // hardware mappers' devices and decoders
        AddEncoderDevice(args, spec, encoderDevice);                       // a VAAPI/Quick Sync encoder's device
        if (spec.KeepsVideoToolboxFrames)                                  // an HDR rung decoded on VideoToolbox
            args.Add("-hwaccel", "videotoolbox").Add("-hwaccel_output_format", "videotoolbox_vld");
        args.Add("-noaccurate_seek")                                       // land on a keyframe, no preroll trim
            .Add("-seek_timestamp", "1")                                   // -ss is absolute PTS
            .Add("-ss", PlaybackTimeline.Seconds(ss))                      // at or before the adjusted boundary
            .Add("-t", PlaybackTimeline.Seconds(readFor))                  // an INPUT -t; read 0.5 s past the chunk end
            .Add("-copyts");                                               // keep source timestamps
        if (httpInput != null)
        {
            // The same input options, then the protocol options of an HTTP source (ranges, reconnects, a whitelist of exactly
            // the protocols the URL needs). The URL carries a capability token, never the secret.
            foreach (var (name, value) in httpInput.Options) args.Add(name, value);
            args.Add("-i", httpInput.Argument);
        }
        else
        {
            args.Add("-i", PlaybackBinaries.FileUrl(input.Path));
        }
        if (burnIn != null)
        {
            // The chunk's own re-timed .sup as a second input; its times are relative to the offset (32-bit PGS times
            // never wrap) and -copyts keeps them where -itsoffset puts them: on the source clock of input 0's frames.
            // A VobSub or DVB track's chunk file is a trimmed Matroska copy (its time 0 is the offset too).
            args.Add("-itsoffset", PlaybackTimeline.Seconds(burnIn.OffsetSeconds))
                .Add("-f", spec.BurnIn!.Matroska ? "matroska" : "sup")     // the file's name is a scratch name: never probe by it
                .Add("-i", PlaybackBinaries.FileUrl(burnIn.Path));
            args.Add("-filter_complex", BurnInGraph(spec, trimFrom, pad, tap))  // [0:V:0] (tap,) (pad,) trim/scale/tone map, [1:s] overlaid on top
                .Add("-map", "[o]").Add("-an").Add("-sn").Add("-dn");
        }
        else
        {
            args.Add("-map", "0:V:0").Add("-an").Add("-sn").Add("-dn")
                .Add("-vf", (tap ?? "") + VideoFilter(spec, trimFrom, pad)); // (tap +) (pad +) (trim +) scale (+ tone map)
        }
        args.Add("-fps_mode", "passthrough")                               // never -r (it breaks alignment)
            .Add("-enc_time_base", "demux");                               // mandatory (1/fps quantizes MKV ms timestamps)
        AddEncoder(args, spec);
        AddEncoderCard(args, spec, encoderDevice);
        // IDR 0.5 ms before every boundary. A list longer than a node's chunk (a sequential run to the end of a long film:
        // one entry per remaining segment, 37 734 characters for a 4 h film) is read from a file — the same value, so the same
        // keyframes — and never reaches Windows' 32 767-character command-line limit.
        var forced = string.Join(',', keys);
        PlaybackSideFile[] sideFiles = [];
        if (keys.Count > MaxInlineForcedKeyframes && forcedKeyframesFile != null)
        {
            args.Add("-/force_key_frames", PlaybackBinaries.FileUrl(forcedKeyframesFile));
            sideFiles = [new PlaybackSideFile(forcedKeyframesFile, forced)];
        }
        else args.Add("-force_key_frames", forced);
        AddVideoMux(args, plan);
        args.Add("pipe:1");

        // Transcoded segments start with an IDR exactly at the boundary (for open-GOP plans that is not the source CRA).
        // A chunk from the start begins with the file's first decodable frame wherever it is (a negative-PTS keyframe of
        // an edit-list-trimmed MP4 is decoded but never output), so segment 0's start is not checked.
        double?[] starts = plan.OpenGopAdjusted || plan.Mode == SegmentPlanMode.Fixed
            ? plan.Boundaries.Select(b => (double?)b).ToArray()
            : plan.KeyframeAt.Select(x => (double?)x).ToArray();
        starts[0] = null;
        var splitter = VideoSplitter(plan, k, end, starts);
        if (plan.Mode is SegmentPlanMode.Fixed or SegmentPlanMode.TwoLevel)
        {
            // Fixed boundaries and the two-level plan's inner sub-boundaries (frame-snapped on the average frame rate) need
            // not sit on a source frame — a variable frame rate, or millisecond-rounded MKV timestamps whose phase drifted
            // from the average grid, put them between two frames. The IDR then lands on the first frame after the boundary
            // (up to one frame late; 0.11 s covers sources down to 9 fps), and the segment before it ends at that IDR instead
            // of leaving a gap. Chunk starts are source keyframes and stay exact.
            splitter = splitter with { StartTolerance = Math.Max(0.11, spec.FrameDecimation > 1 ? spec.FrameDecimation / 60.0 + 0.001 : 0), EndAtNextSyncSample = true };
        }
        else if (spec.FrameDecimation > 1)
        {
            // A decimated rung may have dropped the boundary frame itself: the IDR lands up to (d − 1) source frames
            // (each under 1/60 s, since only > 60 fps sources are decimated) after the boundary.
            splitter = splitter with { StartTolerance = spec.FrameDecimation / 60.0 + 0.001 };
        }
        if (accurate && PrerollSeek(plan, k) && (seekPreroll ?? FixedSeekPreroll) < MaxSeekPreroll && plan.FrameRate is { } fps)
        {
            // A start that decoded from early enough keeps the first frame at or after the boundary — at most a frame late
            // (a boundary between two frames). Later means the preroll seek landed in the GOP before the boundary's and
            // decoding began at the keyframe past it: reported so the engine retries with more preroll.
            // At the longest preroll the boundary's GOP was surely reached, so the usual tolerance applies again.
            splitter = splitter with { RunStartTolerance = Math.Max(0.002, 1.5 / fps) };
        }
        return new PlaybackRun(args, splitter) { SideFiles = sideFiles, ReportsDecodeProgress = tap != null };
    }

    /// <summary>
    ///     Forced keyframes a transcode chunk keeps on its command line (more are read from a file). A node's chunk covers at most
    ///     <c>NodeChunkLimits.MaxSegmentsPerChunk</c> (64) segments — 65 entries — so every chunk but a sequential run keeps all
    ///     its forced keyframes on the command line.
    /// </summary>
    public const int MaxInlineForcedKeyframes = 72;

    /// <summary> The decode-progress tap prints one line per this many seconds of decoded source. </summary>
    public const double DecodeProgressStepSeconds = 5;

    /// <summary> The metadata key the decode-progress tap marks its frames with (its lines are not ffmpeg's warnings). </summary>
    internal const string DecodeProgressKey = "snacks_lead";

    /// <summary>
    ///     The head of a <c>-vf</c> chain (or a <c>-filter_complex</c> graph's video input) that reports how far
    ///     a chunk has decoded while it decodes its lead: the decoded frames are split, the copy goes through <c>trim=end</c> at the lead's
    ///     end (that branch then ends, so the graph runs exactly as without it — pacing through the pipe included), one frame per
    ///     <see cref="DecodeProgressStepSeconds"/> is selected, tagged and printed by <c>metadata=mode=print</c> to stderr
    ///     (<c>frame:N pts:P pts_time:T</c>, flushed per line) and dropped into <c>nullsink</c>. ffmpeg's own <c>-progress</c> reports
    ///     nothing there: no frame reaches the encoder before the trim, and its first report waits for every output to start.
    ///     Ends with the label of the main branch's input: <c>…;[m]</c>.
    /// </summary>
    /// <param name="leadEnd"> Source time of the chunk's first kept frame (its trim start). </param>
    public static string DecodeProgressTap(double leadEnd)
        => "split[m][t];[t]trim=end=" + PlaybackTimeline.Seconds(leadEnd)
           + ",select=isnan(prev_selected_t)+gte(t-prev_selected_t\\," + PlaybackTimeline.Seconds(DecodeProgressStepSeconds) + ")"
           + ",metadata=mode=add:key=" + DecodeProgressKey + ":value=1,metadata=mode=print:direct=1:file=pipe\\\\:2,nullsink;[m]";

    /// <summary>
    ///     The source time on a decode-progress line (<see cref="DecodeProgressTap"/>: <c>frame:N pts:P pts_time:T</c>), or
    ///     whether the line is the tap's own metadata line (<c>snacks_lead=1</c>, <paramref name="seconds"/> NaN).
    /// </summary>
    /// <param name="line"> One stderr line. </param>
    /// <param name="seconds"> The decoded frame's source time (NaN for the metadata line). </param>
    /// <returns> Whether the line belongs to the tap (it is then no ffmpeg message). </returns>
    public static bool TryParseDecodePosition(string line, out double seconds)
    {
        seconds = double.NaN;
        if (string.IsNullOrEmpty(line)) return false;
        if (line.StartsWith(DecodeProgressKey + "=", StringComparison.Ordinal)) return true;
        if (!line.StartsWith("frame:", StringComparison.Ordinal)) return false;
        var at = line.IndexOf("pts_time:", StringComparison.Ordinal);
        if (at < 0) return false;
        var text = line.AsSpan(at + "pts_time:".Length).Trim();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && double.IsFinite(seconds);
    }

    /// <summary> Decoding starts this long before a fixed plan's boundary when no keyframe index says where one is. </summary>
    public const double FixedSeekPreroll = 8;

    /// <summary> The longest preroll the engine escalates <see cref="FixedSeekPreroll"/> to (doubling: 8, 16, 32, 60). </summary>
    public const double MaxSeekPreroll = 60;

    /// <summary> The next preroll after a late start with <paramref name="current"/>, or null when it cannot grow. </summary>
    /// <param name="current"> The preroll the late chunk used. </param>
    public static double? NextSeekPreroll(double current) => current >= MaxSeekPreroll ? null : Math.Min(MaxSeekPreroll, current * 2);

    /// <summary>
    ///     Whether an accurate chunk start at <paramref name="k"/> seeks a fixed preroll before its boundary (a fixed plan
    ///     without a keyframe index: nothing says where the boundary's keyframe is).
    /// </summary>
    /// <remarks>
    ///     A fixed plan built from an index always knows its seek point, the keyframe at 0 included. Were a seek point of 0
    ///     taken as "no index", a boundary in a GOP that starts the file (a one-keyframe film, a long first GOP) would seek a
    ///     preroll before itself: the demuxer would land on the keyframe at 0 and the input <c>-t</c>, counted from there,
    ///     would stop reading about two prerolls plus the chunk into the file — no frame would reach the boundary, the chunk
    ///     would encode nothing ("No filtered frames"), and every segment past the first minute would answer 503 for ever.
    /// </remarks>
    /// <param name="plan"> The plan. </param>
    /// <param name="k"> Chunk start. </param>
    public static bool PrerollSeek(SegmentPlan plan, int k)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return k > 0 && k < plan.Count && plan.Mode == SegmentPlanMode.Fixed && plan.SeekFrom == null;
    }

    /// <summary>
    ///     Seconds of source a transcode chunk starting at <paramref name="k"/> decodes before its first kept frame — its
    ///     boundary minus the index keyframe it starts decoding from, on a fixed plan built from an index (the plan of sources
    ///     whose keyframes are too far apart to copy); 0 on every other plan (a chunk there decodes at most one copy segment or
    ///     one preroll before its boundary).
    /// </summary>
    /// <param name="plan"> The plan. </param>
    /// <param name="k"> Chunk start. </param>
    public static double DecodeLead(SegmentPlan plan, int k)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (k <= 0 || k >= plan.Count || plan.Mode != SegmentPlanMode.Fixed || plan.SeekFrom is not { } from) return 0;
        return Math.Max(0, plan.Boundaries[k] - from[k]);
    }

    /// <summary>
    ///     Where an accurate chunk start at <paramref name="k"/> seeks (playback time): a keyframe safely at or before the
    ///     boundary, from which the trim filter keeps the frames at the boundary on. The previous plan keyframe for indexed
    ///     plans; the keyframe of its copy segment for a two-level sub-boundary; the index keyframe at or before the
    ///     boundary for fixed plans built with an index; a preroll without one. Seeking right at the boundary is not
    ///     enough: an MPEG-TS seek lands only near its target, and the decoder then starts at the next keyframe — after the
    ///     boundary.
    /// </summary>
    /// <remarks>
    ///     A timestamp-searched container (<see cref="SegmentPlan.SeekBySearch"/>: MPEG-TS …) lands on the last packet
    ///     before the target, so the <c>+ 0.135</c> that lands exactly on a keyframe of an MP4 or Matroska file lands just
    ///     past it there (the CLI subtracts 3/23 s, less than a B-frame stream's reorder delay plus 0.135): those plans aim
    ///     <see cref="PlaybackTimeline.SearchSeekMargin"/> <i>before</i> the keyframe instead — one GOP plus a margin before
    ///     the boundary — and decoding starts there or at an earlier keyframe.
    /// </remarks>
    private static double AccurateSeekFrom(SegmentPlan plan, int k, double? preroll)
    {
        if (!plan.ChunkStart[k])
        {
            // A two-level sub-boundary: the keyframe that starts its copy segment.
            var c = k;
            while (c > 0 && !plan.ChunkStart[c]) c--;
            if (c == 0) return 0;
            return plan.SeekBySearch ? plan.KeyframeAt[c] - PlaybackTimeline.SearchSeekMargin : plan.KeyframeAt[c] + PlaybackTimeline.KeyframeSeekMargin;
        }
        if (plan.SeekBySearch)
        {
            if (plan.Mode != SegmentPlanMode.Fixed) return plan.KeyframeAt[k - 1] - PlaybackTimeline.SearchSeekMargin;
            if (plan.SeekFrom is { } at) return Math.Max(0, at[k] - PlaybackTimeline.SearchSeekMargin);   // the keyframe at 0 too
            return Math.Max(0, plan.Boundaries[k] - (preroll ?? FixedSeekPreroll));
        }
        if (plan.Mode != SegmentPlanMode.Fixed)
        {
            // The previous CHUNK start's keyframe, not KeyframeAt[k − 1] — on a two-level plan k − 1 may be a sub-boundary,
            // whose "keyframe" is the sub-boundary itself. An index-seeked container would then land on the copy keyframe
            // before it, up to a copy segment earlier, and the input -t (it counts from where the seek lands) would stop
            // reading that much before the chunk's end: the first chunk at a close-keyframe copy boundary would encode 0 frames
            // (a permanent 503) and a longer one would publish a short last segment. A real keyframe lands exactly, so the
            // duration from ss holds. On a copy plan every boundary is a chunk start.
            var c = k - 1;
            while (c > 0 && !plan.ChunkStart[c]) c--;
            return c == 0 ? 0 : plan.KeyframeAt[c] + PlaybackTimeline.KeyframeSeekMargin;
        }
        // An index keyframe at 0 is a seek point like any other — the chunk reads from the file's start (as a chunk from a
        // copy plan's first segment does) and its read limit counts from there.
        if (plan.SeekFrom is { } from) return from[k] > 0 ? from[k] + PlaybackTimeline.KeyframeSeekMargin : 0;
        return Math.Max(0, plan.Boundaries[k] - (preroll ?? FixedSeekPreroll));
    }

    /// <summary>
    ///     The read window of chunk [<paramref name="k"/>, <paramref name="k"/> + <paramref name="m"/>) (<see cref="TranscodeChunk"/>):
    ///     its end segment, whether it starts accurately, the input <c>-ss</c>, the stop (source times) and the input <c>-t</c>.
    /// </summary>
    private static (int End, bool Accurate, double Ss, double Stop, double ReadFor) ReadWindow(SegmentPlan plan, int k, int m, double? seekPreroll)
    {
        var end      = Math.Min(k + m, plan.Count);
        var accurate = k > 0 && (!plan.ChunkStart[k] || plan.NeedsAccurateSeek(k));
        // Seek and read limit are source times: playback time t plus the plan's origin.
        var origin   = plan.Origin;
        var ss       = k == 0 ? 0 : (accurate ? AccurateSeekFrom(plan, k, seekPreroll) : plan.KeyframeAt[k] + PlaybackTimeline.KeyframeSeekMargin) + origin;
        if (plan.SeekBySearch) ss = Math.Max(0, ss);                       // a margin before the first keyframe of the file
        var stop     = (end < plan.Count ? plan.Boundaries[end] + PlaybackTimeline.ChunkReadPastEnd : plan.Duration + 1) + origin;
        // An input -t counts from the packet the demuxer lands on, not from -ss. A preroll seek without an index in a
        // container seeked through its own index (Matroska without Cues, fragmented MP4 …) lands on the keyframe at or before
        // ss — up to a GOP earlier — so a duration from ss stopped reading up to a GOP before the chunk's end and the splitter
        // wrote its last segment short (measured: [13, 16) of a 2 s-GOP Matroska file ended at 15.5 s). Such a start
        // reads the preroll longer — never more than ss, since it cannot land before the file's start (a GOP up to the preroll
        // is covered; reading much further is not free: the fragment of the end boundary's IDR is flushed only at the next
        // keyframe or the end of input). A timestamp-searched container lands near ss and every other start on a known
        // keyframe at most 0.135 s before ss: the duration stands.
        // The first chunk reads from the file's start (-ss 0 never lands past it), so its duration counts from there: the
        // plan's origin on a file whose timeline starts late (a TS recording at 600 s), not 0 — a duration up to the absolute
        // stop read the whole recording, and segment 0 waited for the encode up to the next keyframe after its end boundary
        // (measured: 4.1 s to segment 0 of a 12 s-GOP TS at 601 s).
        var readFor  = k == 0 ? stop - origin
                     : accurate && PrerollSeek(plan, k) && !plan.SeekBySearch ? stop - ss + Math.Min(seekPreroll ?? FixedSeekPreroll, ss) : stop - ss;
        return (end, accurate, ss, stop, readFor);
    }

    /// <summary>
    ///     The latest source time chunk [<paramref name="k"/>, <paramref name="k"/> + <paramref name="m"/>)'s video
    ///     input can decode to — its <c>-ss</c> plus its <c>-t</c> (the stop for the first chunk, which reads from the file's
    ///     start; a preroll seek reads past the stop by up to its preroll). A burn-in chunk's subtitle file holds a subtitle frame
    ///     after it (<see cref="Subtitles.BurnInSubtitleSource.TrimRange"/>): the overlay keeps every frame the input decodes,
    ///     not only those up to the stop.
    /// </summary>
    /// <param name="plan"> The plan. </param>
    /// <param name="k"> First segment. </param>
    /// <param name="m"> Segment count. </param>
    /// <param name="seekPreroll"> As <see cref="TranscodeChunk"/>'s. </param>
    public static double ChunkReadEnd(SegmentPlan plan, int k, int m, double? seekPreroll = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var (_, _, ss, stop, readFor) = ReadWindow(plan, k, m, seekPreroll);
        return k == 0 ? stop : Math.Max(stop, ss + readFor);
    }

    /// <summary>
    ///     How a chunk that reaches past the source's last keyframe is held to its plan — the last decoded frame cloned
    ///     (<c>tpad</c>) up to <see cref="ChunkPad.Until"/>, the chunk's read end (the plan's end for the last chunk), and nothing
    ///     after it. Without it, a video that ends before the timeline does (audio running on past it: the plan runs to the end
    ///     of both) would leave every segment past its last frame unmade: each request would answer "still being prepared"
    ///     forever, so a player would freeze there and never reach the end. The picture holds its last frame to the end, as the
    ///     playlist promises; a chunk that starts past the video's last frame decodes from the last keyframe (its seek point)
    ///     and keeps clones only. Only a plan whose end lies more than its longest keyframe spacing and a second past its last
    ///     keyframe is padded — a video that ends early; an ordinary file's video runs to its end (padding it for audio a few
    ///     milliseconds longer would clone its last frame, so a frame would show twice), so its argv has no pad. A chunk inside
    ///     the video is not padded (its frames run on past its end), and neither is a plan without a frame rate (no clone
    ///     spacing). Null when the chunk is not padded.
    /// </summary>
    /// <param name="plan"> The session plan. </param>
    /// <param name="k"> First segment. </param>
    /// <param name="end"> One past the chunk's last segment. </param>
    /// <param name="ss"> The chunk's input seek (source time). </param>
    /// <param name="stop"> The chunk's read end (source time). </param>
    internal static ChunkPad? PadOf(SegmentPlan plan, int k, int end, double ss, double stop)
    {
        if (plan.FrameRate is not > 0 || plan.Count == 0) return null;
        // The source's keyframes the plan knows: a fixed plan's seek points, else the keyframe each copy segment starts at (a
        // two-level plan's sub-segments carry their own boundary there).
        var keyframes = (plan.SeekFrom is { Length: > 0 } seekFrom ? seekFrom
                         : plan.CopyIndex is { } copy && copy.Length == plan.Count
                             ? plan.KeyframeAt.Where((_, n) => n == 0 || copy[n] != copy[n - 1])
                             : plan.KeyframeAt).Distinct().Order().ToArray();
        var lastKeyframe = keyframes[^1];
        var spacing = 0.0;
        for (var i = 1; i < keyframes.Length; i++) spacing = Math.Max(spacing, keyframes[i] - keyframes[i - 1]);
        if (!(plan.Duration - lastKeyframe > spacing + 1)) return null;                  // the video runs to the plan's end
        if (end < plan.Count && plan.Boundaries[end] <= lastKeyframe) return null;
        var until = end < plan.Count ? stop : plan.Duration + plan.Origin;
        return until > ss ? new ChunkPad(until, until - ss + 1) : null;
    }

    /// <summary> The <c>-vf</c> chain of a rung (exact size, square pixels, optional decimation and tone map). </summary>
    /// <param name="spec"> The rung. </param>
    /// <param name="trimFrom"> Source time of the first frame to keep (an accurate chunk start), or null. </param>
    /// <param name="pad"> The last frame held to the chunk's end (<see cref="PadOf"/>), or null. </param>
    public static string VideoFilter(VideoTranscodeSpec spec, double? trimFrom = null, ChunkPad? pad = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var softwareFrames = !ToneMappers.KeepsHardwareFrames(spec.ToneMapper, spec.Encoder, burnIn: false) && !spec.KeepsVideoToolboxFrames;
        return MainChain(spec, trimFrom, softwareFrames, pad) + "," + ColourTail(spec) + EncoderInput(spec);
    }

    /// <summary>
    ///     The <c>-filter_complex</c> graph of a burn-in chunk: the main chain (trim, decimation, scale and tone map,
    ///     ending in software <c>yuv420p</c> SDR frames) on <c>[0:V:0]</c>; the subtitle canvas of <c>[1:s]</c>
    ///     (ffmpeg's sub2video: the PGS video size) fitted into the rung's frame, aspect kept and centred; the overlay after the
    ///     tone map, so a subtitle's BT.709 palette is never tone-mapped; then the pinned colour tags. <c>eof_action=pass</c>:
    ///     frames after the chunk's last display set pass unchanged (the writer always ends the file after the chunk).
    /// </summary>
    /// <remarks>
    ///     A VobSub or DVB canvas covers the whole picture as the disc or broadcast frame (720×480/576 storage pixels on a 16:9
    ///     DVD), so it is stretched to the rung's frame as players show it; keeping its aspect would draw a 16:9 DVD's subtitles
    ///     a sixth too narrow. A PGS canvas is the display size (square pixels), so it keeps its aspect.
    /// </remarks>
    /// <param name="spec"> A burn-in rung. </param>
    /// <param name="trimFrom"> Source time of the first frame to keep (an accurate chunk start), or null. </param>
    /// <param name="pad"> The last frame held to the chunk's end (<see cref="PadOf"/>), or null. </param>
    /// <param name="tap"> The decode-progress tap (<see cref="DecodeProgressTap"/>) on the video input, or null. </param>
    public static string BurnInGraph(VideoTranscodeSpec spec, double? trimFrom = null, ChunkPad? pad = null, string? tap = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var w = spec.Width.ToString(CultureInfo.InvariantCulture);
        var h = spec.Height.ToString(CultureInfo.InvariantCulture);
        var canvas = spec.BurnIn is { Matroska: true } ? $"[1:s]scale={w}:{h}[s];" : $"[1:s]scale={w}:{h}:force_original_aspect_ratio=decrease[s];";
        return "[0:V:0]" + (tap ?? "") + MainChain(spec, trimFrom, softwareFrames: true, pad) + "[v];"
               + canvas
               + "[v][s]overlay=x=(W-w)/2:y=(H-h)/2:eof_action=pass:format=auto,format=" + (spec.Hdr ? "p010le" : "yuv420p") + "," + ColourTail(spec)
               + EncoderInput(spec) + "[o]";
    }

    /// <summary> (Pad,) trim, frame-rate cap, then scale (+ tone map) to the rung's exact size. </summary>
    /// <param name="spec"> The rung. </param>
    /// <param name="trimFrom"> Source time of the first frame to keep, or null. </param>
    /// <param name="softwareFrames"> End in software <c>yuv420p</c> frames (a hardware mapper's frames are downloaded). </param>
    /// <param name="pad"> The last frame held to the chunk's end, or null. </param>
    private static string MainChain(VideoTranscodeSpec spec, double? trimFrom, bool softwareFrames, ChunkPad? pad = null)
    {
        var parts = new List<string>();
        // The last decoded frame repeated after the video ends (before the trim: a chunk that starts past the last frame
        // keeps clones only), then cut at the chunk's end. Clones are references, not copies; a chunk whose input runs to its
        // read end gets none it keeps. On microsecond timestamps (settb; the encoder's time base is the demuxer's, so frame
        // times come out unchanged): on a millisecond clock tpad's whole-millisecond frame step drifts a third of a
        // millisecond per frame (24 fps), so boundaries a few seconds into the pad would miss their forced IDRs by more than a
        // frame. The clones start where the input says its last frame ends (Matroska rounds that duration down a
        // millisecond), so a boundary past the video's end takes its IDR on the frame after it: the one frame of lateness the
        // splitter accepts at fixed and sub-segment boundaries.
        if (pad != null) parts.Add("settb=AVTB,tpad=stop_mode=clone:stop_duration=" + PlaybackTimeline.Seconds(pad.Duration));
        // Decoded frames before the boundary go (their timestamps are source PTS: -copyts).
        if (trimFrom is { } from) parts.Add("trim=start=" + PlaybackTimeline.Seconds(from) + (pad != null ? ":end=" + PlaybackTimeline.Seconds(pad.Until) : ""));
        else if (pad != null) parts.Add("trim=end=" + PlaybackTimeline.Seconds(pad.Until));
        // Interlaced frames are deinterlaced first — one frame per frame, so frame times, the forced IDRs and the splitter's
        // boundaries are unchanged; frames flagged progressive pass (mixed content).
        if (spec.Deinterlace) parts.Add(Deinterlacer);
        // Frame-rate cap (> 60 fps): keep a frame with its own timestamp (fps_mode passthrough) when at least the spacing of
        // (d − ½) source frames separates it from the last kept one — by time, so a variable-frame-rate source whose frames
        // are farther apart than its nominal rate keeps them all; by count for specs without a spacing.
        if (spec.FrameDecimation > 1)
        {
            parts.Add(spec.DecimationSpacing > 0
                ? "select='isnan(prev_selected_t)+gte(t-prev_selected_t\\," + PlaybackTimeline.Seconds(spec.DecimationSpacing) + ")'"
                : "select='not(mod(n\\," + spec.FrameDecimation.ToString(CultureInfo.InvariantCulture) + "))'");
        }
        parts.Add(ScaleAndMap(spec.ToneMapper, spec.Width, spec.Height, softwareFrames, tenBit: spec.Hdr));
        return string.Join(',', parts);
    }

    /// <summary>
    ///     Scale to exactly <paramref name="width"/>×<paramref name="height"/>, tone-mapping HDR (PQ/HLG) to SDR BT.709 limited
    ///     range with <paramref name="mapper"/>. Software output is <c>yuv420p</c>.
    /// </summary>
    /// <remarks>
    ///     Only <see cref="ToneMapper.Zscale"/> and <see cref="ToneMapper.VideoToolbox"/> run on this host's builds; the other
    ///     graphs follow their filters' documented use and reach a session only after the same validation run on the host that
    ///     has them (<c>PlaybackEncoderRegistry.ToneMappersAsync</c>): an argv that does not run there is never used.
    /// </remarks>
    /// <param name="mapper"> The mapper (<see cref="ToneMapper.None"/>: plain scale). </param>
    /// <param name="width"> Output width. </param>
    /// <param name="height"> Output height. </param>
    /// <param name="softwareFrames"> Whether the output must be software frames (only a VideoToolbox mapper can keep GPU frames). </param>
    /// <param name="tenBit">
    ///     An HDR rung's plain scale — exact size, limited range, 10-bit <c>p010le</c>, the source's PQ or HLG samples kept
    ///     (scale converts no transfer or matrix). Only with <see cref="ToneMapper.None"/>.
    /// </param>
    public static string ScaleAndMap(ToneMapper mapper, int width, int height, bool softwareFrames = true, bool tenBit = false)
    {
        var w = width.ToString(CultureInfo.InvariantCulture);
        var h = height.ToString(CultureInfo.InvariantCulture);
        if (tenBit)
        {
            if (mapper != ToneMapper.None) throw new ArgumentException("An HDR rung is never tone-mapped.", nameof(mapper));
            // VideoToolbox frames (VideoTranscodeSpec.VideoToolboxFrames): scaled on the GPU, no colour option, so PQ/HLG, BT.2020
            // and the frames' mastering metadata stay as decoded (measured).
            return softwareFrames ? $"scale={w}:{h}:flags=bicubic:out_range=tv,format=p010le" : $"scale_vt=w={w}:h={h}";
        }
        return mapper switch
        {
            // Scale (exact W×H) to limited range: scale keeps the input range unless told, and the tail's setparams only
            // relabels — a full-range (yuvj, pc) source would otherwise come out with full-range codes tagged tv.
            ToneMapper.None   => $"scale={w}:{h}:flags=bicubic:out_range=tv,format=yuv420p",
            // HDR10 → SDR (needs libzimg): PQ/HLG → linear → hable → BT.709 limited range.
            ToneMapper.Zscale => $"zscale=w={w}:h={h}:f=bicubic,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p",
            // Apple hardware: VideoToolbox frames scaled and colour-converted with a roll-off on the GPU. A software consumer
            // downloads them as P010 (nv12 fails: "Invalid output format nv12 for hwframe download"), then 8-bit.
            ToneMapper.VideoToolbox => $"scale_vt=w={w}:h={h}:color_matrix=bt709:color_primaries=bt709:color_transfer=bt709"
                                       + (softwareFrames ? ",hwdownload,format=p010le,format=yuv420p" : ""),
            // Vulkan (BT.2390; applies Dolby Vision RPUs, so it is the profile-5 mapper), downloading to yuv420p itself.
            ToneMapper.Libplacebo => $"libplacebo=w={w}:h={h}:tonemapping=bt.2390:colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv:format=yuv420p",
            ToneMapper.OpenCl     => $"scale={w}:{h}:flags=bicubic:out_range=tv,format=p010le,hwupload,tonemap_opencl=tonemap=hable:desat=0:t=bt709:m=bt709:p=bt709:r=tv:format=nv12,hwdownload,format=nv12,format=yuv420p",
            ToneMapper.Tonemapx   => $"scale={w}:{h}:flags=bicubic:out_range=tv,tonemapx=tonemap=bt2390:desat=0:t=bt709:m=bt709:p=bt709:r=tv:format=yuv420p",
            ToneMapper.Qsv        => $"format=p010le,hwupload=extra_hw_frames=16,vpp_qsv=w={w}:h={h}:tonemap=1:format=nv12:out_color_matrix=bt709:out_color_primaries=bt709:out_color_transfer=bt709,hwdownload,format=nv12,format=yuv420p",
            _                     => throw new ArgumentOutOfRangeException(nameof(mapper)),
        };
    }

    /// <summary>
    ///     Pinned colour tags and square pixels. ffmpeg 8 takes the encoder's colour properties from the frames,
    ///     so they are set on the frames (no conversion) rather than with -color_primaries/-color_trc, which it would ignore.
    /// </summary>
    /// <remarks>
    ///     A tone-mapped rung also drops the frames' HDR side data (measured): the decoder attaches the source's mastering
    ///     display, content light levels, HDR10+ and Dolby Vision metadata to every frame, encoders copy it into the stream, and
    ///     the muxer wrote <c>mdcv</c>/<c>clli</c> into the init of an SDR rung (with zscale and VideoToolbox alike).
    /// </remarks>
    /// <remarks>
    ///     An HDR rung keeps the static HDR10 metadata (mastering display, content light level: the muxer writes
    ///     them into its init as <c>mdcv</c>/<c>clli</c>) and drops only the dynamic kinds it cannot carry over a re-encode
    ///     (<see cref="DynamicHdrSideDataDrop"/>: HDR10+ and Dolby Vision, whose RPUs describe the source's frames).
    /// </remarks>
    private static string ColourTail(VideoTranscodeSpec spec)
        => (spec.ToneMap ? HdrSideDataDrop + "," : spec.Hdr ? DynamicHdrSideDataDrop + "," : "")
           + $"setparams=range=tv:color_primaries={spec.ColorPrimaries}:color_trc={spec.ColorTransfer}:colorspace={spec.ColorSpace},setsar=1";

    /// <summary>
    ///     What a GPU vendor's encoder takes after the software graph — Quick Sync system-memory <c>nv12</c>
    ///     (<c>p010le</c> for HDR); VAAPI the transcoder's software-decode terminator (<c>VideoFilterBuilder</c>: <c>format=nv12|vaapi,hwupload</c>,
    ///     <c>p010</c> for 10-bit) onto the device <see cref="AddEncoderDevice"/> opened. NVENC and AMF take the graph's
    ///     <c>yuv420p</c> (<c>p010le</c>) frames as they are; so do libx264 and VideoToolbox.
    /// </summary>
    private static string EncoderInput(VideoTranscodeSpec spec) => spec.Encoder switch
    {
        PlaybackEncoders.QsvH264 or PlaybackEncoders.QsvHevc     => spec.Hdr ? ",format=p010le" : ",format=nv12",
        PlaybackEncoders.VaapiH264 or PlaybackEncoders.VaapiHevc => spec.Hdr ? ",format=p010|vaapi,hwupload" : ",format=nv12|vaapi,hwupload",
        _                                                        => "",
    };

    /// <summary> The deinterlacer of an interlaced source's rungs: <c>bwdif</c>, one output frame per input frame, interlaced-flagged frames only. </summary>
    internal const string Deinterlacer = "bwdif=mode=send_frame:parity=auto:deint=interlaced";

    /// <summary> Removes HDR frame side data (mastering display, light levels, HDR10+, Dolby Vision) from tone-mapped frames. </summary>
    internal const string HdrSideDataDrop =
        "sidedata=mode=delete:type=MASTERING_DISPLAY_METADATA,sidedata=mode=delete:type=CONTENT_LIGHT_LEVEL,sidedata=mode=delete:type=DYNAMIC_HDR_PLUS," +
        "sidedata=mode=delete:type=DOVI_RPU_BUFFER,sidedata=mode=delete:type=DOVI_METADATA";

    /// <summary> Removes the dynamic HDR side data (HDR10+, Dolby Vision) from an HDR rung's frames, keeping the static kinds. </summary>
    internal const string DynamicHdrSideDataDrop =
        "sidedata=mode=delete:type=DYNAMIC_HDR_PLUS,sidedata=mode=delete:type=DOVI_RPU_BUFFER,sidedata=mode=delete:type=DOVI_METADATA";

    /// <summary>
    ///     Global and input-0 options a hardware mapper needs: VideoToolbox decodes the source into GPU frames
    ///     (<c>-hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld</c>); the Vulkan, OpenCL and QSV mappers get a
    ///     filter device. Software mappers need nothing.
    /// </summary>
    /// <param name="args"> The argv being built (before input 0's options). </param>
    /// <param name="mapper"> The rung's mapper. </param>
    private static void AddToneMapperDevices(FfmpegArgumentList args, ToneMapper mapper)
    {
        switch (mapper)
        {
            case ToneMapper.VideoToolbox:
                args.Add("-hwaccel", "videotoolbox").Add("-hwaccel_output_format", "videotoolbox_vld");
                break;
            case ToneMapper.Libplacebo:
                args.Add("-init_hw_device", "vulkan=vk").Add("-filter_hw_device", "vk");
                break;
            case ToneMapper.OpenCl:
                args.Add("-init_hw_device", "opencl=ocl").Add("-filter_hw_device", "ocl");
                break;
            case ToneMapper.Qsv:
                args.Add("-init_hw_device", "qsv=qs").Add("-filter_hw_device", "qs");
                break;
        }
    }

    /// <summary>
    ///     The device a VAAPI or Quick Sync encoder opens — the transcoder's own software-decode init
    ///     (<c>TranscodingService.GetInitFlags(…, hwDecode: false)</c>: the device and the filter device, no hardware decode,
    ///     because every playback chunk runs a software graph) without its <c>-y</c>. NVENC and AMF open their own device and
    ///     need nothing. A Quick Sync encoder after the Quick Sync tone mapper uses the mapper's device; any other GPU tone mapper
    ///     owns the filter device the encoder's upload would need, so that pairing is refused (never chosen by the decider,
    ///     <see cref="ToneMappers.PairsWith"/>).
    /// </summary>
    /// <param name="args"> The argv being built (before input 0's options). </param>
    /// <param name="spec"> The rung. </param>
    /// <param name="device"> The producing host's device, or null for the transcoder's default render node. </param>
    private static void AddEncoderDevice(FfmpegArgumentList args, VideoTranscodeSpec spec, PlaybackEncoderDevice? device)
    {
        if (!ToneMappers.PairsWith(spec.ToneMapper, spec.Encoder))
            throw new ArgumentException($"The {ToneMappers.Name(spec.ToneMapper)} tone mapper and {spec.Encoder} would both need the filter device.", nameof(spec));
        if (spec.ToneMapper == ToneMapper.Qsv) return;                     // the mapper's qsv device serves the encoder
        foreach (var (name, value) in EncoderDeviceOptions(spec.Encoder, device)) args.Add(name, value);
    }

    /// <summary>
    ///     The global options that open <paramref name="encoder"/>'s device on a host with <paramref name="device"/>,
    ///     as (option, value) pairs taken from <c>TranscodingService.GetInitFlags</c> (software decode). Empty for every encoder
    ///     but VAAPI and Quick Sync.
    /// </summary>
    /// <param name="encoder"> The encoder. </param>
    /// <param name="device"> The producing host's device (null: the transcoder's default render node, Linux). </param>
    public static IReadOnlyList<(string Option, string Value)> EncoderDeviceOptions(string encoder, PlaybackEncoderDevice? device)
    {
        string flags;
        switch (encoder)
        {
            case PlaybackEncoders.VaapiH264:
            case PlaybackEncoders.VaapiHevc:
                // The transcoder's VAAPI software-decode init is the same for its intel and amd families.
                flags = TranscodingService.GetInitFlags(
                    Snacks.Services.Hardware.HardwareCards.VendorOf(device?.ClusterDevice) == "amd" ? "amd" : "intel",
                    device?.DevicePath, isWindows: false, linuxIntelQsv: false, hwDecode: false);
                break;
            case PlaybackEncoders.QsvH264:
            case PlaybackEncoders.QsvHevc:
                // A Windows host with several Intel adapters names the one this card is (child_device=N).
                flags = device is { Windows: true, GpuIndex: int adapter }
                    ? $"-y -init_hw_device qsv=hw:hw_any,child_device={adapter.ToString(CultureInfo.InvariantCulture)} -filter_hw_device hw"
                    : TranscodingService.GetInitFlags("intel", device?.DevicePath, isWindows: device?.Windows ?? OperatingSystem.IsWindows(), linuxIntelQsv: true, hwDecode: false);
                break;
            default:
                return [];
        }
        var tokens = flags.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(token => token != "-y").ToList();
        if (tokens.Count % 2 != 0) throw new InvalidOperationException("Unexpected hardware init flags: " + flags);
        var pairs = new List<(string, string)>();
        for (var i = 0; i < tokens.Count; i += 2)
        {
            if (!tokens[i].StartsWith('-') || tokens[i + 1].StartsWith('-')) throw new InvalidOperationException("Unexpected hardware init flags: " + flags);
            pairs.Add((tokens[i], tokens[i + 1]));
        }
        return pairs;
    }

    /******************************************************************
     *  Splitter options
     ******************************************************************/

    /// <summary> Splitter options for a video run over <c>[k, end)</c>. </summary>
    /// <param name="plan"> The plan. </param>
    /// <param name="k"> First segment. </param>
    /// <param name="end"> Exclusive end. </param>
    /// <param name="runStarts"> Expected first-sample PTS per run start. </param>
    public static BoxSplitterOptions VideoSplitter(SegmentPlan plan, int k, int end, IReadOnlyList<double?> runStarts)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new BoxSplitterOptions
        {
            Kind          = SplitterTrackKind.Video,
            Boundaries    = plan.Boundaries,
            Duration      = plan.Duration,
            RunStartTimes = runStarts,
            First         = k,
            End           = end,
        };
    }

    /// <summary> Splitter options for an audio run over <c>[k, end)</c> (frames snapped to the codec's grid). </summary>
    /// <param name="plan"> The plan. </param>
    /// <param name="k"> First segment. </param>
    /// <param name="end"> Exclusive end. </param>
    /// <param name="frameSamples"> Samples per frame: 1024 for AAC, 1536 for a copied AC-3 / E-AC-3 track. </param>
    public static BoxSplitterOptions AudioSplitter(SegmentPlan plan, int k, int end, int frameSamples = PlaybackTimeline.AacFrameSamples)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new BoxSplitterOptions
        {
            Kind              = SplitterTrackKind.Audio,
            Boundaries        = plan.Boundaries,
            Duration          = plan.Duration,
            First             = k,
            End               = end,
            AudioFrameSamples = frameSamples,
        };
    }

    /******************************************************************
     *  Pieces
     ******************************************************************/

    private static FfmpegArgumentList Head()
        => new FfmpegArgumentList()
            .Add("-hide_banner")
            .Add("-loglevel", "warning")                                   // stderr carries only problems
            .Add("-nostdin");                                              // never read the server's stdin

    /// <summary>
    ///     The keyframe seek of a copy run:
    ///     <c>-noaccurate_seek -seek_timestamp 1 -ss (k == 0 ? 0 : KeyframeAt[k-1] + 0.135 + origin) -copyts</c>.
    /// </summary>
    private static void AddCopySeek(FfmpegArgumentList args, SegmentPlan plan, int k)
    {
        var ss = k == 0 ? 0 : plan.KeyframeAt[k - 1] + PlaybackTimeline.KeyframeSeekMargin + plan.Origin;
        args.Add("-noaccurate_seek")                                       // land on a keyframe, no decode
            .Add("-seek_timestamp", "1")                                   // -ss is absolute PTS (start_time not added)
            .Add("-ss", PlaybackTimeline.Seconds(ss))                      // one plan segment early (+0.135 for MKV's 3/23 s)
            .Add("-copyts");                                               // original timestamps
    }

    private static void AddInput(FfmpegArgumentList args, PlaybackInput input)
        => args.Add("-i", PlaybackBinaries.FileUrl(input.Path));

    private static void AddCopyVideoTags(FfmpegArgumentList args, VideoCopySpec spec)
    {
        if (spec.StripDolbyVisionRpu) args.Add("-bsf:v", "dovi_rpu=strip=1");   // DV base layer as plain HDR10/HLG
        if (spec.TagHvc1) args.Add("-tag:v", "hvc1");                            // hvc1 sample entry (hvcC + colr/mdcv/clli)
        if (spec.KeepDolbyVision) args.Add("-strict", "unofficial");             // the muxer writes dvcC/dvvC only under this
    }

    /// <summary> Media time = t + 10 s = source PTS − origin + 10 s. </summary>
    private static string OutputOffset(SegmentPlan plan)
        => plan.Origin == 0 ? "10" : PlaybackTimeline.Seconds(PlaybackTimeline.MediaTimeOffsetSeconds - plan.Origin);

    /// <summary> The output side of every video run. </summary>
    private static void AddVideoMux(FfmpegArgumentList args, SegmentPlan plan)
        => args.Add("-map_metadata", "-1").Add("-map_chapters", "-1")     // no metadata in the init (byte-identical inits)
               .Add("-fflags", "+bitexact").Add("-flags:v", "+bitexact")   // no encoder string in the init
               .Add("-avoid_negative_ts", "disabled")                      // no make_zero shift of each run
               .Add("-output_ts_offset", OutputOffset(plan))               // media time = t + 10 s
               .Add("-video_track_timescale", "90000")                     // fixed timescale across variants
               .Add("-movflags", VideoMovFlags)                            // empty_moov, frag_discont, negative_cts_offsets …
               .Add("-f", "mp4");

    /// <summary> The output side of every audio run (<paramref name="audio"/>: a copied Dolby track waits for its first frame). </summary>
    private static void AddAudioMux(FfmpegArgumentList args, SegmentPlan plan, AudioRenditionSpec audio)
        => args.Add("-map_metadata", "-1").Add("-map_chapters", "-1")
               .Add("-fflags", "+bitexact").Add("-flags:a", "+bitexact")
               .Add("-avoid_negative_ts", "disabled")
               .Add("-output_ts_offset", OutputOffset(plan))
               .Add("-movflags", audio.Mode == AudioRenditionMode.Copy && audio.FrameSamples != PlaybackTimeline.AacFrameSamples ? DolbyAudioMovFlags : AudioMovFlags)
               .Add("-frag_duration", "500000")                            // audio fragments by duration
               .Add("-f", "mp4");

    /// <summary> AAC-LC on the global 1024-sample grid from <paramref name="firstPts"/> (samples at 48 kHz). </summary>
    private static void AddAacEncode(FfmpegArgumentList args, AudioRenditionSpec spec, long firstPts)
        => args.Add("-af", "aresample=48000:async=1:first_pts=" + firstPts.ToString(CultureInfo.InvariantCulture))
               .Add("-ac", spec.Channels.ToString(CultureInfo.InvariantCulture))
               .Add("-c:a", "aac")
               .Add("-b:a", (spec.Bitrate / 1000).ToString(CultureInfo.InvariantCulture) + "k");

    /// <summary>
    ///     The fixed options of <paramref name="encoder"/> as <see cref="AddEncoder"/> passes them (everything but the
    ///     rung's size, bitrate, level, B-frames and GOP, which are in its spec): the option part of an
    ///     <see cref="EncoderSignature"/>.
    /// </summary>
    /// <param name="encoder"> An encoder name. </param>
    /// <remarks>
    ///     The GPU vendors' strings name every fixed option <see cref="AddEncoder"/> passes them. An HDR rung's
    ///     <c>main10</c> profile is in its spec (<see cref="VideoTranscodeSpec.Range"/>), not here, so one signature covers both.
    /// </remarks>
    public static string EncoderOptions(string encoder) => encoder switch
    {
        PlaybackEncoders.Libx264          => "preset=veryfast;profile=high;sc_threshold=0;forced-idr=1;x264-params=open-gop=0:scenecut=0",
        PlaybackEncoders.VideoToolboxH264 => "profile=high;allow_sw=0",
        PlaybackEncoders.VideoToolboxHevc => "profile=main;tag=hvc1;allow_sw=0",
        PlaybackEncoders.NvencH264        => "preset=" + NvencPreset + ";profile=high;rc=vbr;spatial_aq=1;forced-idr=1;no-scenecut=1",
        PlaybackEncoders.NvencHevc        => "preset=" + NvencPreset + ";profile=main;tag=hvc1;rc=vbr;spatial_aq=1;forced-idr=1;no-scenecut=1",
        PlaybackEncoders.QsvH264          => "preset=" + RungPreset + ";profile=high;forced_idr=1;adaptive_i=0;adaptive_b=0",
        PlaybackEncoders.QsvHevc          => "preset=" + RungPreset + ";profile=main;tag=hvc1;forced_idr=1;adaptive_i=0;adaptive_b=0",
        PlaybackEncoders.VaapiH264        => "profile=high;rc_mode=VBR",
        PlaybackEncoders.VaapiHevc        => "profile=main;tag=hvc1;rc_mode=VBR",
        PlaybackEncoders.AmfH264          => "usage=transcoding;quality=" + AmfQuality + ";profile=high;rc=vbr_peak;enforce_hrd=1;forced_idr=1",
        PlaybackEncoders.AmfHevc          => "usage=transcoding;quality=" + AmfQuality + ";profile=main;tag=hvc1;rc=vbr_peak;enforce_hrd=1;forced_idr=1",
        _                                 => "",
    };

    /// <summary> The preset libx264 rungs use (<c>veryfast</c>); the GPU vendors take the transcoder's mapping of it. </summary>
    internal const string RungPreset = "veryfast";

    /// <summary> NVENC's preset for <see cref="RungPreset"/> (the transcoder's <c>MapNvencPreset</c>: <c>fast</c>). </summary>
    private static string NvencPreset => TranscodingService.MapNvencPreset(RungPreset);

    /// <summary> AMF's quality for <see cref="RungPreset"/> (the transcoder's <c>MapAmfPreset</c>: <c>speed</c>). </summary>
    private static string AmfQuality => TranscodingService.MapAmfPreset(RungPreset);

    /// <summary>
    ///     The forced-IDR self-test run of <paramref name="spec"/>'s encoder: 3.5 s of a synthetic
    ///     640×360 23.976 fps source, trimmed from <paramref name="trimFrom"/> exactly as an accurate chunk start trims, with
    ///     IDRs forced 0.5 ms before every boundary of <paramref name="plan"/> and the chunk mux flags. The splitter then
    ///     checks every boundary starts with a sync sample (<see cref="SplitterIssueKind.MissingSyncSample"/> otherwise).
    /// </summary>
    /// <param name="spec"> A rung of the encoder under test. </param>
    /// <param name="plan"> Boundaries to force (a fixed plan over the 3.5 s). </param>
    /// <param name="first"> First segment the run produces (0, or a later one for the init-stability run). </param>
    /// <param name="sourceSize"> Size of the synthetic source (<c>WxH</c>; the micro-benchmark uses 1920x1080). </param>
    /// <param name="rate"> Its frame rate (an ffmpeg rational). </param>
    /// <param name="encoderDevice"> The device a VAAPI or Quick Sync encoder opens (as for <see cref="TranscodeChunk"/>). </param>
    public static PlaybackRun SelfTestRun(VideoTranscodeSpec spec, SegmentPlan plan, int first, string sourceSize = "640x360", string rate = "24000/1001",
                                          PlaybackEncoderDevice? encoderDevice = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(plan);
        if (first < 0 || first >= plan.Count) throw new ArgumentOutOfRangeException(nameof(first));
        spec = spec.Plain;                                                 // synthetic SDR software frames: no mapper, no overlay
        if (!System.Text.RegularExpressions.Regex.IsMatch(sourceSize, "^[0-9]{2,5}x[0-9]{2,5}$") || !System.Text.RegularExpressions.Regex.IsMatch(rate, "^[0-9]{1,6}(/[0-9]{1,6})?$"))
            throw new ArgumentException("A synthetic source needs a WxH size and a rational rate.");
        var args = Head();
        AddEncoderDevice(args, spec, encoderDevice);                       // the device a VAAPI/Quick Sync encoder opens
        args.Add("-f", "lavfi").Add("-i", "testsrc2=size=" + sourceSize + ":rate=" + rate + ":duration=" + PlaybackTimeline.Seconds(plan.Duration + 0.5));
        args.Add("-map", "0:v:0").Add("-an").Add("-sn").Add("-dn")
            .Add("-vf", VideoFilter(spec, first == 0 ? null : plan.Boundaries[first] - PlaybackTimeline.ForcedKeyframeLead))
            .Add("-fps_mode", "passthrough").Add("-enc_time_base", "demux");
        AddEncoder(args, spec);
        AddEncoderCard(args, spec, encoderDevice);
        var keys = new List<string>();
        for (var n = first; n < plan.Count; n++) keys.Add(n == 0 ? PlaybackTimeline.KeyframeTime(0) : PlaybackTimeline.KeyframeTime(plan.Boundaries[n] - PlaybackTimeline.ForcedKeyframeLead));
        args.Add("-force_key_frames", string.Join(',', keys));
        AddVideoMux(args, plan);
        args.Add("pipe:1");
        double?[] starts = plan.Boundaries.Select(b => (double?)b).ToArray();
        starts[0] = null;
        return new PlaybackRun(args, VideoSplitter(plan, first, plan.Count, starts) with { StartTolerance = 0.02, RunStartTolerance = 0.02, EndAtNextSyncSample = false });
    }

    /// <summary>
    ///     NVENC's <c>-gpu N</c> on a host with several NVIDIA GPUs, so the chunk encodes on the card its slot is booked on.
    ///     Nothing for a single card (its command stays as it was) or any other encoder.
    /// </summary>
    private static void AddEncoderCard(FfmpegArgumentList args, VideoTranscodeSpec spec, PlaybackEncoderDevice? device)
    {
        if (device?.GpuIndex is int index && spec.Encoder is PlaybackEncoders.NvencH264 or PlaybackEncoders.NvencHevc)
            args.Add("-gpu", index.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary> The encoder arguments, plus the pinned level and B-frames (colour tags are set by the filter). </summary>
    private static void AddEncoder(FfmpegArgumentList args, VideoTranscodeSpec spec)
    {
        var bitrate = (spec.Bitrate / 1000).ToString(CultureInfo.InvariantCulture) + "k";
        var maxrate = (spec.MaxRate / 1000).ToString(CultureInfo.InvariantCulture) + "k";
        var bufsize = (spec.BufferSize / 1000).ToString(CultureInfo.InvariantCulture) + "k";
        var gop     = spec.GopFrames.ToString(CultureInfo.InvariantCulture);
        var hevc    = PlaybackEncoders.IsHevc(spec.Encoder);
        if (spec.Hdr && !hevc) throw new ArgumentException("An HDR rung is HEVC Main10.", nameof(spec));
        switch (spec.Encoder)
        {
            case PlaybackEncoders.Libx264:
                args.Add("-c:v", "libx264").Add("-preset", "veryfast").Add("-profile:v", "high").Add("-level:v", spec.Level)
                    .Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-keyint_min", gop).Add("-sc_threshold", "0")
                    .Add("-bf", spec.BFrames.ToString(CultureInfo.InvariantCulture))
                    .Add("-forced-idr", "1").Add("-x264-params", "open-gop=0:scenecut=0");
                break;
            case PlaybackEncoders.VideoToolboxH264:
                args.Add("-c:v", "h264_videotoolbox").Add("-profile:v", "high").Add("-level:v", spec.Level)
                    .Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-bf", spec.BFrames.ToString(CultureInfo.InvariantCulture))
                    .Add("-allow_sw", "0");
                break;
            case PlaybackEncoders.VideoToolboxHevc:
                // Main 8-bit SDR, the hvc1 sample entry (hvcC in the init), no B-frames; VideoToolbox HEVC has no
                // level option (it picks the level the spec predicts) and honours forced keyframes. An HDR rung is Main10 from
                // the graph's p010le frames.
                args.Add("-c:v", "hevc_videotoolbox").Add("-profile:v", spec.Hdr ? "main10" : "main").Add("-tag:v", "hvc1")
                    .Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-bf", spec.BFrames.ToString(CultureInfo.InvariantCulture))
                    .Add("-allow_sw", "0");
                break;
            case PlaybackEncoders.NvencH264:
            case PlaybackEncoders.NvencHevc:
                // The transcoder's NVENC branch (-rc vbr, its conservative -spatial_aq 1 — temporal AQ fails on
                // Pascal and older) without its 32-frame lookahead, under the rung's VBV; forced keyframes become IDRs
                // (-forced-idr), no B-frames, no scene-cut keyframes, the transcoder's preset for veryfast.
                args.Add("-c:v", spec.Encoder).Add("-preset", NvencPreset)
                    .Add("-profile:v", hevc ? (spec.Hdr ? "main10" : "main") : "high").Add("-level:v", spec.Level);
                if (hevc) args.Add("-tag:v", "hvc1");
                args.Add("-rc", "vbr").Add("-spatial_aq", "1")
                    .Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-bf", "0").Add("-forced-idr", "1").Add("-no-scenecut", "1");
                break;
            case PlaybackEncoders.QsvH264:
            case PlaybackEncoders.QsvHevc:
                // The transcoder's conservative Quick Sync branch (no lookahead or extbrc: iGPUs without oneVPL
                // lookahead fail at frame 0) under the rung's VBV, its preset as passed (veryfast); forced keyframes become IDRs
                // (-forced_idr), no B-frames, no adaptive I/B placement. No level: Quick Sync's level numbers are its own.
                args.Add("-c:v", spec.Encoder).Add("-preset", RungPreset)
                    .Add("-profile:v", hevc ? (spec.Hdr ? "main10" : "main") : "high");
                if (hevc) args.Add("-tag:v", "hvc1");
                args.Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-bf", "0").Add("-forced_idr", "1").Add("-adaptive_i", "0").Add("-adaptive_b", "0");
                break;
            case PlaybackEncoders.VaapiH264:
            case PlaybackEncoders.VaapiHevc:
                // VAAPI under the rung's VBV (-rc_mode VBR; the transcoder's calibrated CQP has no rate bound a
                // rung could declare), no B-frames; VAAPI encodes every forced keyframe as an IDR. Its level names have no ".0".
                args.Add("-c:v", spec.Encoder)
                    .Add("-profile:v", hevc ? (spec.Hdr ? "main10" : "main") : "high").Add("-level:v", VaapiLevel(spec.Level));
                if (hevc) args.Add("-tag:v", "hvc1");
                args.Add("-rc_mode", "VBR")
                    .Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-bf", "0");
                break;
            case PlaybackEncoders.AmfH264:
            case PlaybackEncoders.AmfHevc:
                // The transcoder's AMF branch (-rc vbr_peak -enforce_hrd 1: AMF ignores -maxrate in plain VBR),
                // its quality for veryfast, under the rung's VBV; forced keyframes become IDRs (-forced_idr), no B-frames.
                args.Add("-c:v", spec.Encoder).Add("-usage", "transcoding").Add("-quality", AmfQuality)
                    .Add("-profile:v", hevc ? (spec.Hdr ? "main10" : "main") : "high").Add("-level:v", spec.Level);
                if (hevc) args.Add("-tag:v", "hvc1");
                args.Add("-rc", "vbr_peak").Add("-enforce_hrd", "1")
                    .Add("-b:v", bitrate).Add("-maxrate", maxrate).Add("-bufsize", bufsize)
                    .Add("-g", gop).Add("-bf", "0").Add("-forced_idr", "1");
                break;
            default:
                throw new ArgumentException($"Unsupported playback encoder '{spec.Encoder}'.", nameof(spec));
        }
    }

    /// <summary> A level as VAAPI names it: <c>4.0</c> → <c>4</c>, <c>3.1</c> stays (its constants have no <c>.0</c> forms). </summary>
    private static string VaapiLevel(string level) => level.EndsWith(".0", StringComparison.Ordinal) ? level[..^2] : level;

    private static void Validate(PlaybackInput input, SegmentPlan plan, int k)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(plan);
        if (k < 0 || k >= plan.Count) throw new ArgumentOutOfRangeException(nameof(k), "The start segment is outside the plan.");
    }
}
