using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The box splitter on real ffmpeg output: runs built by <see cref="FfmpegPlaybackArgs"/> exit 0
///     and split exactly per plan — every segment starts on a sync sample, <c>tfdt</c> is continuous on the original
///     timeline (segment 0 anchored to the offset), durations match the plan, inits are identical across restarts, copy
///     segments from a restart at k are byte-identical to a continuous run, and AAC copy runs are byte-identical too.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class BoxSplitterTests(PlaybackTestMedia media)
{
    private static readonly string Ffmpeg = PlaybackBinaries.FfmpegPath;

    private async Task<(SegmentPlan Plan, KeyframeIndex Index)> PlanAsync(string name, SegmentPlanMode mode, double? frameRate = null)
    {
        var path = media.Get(name);
        var index = new KeyframeIndex
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan,
            Keyframes = PlaybackTestMedia.ProbeKeyframes(path),
        };
        await Task.CompletedTask;
        return (SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), mode, frameRate), index);
    }

    private static async Task<PlaybackRunResult> RunAsync(PlaybackRun run, string directory)
    {
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, new DirectorySegmentSink(directory), CancellationToken.None);
        result.Primary.Issues.Should().BeEmpty(result.StandardError);
        return result;
    }

    private static Fmp4TrackDefaults Defaults(string directory) => Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(directory, "init.mp4"))).Track.Defaults;

    /// <summary> Every written segment: sync first, tfdt continuous, durations on the plan. </summary>
    private static void AssertTimeline(string directory, SegmentPlan plan, int first, int end, double durationTolerance)
    {
        var info = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(directory, "init.mp4"))).Track;
        long? expectedTfdt = null;
        for (var n = first; n < end; n++)
        {
            var samples = PlaybackTestMedia.Samples(Path.Combine(directory, $"{n}.m4s"), info.Defaults);
            samples[0].IsSync.Should().BeTrue($"segment {n} starts on a sync sample");
            if (n == 0) samples[0].Dts.Should().Be((long)(PlaybackTimeline.MediaTimeOffsetSeconds * info.Timescale), "segment 0 is anchored to the offset");
            if (expectedTfdt is { } e) samples[0].Dts.Should().Be(e, $"segment {n} continues where {n - 1} ended");
            var duration = samples.Sum(s => s.Duration);
            // The last segment ends with the stream, which may end a little before the container duration (audio).
            var tolerance = n == plan.Count - 1 ? 0.1 : durationTolerance;
            ((double)duration / info.Timescale).Should().BeApproximately(plan.DurationOf(n), tolerance, $"segment {n} lasts its EXTINF");
            expectedTfdt = samples[0].Dts + duration;
        }
    }

    [FfmpegFact]
    public async Task A_copy_run_splits_per_plan_and_a_restart_at_k_is_byte_identical()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        plan.Count.Should().BeGreaterThan(3);
        var input = media.Input("h264.mkv");
        var full = media.NewDirectory("copy-0");
        var r0 = await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec()), full);
        r0.ExitCode.Should().Be(0);
        r0.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, plan.Count));
        r0.Primary.Track!.Codec.Should().StartWith("avc1.");
        AssertTimeline(full, plan, 0, plan.Count, durationTolerance: 1e-6);

        var k = plan.Count / 2;
        var restart = media.NewDirectory("copy-k");
        var rk = await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, k, new VideoCopySpec()), restart);
        rk.Primary.DroppedBefore.Should().BeGreaterThan(0, "the run seeks one segment early and drops it");
        File.ReadAllBytes(Path.Combine(restart, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(full, "init.mp4")), "inits are identical across runs");
        for (var n = k; n < plan.Count; n++)
            File.ReadAllBytes(Path.Combine(restart, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(full, $"{n}.m4s")), $"segment {n} from a restart at {k}");

        // A bounded run [k, k + 2) stops ffmpeg itself and writes exactly those segments.
        var bounded = media.NewDirectory("copy-bounded");
        var rb = await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, 1, new VideoCopySpec(), end: 3), bounded);
        rb.Primary.ReachedEnd.Should().BeTrue();
        rb.Primary.Segments.Select(s => s.Index).Should().Equal(1, 2);
        Directory.GetFiles(bounded, "*.partial").Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task An_mp4_starting_at_one_point_four_seconds_anchors_segment_zero_and_keeps_its_pts()
    {
        var (plan, index) = await PlanAsync("h264-offset.mp4", SegmentPlanMode.Copy);
        index.Keyframes[0].Should().BeApproximately(1.4, 0.001);
        var dir = media.NewDirectory("copy-offset");
        var run = await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(media.Input("h264-offset.mp4"), plan, 0, new VideoCopySpec()), dir);
        run.Primary.Segments[0].FirstPts.Should().BeApproximately(1.4, 0.001, "t = source PTS: the first frame keeps its time");
        AssertTimeline(dir, plan, 0, plan.Count, 1e-6);
        AssertFillerAnchor(dir, lead: 1.4, frame: 1 / 30.0);
    }

    /// <summary>
    ///     The segment-0 anchor: a filler copy of the first sync sample covers [0, lead) at DTS = PTS = offset, and the real
    ///     first frame keeps its PTS and a one-frame duration — so a seek inside the lead shows the right frame (stretching
    ///     frame 0 over the lead would make Chromium show it for 2.5 s).
    /// </summary>
    private static void AssertFillerAnchor(string directory, double lead, double frame, double frameTolerance = 0.0005)
    {
        var bytes   = File.ReadAllBytes(Path.Combine(directory, "0.m4s"));
        var samples = PlaybackTestMedia.Samples(Path.Combine(directory, "0.m4s"), Defaults(directory));
        var offset  = (long)(PlaybackTimeline.MediaTimeOffsetSeconds * PlaybackTimeline.VideoTimescale);
        var filler  = samples[0];
        var first   = samples[1];
        filler.IsSync.Should().BeTrue("the filler repeats the first keyframe");
        filler.Dts.Should().Be(offset);
        filler.Cts.Should().Be(0, "the filler is presented at playlist time 0");
        ((double)filler.Duration / PlaybackTimeline.VideoTimescale).Should().BeApproximately(lead, 0.002, "the filler covers the lead");
        first.IsSync.Should().BeTrue();
        ((double)first.Pts / PlaybackTimeline.VideoTimescale - PlaybackTimeline.MediaTimeOffsetSeconds).Should().BeApproximately(lead, 0.002, "the first frame keeps its PTS");
        ((double)first.Duration / PlaybackTimeline.VideoTimescale).Should().BeApproximately(frame, frameTolerance, "the first frame lasts one frame, not the lead");
        filler.Size.Should().Be(first.Size);
        var moof = Fmp4Boxes.Read(bytes).First(b => b.Type == "moof");
        bytes.AsSpan(moof.Start + (int)filler.Offset, filler.Size).SequenceEqual(bytes.AsSpan(moof.Start + (int)first.Offset, first.Size))
             .Should().BeTrue("the filler carries the first keyframe's bytes");
    }

    [FfmpegFact]
    public async Task A_transcoded_segment_zero_of_a_late_file_gets_the_filler_anchor_too()
    {
        var (plan, _) = await PlanAsync("h264-offset.mp4", SegmentPlanMode.TwoLevel, 30);
        var dir = media.NewDirectory("tc-offset");
        var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 500_000, Level = "3.0" };
        var run = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(media.Input("h264-offset.mp4"), plan, 0, 2, spec), dir);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(0, 1);
        AssertFillerAnchor(dir, lead: 1.4, frame: 1 / 30.0);
    }

    [FfmpegFact]
    public async Task An_edit_list_trimmed_mp4_keeps_its_first_gop_and_anchors_segment_zero()
    {
        // ffmpeg -ss 0.5 -c copy: the first keyframe is presented at −0.5 s and the frames after it decode from it. That GOP
        // must not be dropped as "before segment 0": video would start at the next keyframe and the run fail.
        var (plan, index) = await PlanAsync("h264-trimmed.mp4", SegmentPlanMode.Copy);
        index.Keyframes[0].Should().BeLessThan(0);
        var dir = media.NewDirectory("trimmed");
        var run = await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(media.Input("h264-trimmed.mp4"), plan, 0, new VideoCopySpec()), dir);
        run.Primary.DroppedBefore.Should().Be(0, "nothing before segment 0 is dropped");
        run.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, plan.Count));
        run.Primary.Segments[0].FirstPts.Should().BeApproximately(index.Keyframes[0], 0.001);
        AssertTimeline(dir, plan, 0, plan.Count, 1e-6);
        var samples = PlaybackTestMedia.Samples(Path.Combine(dir, "0.m4s"), Defaults(dir));
        samples.Select(s => s.Dts).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        // Every frame keeps its PTS: the negative ones (decoded, never shown) and the first shown one at 0.
        var pts = samples.Select(s => Math.Round((double)s.Pts / PlaybackTimeline.VideoTimescale - PlaybackTimeline.MediaTimeOffsetSeconds, 3)).OrderBy(p => p).ToList();
        pts[0].Should().BeApproximately(-0.5, 0.001);
        pts.Should().Contain(0);
    }

    [FfmpegFact]
    public async Task A_first_picture_that_is_not_an_idr_is_stretched_over_the_lead_and_an_idr_gets_the_filler()
    {
        // A file cut at an HEVC CRA keeps its RASL leading pictures. A copy of the CRA in front of it would make the real CRA
        // a mid-stream one whose RASL pictures are then decoded from references that do not exist — VideoToolbox decodes
        // 0 frames and hls.js fails fatally. A CRA (or any non-IDR) first picture has its first frame stretched over the
        // lead; an IDR keeps the filler.
        var (cra, craIndex) = await PlanAsync("hevc-cra-lead.mkv", SegmentPlanMode.Copy);
        craIndex.Keyframes[0].Should().BeGreaterThan(2, "the cut starts about 2.3 s in");
        var craDir = media.NewDirectory("cra-lead");
        await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(media.Input("hevc-cra-lead.mkv"), cra, 0, new VideoCopySpec { TagHvc1 = true }), craDir);
        var track = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(craDir, "init.mp4"))).Track;
        var bytes = File.ReadAllBytes(Path.Combine(craDir, "0.m4s"));
        var samples = PlaybackTestMedia.Samples(Path.Combine(craDir, "0.m4s"), track.Defaults);
        var moof = Fmp4Boxes.Read(bytes).First(b => b.Type == "moof");
        var first = samples[0];
        NalUnits.FirstPicture(bytes.AsSpan(moof.Start + (int)first.Offset, first.Size), track).Should().Be(FirstPictureKind.Other, "the cut starts on a CRA");
        first.IsSync.Should().BeTrue();
        first.Dts.Should().Be((long)(PlaybackTimeline.MediaTimeOffsetSeconds * PlaybackTimeline.VideoTimescale), "segment 0 is still anchored at t = 0");
        ((double)first.Pts / PlaybackTimeline.VideoTimescale - PlaybackTimeline.MediaTimeOffsetSeconds).Should().BeApproximately(craIndex.Keyframes[0], 0.002, "the CRA keeps its PTS");
        ((double)first.Duration / PlaybackTimeline.VideoTimescale).Should().BeGreaterThan(2, "the CRA's duration covers the lead: no filler copy");
        samples[1].IsSync.Should().BeFalse("no second copy of the CRA follows");
        DecodeErrors(craDir, "0").Should().BeEmpty("the segment decodes without missing references");

        // An IDR start with the same lead keeps the filler.
        var (idr, idrIndex) = await PlanAsync("hevc-idr-lead.mkv", SegmentPlanMode.Copy);
        var idrDir = media.NewDirectory("idr-lead");
        await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(media.Input("hevc-idr-lead.mkv"), idr, 0, new VideoCopySpec { TagHvc1 = true }), idrDir);
        var idrTrack = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(idrDir, "init.mp4"))).Track;
        var idrBytes = File.ReadAllBytes(Path.Combine(idrDir, "0.m4s"));
        var idrSample = PlaybackTestMedia.Samples(Path.Combine(idrDir, "0.m4s"), idrTrack.Defaults)[1];
        var idrMoof = Fmp4Boxes.Read(idrBytes).First(b => b.Type == "moof");
        NalUnits.FirstPicture(idrBytes.AsSpan(idrMoof.Start + (int)idrSample.Offset, idrSample.Size), idrTrack).Should().Be(FirstPictureKind.Idr);
        // The lead is the first keyframe's PTS: 2.5 s from FFmpeg 8.1, 2.521 s from 7.1 (the Docker image's), whose demuxer starts
        // the AAC track at its encoder delay (−0.021 s), so -output_ts_offset 2.5 lands the video 0.021 s later.
        AssertFillerAnchor(idrDir, lead: idrIndex.Keyframes[0], frame: 1001.0 / 24000, frameTolerance: 0.002);
        DecodeErrors(idrDir, "0").Should().BeEmpty();
    }

    /// <summary> ffmpeg's decoder errors for the audio of <paramref name="path"/> (empty = it decodes cleanly). </summary>
    private static string AudioDecodeErrors(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Ffmpeg) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-v", "error", "-i", path, "-map", "0:a:0", "-f", "null", "-" }) start.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        _ = stdout.Result;
        return errors.Trim();
    }

    /// <summary> ffmpeg's decoder errors for init + the given segments (empty = they decode cleanly). </summary>
    private static string DecodeErrors(string directory, params string[] segments)
    {
        var joined = Path.Combine(directory, "joined-" + string.Join('-', segments) + ".mp4");
        using (var file = File.Create(joined))
        {
            file.Write(File.ReadAllBytes(Path.Combine(directory, "init.mp4")));
            foreach (var n in segments) file.Write(File.ReadAllBytes(Path.Combine(directory, n + ".m4s")));
        }
        var start = new System.Diagnostics.ProcessStartInfo(Ffmpeg) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-v", "error", "-i", joined, "-map", "0:v:0", "-f", "null", "-" }) start.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        _ = stdout.Result;
        return errors.Trim();
    }

    [FfmpegFact]
    public async Task An_audio_copy_run_from_segment_zero_starts_at_the_file_s_first_audio_frame()
    {
        // The AAC of a file starting at 1.4 s begins after the grid snap, not at boundary 0; such a run must not fail with
        // StartMismatch (and have the segment served from another producer).
        var (plan, _) = await PlanAsync("h264-offset.mp4", SegmentPlanMode.Copy);
        var dir = media.NewDirectory("audio-offset");
        var spec = new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy };
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.AudioRun(media.Input("h264-offset.mp4"), plan, 0, spec), new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().BeEmpty();
        result.Primary.Segments[0].FirstPts.Should().BeGreaterThan(1.3);
    }

    [FfmpegTheory]
    [InlineData(1, "ac3", "ac-3")]
    [InlineData(2, "eac3", "ec-3")]
    public async Task A_copied_dolby_track_is_split_on_its_1536_sample_frames_seamlessly_and_restartably(int streamIndex, string codec, string codecString)
    {
        // A Matroska film with AC-3 5.1 and E-AC-3 5.1 tracks, copied for a device that plays them: every frame keeps its
        // 1536 samples (snapped to the AAC grid, 1024, it would play out of time), the segments join without a gap, the
        // joined stream decodes cleanly to the file's length, and a run restarted at a later segment writes the same bytes.
        var (input, plan) = DolbyFilm("dolby-src");
        var spec = new AudioRenditionSpec { StreamIndex = streamIndex, Mode = AudioRenditionMode.Copy, Channels = 6, FrameSamples = PlaybackDecider.DolbyFrameSamples };

        var whole = media.NewDirectory("dolby-" + codec);
        var result = await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, 0, spec), whole);
        var track = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(whole, "init.mp4"))).Track;
        track.Codec.Should().Be(codecString, "the master playlist declares the copied codec");
        track.Channels.Should().Be(6);
        result.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, plan.Count));
        var defaults = Defaults(whole);
        long? next = null;
        foreach (var segment in result.Primary.Segments)
        {
            var samples = PlaybackTestMedia.Samples(Path.Combine(whole, segment.Index + ".m4s"), defaults);
            samples.Should().OnlyContain(s => s.Duration == PlaybackDecider.DolbyFrameSamples, $"segment {segment.Index} keeps the frames' own length");
            if (next is { } expected) segment.BaseMediaDecodeTime.Should().Be(expected, $"segment {segment.Index} continues the one before");
            next = segment.BaseMediaDecodeTime + samples.Sum(s => (long)s.Duration);
        }
        var joined = Path.Combine(whole, "joined.mp4");
        await using (var file = File.Create(joined))
        {
            await file.WriteAsync(await File.ReadAllBytesAsync(Path.Combine(whole, "init.mp4")));
            foreach (var segment in result.Primary.Segments) await file.WriteAsync(await File.ReadAllBytesAsync(Path.Combine(whole, segment.Index + ".m4s")));
        }
        AudioDecodeErrors(joined).Should().BeEmpty("the copied frames decode across every segment join");
        // The audio runs from the first segment's start to the last one's end: the file's 20 s (media time is t + 10 s).
        var first = result.Primary.Segments[0].BaseMediaDecodeTime;
        ((double)(next!.Value - first) / track.Timescale).Should().BeApproximately(20, 0.05);
        ((double)first / track.Timescale).Should().BeApproximately(PlaybackTimeline.MediaTimeOffsetSeconds, 0.05, "playback time 0 is media time 10 s");

        var restarted = media.NewDirectory("dolby-" + codec + "-k2");
        await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, 2, spec), restarted);
        for (var n = 2; n < plan.Count; n++)
            File.ReadAllBytes(Path.Combine(restarted, n + ".m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(whole, n + ".m4s")), $"segment {n} is the same from any run");
        spec.Canonical.Should().EndWith("|copy|f1536", "a Dolby copy is cached apart from an AAC one");
    }

    /// <summary> A 20 s Matroska film: H.264 (keyframes every 2 s), AC-3 5.1 (stream 1) and E-AC-3 5.1 (stream 2), on a copy plan. </summary>
    private (PlaybackInput Input, SegmentPlan Plan) DolbyFilm(string label)
    {
        var source = Path.Combine(media.NewDirectory(label), "Dolby Audio (2021).mkv");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                               "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=20", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=20",
                               "-map", "0:v", "-map", "1:a", "-map", "1:a",
                               "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-bf", "0",
                               "-c:a:0", "ac3", "-b:a:0", "448k", "-ac:a:0", "6", "-c:a:1", "eac3", "-b:a:1", "640k", "-ac:a:1", "6", source]);
        var info = new FileInfo(source);
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(source) };
        return (new PlaybackInput(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks), source),
                SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(source), SegmentPlanMode.Copy, 24));
    }

    [FfmpegTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_single_demux_run_of_a_copied_dolby_track_writes_the_separate_runs_bytes_in_step_with_the_video(int streamIndex)
    {
        // A Direct Stream session keeping Dolby audio is one process (video copy + the copied AC-3 / E-AC-3 track): its
        // segments are the separate runs', byte for byte, from the start and from k, and the audio starts with the video.
        if (OperatingSystem.IsWindows()) return;
        var (input, plan) = DolbyFilm("dsd-src-" + streamIndex);
        var dolby = new AudioRenditionSpec { StreamIndex = streamIndex, Mode = AudioRenditionMode.Copy, Channels = 6, FrameSamples = PlaybackDecider.DolbyFrameSamples };
        foreach (var k in new[] { 0, plan.Count / 2 })
        {
            var video = media.NewDirectory($"dsd-video-{streamIndex}-{k}");
            var audio = media.NewDirectory($"dsd-audio-{streamIndex}-{k}");
            var fifo = Path.Combine(media.NewDirectory($"dsd-fifo-{streamIndex}-{k}"), "audio.fifo");
            var run = FfmpegPlaybackArgs.DirectStreamRun(input, plan, k, new VideoCopySpec(), dolby, PlaybackBinaries.FileUrl(fifo));
            var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, new DirectorySegmentSink(video), CancellationToken.None, new DirectorySegmentSink(audio), fifo);
            result.Primary.Issues.Should().BeEmpty(result.StandardError);
            result.Secondary!.Issues.Should().BeEmpty(result.StandardError);

            var copy = media.NewDirectory($"dsd-copy-{streamIndex}-{k}");
            await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, k, new VideoCopySpec()), copy);
            var separate = media.NewDirectory($"dsd-sep-{streamIndex}-{k}");
            await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, k, dolby), separate);
            File.ReadAllBytes(Path.Combine(audio, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(separate, "init.mp4")), $"audio init from {k}");
            for (var n = k; n < plan.Count; n++)
            {
                File.ReadAllBytes(Path.Combine(video, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(copy, $"{n}.m4s")), $"video {n} from {k}");
                File.ReadAllBytes(Path.Combine(audio, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(separate, $"{n}.m4s")), $"audio {n} from {k}");
            }
            // In step: each segment's audio begins within one Dolby frame (32 ms) of its video.
            var videoTrack = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(video, "init.mp4"))).Track;
            var audioTrack = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(audio, "init.mp4"))).Track;
            for (var n = k; n < plan.Count; n++)
            {
                var v = PlaybackTestMedia.Samples(Path.Combine(video, $"{n}.m4s"), videoTrack.Defaults)[0];
                var a = PlaybackTestMedia.Samples(Path.Combine(audio, $"{n}.m4s"), audioTrack.Defaults)[0];
                ((double)a.Pts / audioTrack.Timescale).Should().BeApproximately((double)v.Pts / videoTrack.Timescale, 0.033, $"segment {n} from {k}");
            }
        }
    }

    [FfmpegFact]
    public async Task A_sub_boundary_inside_a_long_frame_gap_takes_the_next_idr_without_failing()
    {
        // A sparse variable-frame-rate source (a 2 s gap at 3–5 s) and a two-level sub-boundary at 3.33 s inside it: the IDR
        // lands 1.7 s late. A fixed 0.11 s tolerance would discard both segments and loop the chunk.
        var source = Path.Combine(media.NewDirectory("vfr"), "Sparse Screen (2020).mkv");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=25:d=12",
                               "-vf", "select='not(between(t,3,5))'", "-fps_mode", "passthrough", "-c:v", "libx264", "-preset", "ultrafast",
                               "-g", "250", "-bf", "0", source]);
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(source) };
        var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(source), SegmentPlanMode.TwoLevel, 25);
        plan.Boundaries.Should().Contain(b => b > 3 && b < 5, "a sub-boundary falls inside the gap");
        var info = new FileInfo(source);
        var input = new PlaybackInput(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks), source);
        var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var dir = media.NewDirectory("vfr-out");
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, plan.Count, spec), new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().BeEmpty(result.StandardError);
        result.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, plan.Count));
        // No gap: every segment starts where the previous one ended.
        for (var n = 1; n < plan.Count; n++)
        {
            var previous = result.Primary.Segments[n - 1];
            var expected = previous.BaseMediaDecodeTime + (long)Math.Round(previous.Duration * PlaybackTimeline.VideoTimescale);
            result.Primary.Segments[n].BaseMediaDecodeTime.Should().BeCloseTo(expected, 1, $"segment {n} continues segment {n - 1}");
        }
    }

    [FfmpegFact]
    public async Task An_audio_gap_writes_the_complete_segment_before_it()
    {
        // AAC with no audio from 5 s to 12 s; segment [4, 8) is complete when the next frame (at 12) arrives, and is not
        // discarded with the gap (it would never be produced).
        var source = Path.Combine(media.NewDirectory("gap"), "Gap Audio (2019).mka");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=20",
                               "-af", "aselect='not(between(t,5,12))'", "-c:a", "aac", "-b:a", "96k", source]);
        var plan = SegmentPlanner.Plan(null, 20, SegmentPlanMode.Fixed, startTime: 0);
        var info = new FileInfo(source);
        var input = new PlaybackInput(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks), source);
        var dir = media.NewDirectory("gap-out");
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.AudioRun(input, plan, 0, new AudioRenditionSpec { StreamIndex = 0, Mode = AudioRenditionMode.Copy }),
                                                         new DirectorySegmentSink(dir), CancellationToken.None);
        var written = result.Primary.Segments.Select(s => s.Index).ToList();
        written.Should().Contain(1, "the segment before the gap is complete and written");
        // The hole is filled with silent AAC-LC frames on the grid, so the segment inside it is written too (unfilled, it
        // would be unproducible: MissingSyncSample, 503 for good).
        written.Should().Equal([0, 1, 2, 3, 4], "every segment is written, the silent one included");
        result.Primary.Issues.Should().BeEmpty();
        result.Primary.AudioFramesFilled.Should().BeGreaterThan((int)(6.5 * 48000 / 1024));
    }

    [FfmpegFact]
    public async Task A_sink_that_cannot_write_stops_the_run_at_once()
    {
        // A disk-full sink is not taken for a broken pipe (ffmpeg would not be killed and the rest of the source would be
        // drained): the run stops with a SinkFailed issue on the first failed write.
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var sink = new FailingSink(media.NewDirectory("full"), failAt: 1);
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.VideoCopyRun(media.Input("h264.mkv"), plan, 0, new VideoCopySpec()), sink, CancellationToken.None);
        result.Primary.Issues.Should().Contain(i => i.Kind == SplitterIssueKind.SinkFailed);
        result.Killed.Should().BeTrue("the producer is stopped, not drained");
        result.Primary.Segments.Select(s => s.Index).Should().Equal(0);
        sink.Writes.Should().Be(2, "nothing is written after the failure");
    }

    /// <summary> A sink whose segment writes fail from <c>failAt</c> on (like a full disk). </summary>
    private sealed class FailingSink(string directory, int failAt) : ISegmentSink
    {
        private readonly DirectorySegmentSink _inner = new(directory);

        public int Writes { get; private set; }

        public ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken) => _inner.WriteInitAsync(init, info, cancellationToken);

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            Writes++;
            if (segment.Index >= failAt) throw new IOException("No space left on device");
            await _inner.WriteSegmentAsync(segment, cancellationToken);
        }
    }

    [FfmpegFact]
    public async Task Open_gop_hevc_copy_runs_are_byte_identical_from_any_k()
    {
        var (plan, _) = await PlanAsync("hevc-opengop.mkv", SegmentPlanMode.Copy);
        var input = media.Input("hevc-opengop.mkv");
        var full = media.NewDirectory("hevc-0");
        var r0 = await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec { TagHvc1 = true }), full);
        r0.Primary.Track!.Codec.Should().StartWith("hvc1.");
        r0.Primary.Track.SampleEntryChildren.Should().Contain("hvcC");
        var k = plan.Count - 2;
        var restart = media.NewDirectory("hevc-k");
        await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, k, new VideoCopySpec { TagHvc1 = true }), restart);
        for (var n = k; n < plan.Count; n++)
            File.ReadAllBytes(Path.Combine(restart, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(full, $"{n}.m4s")));
        File.ReadAllBytes(Path.Combine(restart, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(full, "init.mp4")));
    }

    [FfmpegFact]
    public async Task Audio_copy_runs_are_byte_identical_and_aac_runs_have_identical_timing_from_any_k()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var input = media.Input("h264.mkv");
        var k = plan.Count / 2;

        var copy = new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy };
        var c0 = media.NewDirectory("acopy-0");
        var ck = media.NewDirectory("acopy-k");
        (await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, 0, copy), c0)).Primary.Track!.Codec.Should().Be("mp4a.40.2");
        await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, k, copy), ck);
        for (var n = k; n < plan.Count; n++)
            File.ReadAllBytes(Path.Combine(ck, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(c0, $"{n}.m4s")), $"AAC copy segment {n}");

        var aac = new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac };   // AC-3 5.1 → AAC 2.0
        var a0 = media.NewDirectory("aac-0");
        var ak = media.NewDirectory("aac-k");
        var first = await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, 0, aac), a0);
        first.Primary.Track!.Channels.Should().Be(2);
        first.Primary.Track.Timescale.Should().Be(48_000);
        await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, k, aac), ak);
        var defaults = Defaults(a0);
        for (var n = k; n < plan.Count; n++)
        {
            var x = PlaybackTestMedia.Samples(Path.Combine(a0, $"{n}.m4s"), defaults);
            var y = PlaybackTestMedia.Samples(Path.Combine(ak, $"{n}.m4s"), defaults);
            (y[0].Dts, y.Count).Should().Be((x[0].Dts, x.Count), $"AAC segment {n}: same tfdt and frame count from both runs");
        }
        // Every audio segment starts within half an AAC frame of its boundary and frames sit on the 1024-sample grid.
        for (var n = 0; n < plan.Count; n++)
        {
            var samples = PlaybackTestMedia.Samples(Path.Combine(a0, $"{n}.m4s"), defaults);
            var start = PlaybackTimeline.ToPlaybackSeconds(samples[0].Dts, 48_000);
            start.Should().BeApproximately(plan.Boundaries[n], 1024.0 / 48_000 / 2 + 1e-6);
            samples.Should().OnlyContain(s => s.Duration == 1024 && s.Cts == 0);
        }
    }

    [FfmpegFact]
    public async Task Transcode_chunks_split_on_their_forced_idrs_with_identical_inits_and_frame_exact_joins()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var input = media.Input("h264.mkv");
        var copy = media.NewDirectory("tc-copy");
        await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec()), copy);

        foreach (var encoder in Encoders())
        {
            var rung = new VideoTranscodeSpec { Encoder = encoder, Width = 426, Height = 240, Bitrate = 600_000, Level = "3.1" };
            var dir = media.NewDirectory("tc-" + encoder);
            var mid = plan.Count / 2;
            var a = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, mid, rung), dir);
            var b = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(input, plan, mid, plan.Count - mid, rung), dir);
            a.Primary.Track!.Codec.Should().Be(rung.Codec, "the pinned level makes CODECS predictable ({0})", encoder);
            b.Primary.Init.Should().Be(InitWriteOutcome.Identical, "chunk inits are byte-identical ({0})", encoder);
            a.Primary.Segments.Select(s => s.Index).Concat(b.Primary.Segments.Select(s => s.Index)).Should().Equal(Enumerable.Range(0, plan.Count));
            AssertTimeline(dir, plan, 0, plan.Count, durationTolerance: 1e-6);

            // Frame-exact joins: every transcoded segment has exactly the copy segment's frames (same PTS set).
            var td = Defaults(dir);
            var cd = Defaults(copy);
            for (var n = 0; n < plan.Count; n++)
            {
                var t = PlaybackTestMedia.Samples(Path.Combine(dir, $"{n}.m4s"), td).Select(s => s.Pts).Order().ToList();
                var c = PlaybackTestMedia.Samples(Path.Combine(copy, $"{n}.m4s"), cd).Select(s => s.Pts).Order().ToList();
                t.Should().Equal(c, $"segment {n} ({encoder})");
            }
            var init = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
            (init.Width, init.Height).Should().Be((426, 240));
            init.Color.Should().Be((1, 1, 1), "BT.709 colour tags are pinned");
        }
    }

    [FfmpegFact]
    public async Task A_two_level_plan_transcodes_short_segments_from_copy_aligned_chunk_starts()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.TwoLevel, 24000.0 / 1001);
        plan.Mode.Should().Be(SegmentPlanMode.TwoLevel);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 426, Height = 240, Bitrate = 600_000, Level = "3.1" };
        var dir = media.NewDirectory("two-level");
        var starts = Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).ToList();
        var k = starts[1];
        var next = starts.Count > 2 ? starts[2] : plan.Count;
        var run = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(PlaybackTestMedia_Input(), plan, k, next - k, rung), dir);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(k, next - k));
        AssertTimeline(dir, plan, k, next, durationTolerance: 1.0 / 23.976 + 1e-6);   // sub-boundaries are frame-snapped

        PlaybackInput PlaybackTestMedia_Input() => media.Input("h264.mkv");
    }

    [FfmpegFact]
    public async Task A_chunk_starting_inside_a_copy_segment_decodes_from_its_keyframe_and_gives_the_same_frames()
    {
        // A chunk may start at a two-level sub-boundary that is not a source keyframe. It seeks to the keyframe of its copy
        // segment and trims to the sub-boundary, so encode-ahead that resumes after a stopped chunk begins exactly where that
        // chunk ended instead of re-encoding Ready segments. A no-preroll seek to such a sub-boundary would land on the next
        // keyframe, 0.54 s late.
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.TwoLevel, 24000.0 / 1001);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 426, Height = 240, Bitrate = 600_000, Level = "3.1" };
        var starts = Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).ToList();
        var copy = starts.Zip(starts.Skip(1).Append(plan.Count)).First(p => p.Second - p.First >= 2 && p.First > 0);
        var (k, next) = copy;
        var inner = k + 1;
        plan.ChunkStart[inner].Should().BeFalse();

        var whole = media.NewDirectory("sub-whole");
        (await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(media.Input("h264.mkv"), plan, k, next - k, rung), whole)).Primary.Issues.Should().BeEmpty();
        var part = media.NewDirectory("sub-part");
        var args = FfmpegPlaybackArgs.TranscodeChunk(media.Input("h264.mkv"), plan, inner, next - inner, rung);
        var argv = args.Arguments.Arguments;
        var ss = double.Parse(argv[argv.ToList().IndexOf("-ss") + 1], System.Globalization.CultureInfo.InvariantCulture);
        ss.Should().BeApproximately(plan.KeyframeAt[k] + PlaybackTimeline.KeyframeSeekMargin, 1e-6, "it decodes from the copy segment's keyframe");
        argv.Should().Contain(a => a.StartsWith("trim=start=", StringComparison.Ordinal), "and trims to the sub-boundary");
        var run = await RunAsync(args, part);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(inner, next - inner));

        var info = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(whole, "init.mp4"))).Track;
        File.ReadAllBytes(Path.Combine(part, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(whole, "init.mp4")), "one init for the rung");
        for (var n = inner; n < next; n++)
        {
            var a = PlaybackTestMedia.Samples(Path.Combine(whole, $"{n}.m4s"), info.Defaults);
            var b = PlaybackTestMedia.Samples(Path.Combine(part, $"{n}.m4s"), info.Defaults);
            b[0].IsSync.Should().BeTrue();
            b.Select(x => x.Pts).Order().Should().Equal(a.Select(x => x.Pts).Order(), $"segment {n} has the same frames either way");
            b[0].Dts.Should().Be(a[0].Dts, $"segment {n} starts at the same time");
        }
    }

    [FfmpegFact]
    public async Task A_sub_boundary_between_two_source_frames_gets_its_IDR_on_the_next_frame_without_a_gap()
    {
        // A two-level sub-boundary snapped on the average frame-rate grid can sit 1 ms after a millisecond-rounded MKV frame,
        // so the forced IDR lands on the following frame; the splitter must not refuse the chunk forever ("no sync sample at
        // boundary 31"). The boundary may be up to one frame early, and the segment before it ends at the IDR (no gap, no
        // overlap).
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.TwoLevel, 24000.0 / 1001);
        var starts = Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).ToList();
        var k = starts[1];
        var next = starts.Count > 2 ? starts[2] : plan.Count;
        var inner = Enumerable.Range(k + 1, next - k - 1).First(n => !plan.ChunkStart[n]);
        var frames = PlaybackTestMedia.ProbeFrames(media.Get("h264.mkv"));
        var before = frames.Last(f => f <= plan.Boundaries[inner] + 1e-6);
        var after = frames.First(f => f > before + 1e-6);
        var moved = before + 0.001;                                   // 1 ms after a frame: between two frames
        var bounds = plan.Boundaries.ToArray();
        bounds[inner] = moved;
        var keys = plan.KeyframeAt.ToArray();
        keys[inner] = moved;
        var shifted = plan with { Boundaries = bounds, KeyframeAt = keys };

        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 426, Height = 240, Bitrate = 600_000, Level = "3.1" };
        var dir = media.NewDirectory("late-idr");
        var run = await RunAsync(FfmpegPlaybackArgs.TranscodeChunk(media.Input("h264.mkv"), shifted, k, next - k, rung), dir);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(k, next - k));
        var info = Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(dir, "init.mp4"))).Track;
        var late = PlaybackTestMedia.Samples(Path.Combine(dir, $"{inner}.m4s"), info.Defaults);
        late[0].IsSync.Should().BeTrue();
        ((double)late[0].Pts / info.Timescale - PlaybackTimeline.MediaTimeOffsetSeconds).Should().BeApproximately(after, 0.0006, "the IDR is the first frame after the boundary");
        var previous = PlaybackTestMedia.Samples(Path.Combine(dir, $"{inner - 1}.m4s"), info.Defaults);
        (previous[0].Dts + previous.Sum(x => x.Duration)).Should().Be(late[0].Dts, "the segment before ends exactly at the late IDR");
    }

    [FfmpegFact]
    public async Task The_single_demux_direct_stream_run_matches_separate_runs()
    {
        if (OperatingSystem.IsWindows()) return;
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var input = media.Input("h264.mkv");
        var aac = new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac };
        var k = plan.Count / 2;
        var video = media.NewDirectory("ds-video");
        var audio = media.NewDirectory("ds-audio");
        var fifo = Path.Combine(media.NewDirectory("ds-fifo"), "audio.fifo");
        var run = FfmpegPlaybackArgs.DirectStreamRun(input, plan, k, new VideoCopySpec(), aac, PlaybackBinaries.FileUrl(fifo));
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, new DirectorySegmentSink(video), CancellationToken.None, new DirectorySegmentSink(audio), fifo);
        result.Primary.Issues.Should().BeEmpty(result.StandardError);
        result.Secondary!.Issues.Should().BeEmpty(result.StandardError);
        File.Exists(fifo).Should().BeFalse("the FIFO is removed");

        var copy = media.NewDirectory("ds-copy");
        await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, k, new VideoCopySpec()), copy);
        var separate = media.NewDirectory("ds-aac");
        await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, k, aac), separate);
        var defaults = Defaults(separate);
        for (var n = k; n < plan.Count; n++)
        {
            File.ReadAllBytes(Path.Combine(video, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(copy, $"{n}.m4s")), $"video {n}");
            var x = PlaybackTestMedia.Samples(Path.Combine(audio, $"{n}.m4s"), defaults);
            var y = PlaybackTestMedia.Samples(Path.Combine(separate, $"{n}.m4s"), defaults);
            (x[0].Dts, x.Count).Should().Be((y[0].Dts, y.Count), $"audio {n}");
        }
    }

    [FfmpegFact]
    public async Task The_single_demux_run_of_a_copied_aac_track_writes_the_separate_copy_runs_bytes()
    {
        // A Direct Stream session of an AAC source is one process — its copied track's segments are the
        // separate copy run's, byte for byte (the same input seek, -c:a copy, the same muxer and splitter), from the start and from k.
        if (OperatingSystem.IsWindows()) return;
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var input = media.Input("h264.mkv");
        var copied = new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy };
        foreach (var k in new[] { 0, plan.Count / 2 })
        {
            var video = media.NewDirectory($"dsc-video-{k}");
            var audio = media.NewDirectory($"dsc-audio-{k}");
            var fifo = Path.Combine(media.NewDirectory($"dsc-fifo-{k}"), "audio.fifo");
            var run = FfmpegPlaybackArgs.DirectStreamRun(input, plan, k, new VideoCopySpec(), copied, PlaybackBinaries.FileUrl(fifo));
            var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, new DirectorySegmentSink(video), CancellationToken.None, new DirectorySegmentSink(audio), fifo);
            result.Primary.Issues.Should().BeEmpty(result.StandardError);
            result.Secondary!.Issues.Should().BeEmpty(result.StandardError);

            var copy = media.NewDirectory($"dsc-copy-{k}");
            await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, k, new VideoCopySpec()), copy);
            var separate = media.NewDirectory($"dsc-aac-{k}");
            await RunAsync(FfmpegPlaybackArgs.AudioRun(input, plan, k, copied), separate);
            File.ReadAllBytes(Path.Combine(audio, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(separate, "init.mp4")), $"audio init from {k}");
            for (var n = k; n < plan.Count; n++)
            {
                File.ReadAllBytes(Path.Combine(video, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(copy, $"{n}.m4s")), $"video {n} from {k}");
                File.ReadAllBytes(Path.Combine(audio, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(separate, $"{n}.m4s")), $"audio {n} from {k}");
            }
        }
    }

    [FfmpegFact]
    public async Task A_boundary_without_a_sync_sample_is_reported_and_the_overrunning_segment_is_not_written()
    {
        var (plan, index) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        // Move boundary 2 between keyframes: the copy stream has no sync sample there.
        var wrong = (double[])plan.Boundaries.Clone();
        wrong[2] = (index.Keyframes.First(k => k > plan.Boundaries[1]) + plan.Boundaries[1]) / 2;
        wrong[2] = Math.Round(wrong[2], 3);
        var broken = plan with { Boundaries = wrong, KeyframeAt = wrong.Select((b, n) => n == 0 ? plan.KeyframeAt[0] : b).ToArray() };
        var dir = media.NewDirectory("nosync");
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.VideoCopyRun(media.Input("h264.mkv"), broken, 0, new VideoCopySpec()),
                                                         new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().Contain(i => i.Kind == SplitterIssueKind.MissingSyncSample);
        File.Exists(Path.Combine(dir, "1.m4s")).Should().BeFalse("segment 1 ran past its boundary");
        File.Exists(Path.Combine(dir, "2.m4s")).Should().BeFalse();
        File.Exists(Path.Combine(dir, "0.m4s")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task A_run_that_lands_late_reports_a_start_mismatch_and_never_writes_that_segment()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        // Claim segment 2 starts 0.3 s before the keyframe the run really lands on.
        var starts = plan.KeyframeAt.Select(x => (double?)x).ToArray();
        starts[2] -= 0.3;
        var run = FfmpegPlaybackArgs.VideoCopyRun(media.Input("h264.mkv"), plan, 2, new VideoCopySpec(), end: 4);
        run = run with { Splitter = run.Splitter with { RunStartTimes = starts } };
        var dir = media.NewDirectory("late");
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().ContainSingle(i => i.Kind == SplitterIssueKind.StartMismatch && i.Segment == 2)
              .Which.Message.Should().Contain("run starts at");
        // The mismatched segment (a TS chunk: 17 frames after a 2.5 s hole) is never written; the next segment starts where
        // the plan says and is.
        File.Exists(Path.Combine(dir, "2.m4s")).Should().BeFalse("a segment that does not start on its boundary is never published");
        result.Primary.Segments.Select(s => s.Index).Should().Equal(3);
    }

    [FfmpegFact]
    public async Task An_audio_run_whose_first_frame_misses_its_boundary_never_writes_that_segment()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var starts = plan.Boundaries.Select(b => (double?)b).ToArray();
        starts[2] -= 0.3;
        var spec = new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Copy };
        var run = FfmpegPlaybackArgs.AudioRun(media.Input("h264.mkv"), plan, 2, spec, end: 4);
        run = run with { Splitter = run.Splitter with { RunStartTimes = starts } };
        var dir = media.NewDirectory("late-audio");
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().ContainSingle(i => i.Kind == SplitterIssueKind.StartMismatch && i.Segment == 2);
        File.Exists(Path.Combine(dir, "2.m4s")).Should().BeFalse();
        result.Primary.Segments.Select(s => s.Index).Should().Equal(3);
    }

    [FfmpegFact]
    public async Task Spilling_to_disk_gives_the_same_segments_with_bounded_memory()
    {
        var (plan, _) = await PlanAsync("h264.mkv", SegmentPlanMode.Copy);
        var input = media.Input("h264.mkv");
        var memory = media.NewDirectory("spill-mem");
        var disk = media.NewDirectory("spill-disk");
        await RunAsync(FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec()), memory);
        var run = FfmpegPlaybackArgs.VideoCopyRun(input, plan, 0, new VideoCopySpec());
        run = run with { Splitter = run.Splitter with { MemoryLimitBytes = 1, SpillDirectory = disk } };
        await RunAsync(run, disk);
        for (var n = 0; n < plan.Count; n++)
            File.ReadAllBytes(Path.Combine(disk, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(memory, $"{n}.m4s")));
        Directory.GetFiles(disk, "*.partial", SearchOption.AllDirectories).Should().BeEmpty("spill files are removed");
    }

    [FfmpegFact]
    public async Task Cancelling_a_run_kills_ffmpeg_and_writes_no_partial_segment()
    {
        var (plan, _) = await PlanAsync("hevc-opengop.mkv", SegmentPlanMode.Copy);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 640, Height = 360, Bitrate = 1_000_000, Level = "3.1" };
        var dir = media.NewDirectory("cancel");
        using var cancel = new CancellationTokenSource();
        var sink = new FirstSegmentSink(new DirectorySegmentSink(dir), cancel);
        var act = () => PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(media.Input("hevc-opengop.mkv"), plan, 0, plan.Count, rung), sink, cancel.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFiles(dir, "*.m4s").Should().HaveCount(1, "only the segment written before the cancel");
        Directory.GetFiles(dir, "*.partial").Should().BeEmpty();
    }

    private static IEnumerable<string> Encoders()
    {
        yield return PlaybackEncoders.Libx264;
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxH264)) yield return PlaybackEncoders.VideoToolboxH264;
    }

    /// <summary> Cancels the run after the first segment is stored. </summary>
    private sealed class FirstSegmentSink(ISegmentSink inner, CancellationTokenSource cancel) : ISegmentSink
    {
        public ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken) => inner.WriteInitAsync(init, info, cancellationToken);

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            await inner.WriteSegmentAsync(segment, cancellationToken);
            cancel.Cancel();
        }
    }

    [Fact]
    public async Task An_init_published_by_another_producer_after_the_check_is_never_replaced()
    {
        // The compare-and-swap publish (overwrite: false). Another producer's init appears between this
        // writer's existence check and its rename: it is kept, and this writer compares against it.
        var info = new Fmp4InitInfo("isom", 1000, []);
        var mine = new byte[] { 1, 2, 3, 4, 5 };
        var theirs = new byte[] { 9, 8, 7 };
        var root = EngineTestSupport.TempDirectory("cas");
        try
        {
            var raced = new DirectorySegmentSink(Path.Combine(root, "raced"));
            raced.BeforeInitPublish = () => File.WriteAllBytes(raced.InitPath, theirs);
            (await raced.WriteInitAsync(mine, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Incompatible, "their bytes are not an init this one matches");
            File.ReadAllBytes(raced.InitPath).Should().Equal(theirs, "the published init is never replaced");
            Directory.GetFiles(raced.DirectoryPath).Should().ContainSingle("the temporary file is removed");

            var same = new DirectorySegmentSink(Path.Combine(root, "same"));
            same.BeforeInitPublish = () => File.WriteAllBytes(same.InitPath, mine);
            (await same.WriteInitAsync(mine, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Identical);

            var alone = new DirectorySegmentSink(Path.Combine(root, "alone"));
            (await alone.WriteInitAsync(mine, info, CancellationToken.None)).Should().Be(InitWriteOutcome.Written);
            File.ReadAllBytes(alone.InitPath).Should().Equal(mine);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }
}
