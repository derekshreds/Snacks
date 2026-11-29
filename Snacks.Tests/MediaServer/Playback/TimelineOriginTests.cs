using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Sources whose clock does not start near 0: MPEG-TS DVR
///     recordings starting 10 minutes and 8.3 hours in play from playback time 0 (<c>t = PTS − origin</c>), segment 0 is
///     produced on the fixed plan and on an indexed copy plan, the anchor never overflows, transcoded audio is not padded
///     with hours of silence, and a Matroska file's timeline ends where its media does.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class TimelineOriginTests(PlaybackTestMedia media)
{
    private static readonly string Ffmpeg = PlaybackBinaries.FfmpegPath;

    private static async Task<PlaybackSource> SourceAsync(string path)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var file = new LibraryFile { Path = path };
        probe.Facts!.ApplyTo(file);
        return PlaybackSource.From(file);
    }

    [FfmpegTheory]
    [InlineData("late-600.ts", 600)]
    [InlineData("late-30000.ts", 30_000)]
    public async Task A_late_ts_recording_plays_from_zero_on_the_fixed_plan(string name, double offset)
    {
        var source = await SourceAsync(media.Get(name));
        source.StartTimeSeconds.Should().BeGreaterThan(offset);
        var origin = source.TimelineOrigin;
        origin.Should().BeInRange(source.StartTimeSeconds!.Value - 0.0214, source.StartTimeSeconds.Value);

        // No index yet: the fixed plan, on the file's own timeline (24 s long, not offset + 24 s).
        var plan = SegmentPlanner.Plan(null, source.TimelineEnd, SegmentPlanMode.TwoLevel, source.FrameRate, source.StartTimeSeconds, origin: origin);
        plan.Mode.Should().Be(SegmentPlanMode.Fixed);
        plan.Duration.Should().BeInRange(23, 25.5);
        plan.Boundaries[1].Should().BeInRange(3.9, 4.2, "segment 0 starts at the first frame, a few ms after t = 0");

        // Segment 0 is produced (its first boundaries are not empty, and past 23 860 s the anchor does not overflow).
        var dir = media.NewDirectory("late-video");
        var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var run = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(Input(name), plan, 0, 2, spec), new DirectorySegmentSink(dir), CancellationToken.None);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(0, 1);
        run.Primary.Segments[0].BaseMediaDecodeTime.Should().Be((long)(PlaybackTimeline.MediaTimeOffsetSeconds * PlaybackTimeline.VideoTimescale), "anchored at t = 0");
        run.Primary.Segments[0].FirstPts.Should().BeInRange(0, 0.05, "the first frame is at the file's start");
        run.Primary.Segments[1].FirstPts.Should().BeApproximately(plan.Boundaries[1], 0.05);

        // A later chunk seeks on the source clock (t + origin) and lands on its boundary.
        var later = media.NewDirectory("late-video-k");
        var k = plan.Count / 2;
        var mid = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(Input(name), plan, k, 1, spec), new DirectorySegmentSink(later), CancellationToken.None);
        mid.Primary.Issues.Should().BeEmpty(mid.StandardError);
        mid.Primary.Segments.Single().FirstPts.Should().BeApproximately(plan.Boundaries[k], 0.11);

        // AC-3 → AAC from the start: about one segment of audio, not offset seconds of silence (~1 GB at 54 000 s).
        var audioDir = media.NewDirectory("late-audio");
        var audio = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.AudioRun(Input(name), plan, 0, new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Aac }, end: 2),
                                                        new DirectorySegmentSink(audioDir), CancellationToken.None);
        audio.Primary.Issues.Should().BeEmpty(audio.StandardError);
        audio.Primary.Segments.Select(s => s.Index).Should().Equal(0, 1);
        audio.Primary.Segments[0].Duration.Should().BeLessThan(5);
        new FileInfo(Path.Combine(audioDir, "0.m4s")).Length.Should().BeLessThan(200_000);
    }

    [FfmpegFact]
    public async Task An_indexed_late_ts_recording_direct_streams_without_overflowing_the_anchor()
    {
        const string name = "late-30000.ts";
        var source = await SourceAsync(media.Get(name));
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(media.Get(name)) };
        index.Keyframes[0].Should().BeGreaterThan(30_000);
        var plan = SegmentPlanner.Plan(index, source.TimelineEnd, SegmentPlanMode.Copy, source.FrameRate, source.StartTimeSeconds, origin: source.TimelineOrigin);
        plan.KeyframeAt[0].Should().BeInRange(0, 0.05);

        var full = media.NewDirectory("late-copy");
        var run = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.VideoCopyRun(Input(name), plan, 0, new VideoCopySpec()), new DirectorySegmentSink(full), CancellationToken.None);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        run.Primary.Segments.Select(s => s.Index).Should().Equal(Enumerable.Range(0, plan.Count));
        run.Primary.Segments[0].BaseMediaDecodeTime.Should().Be((long)(PlaybackTimeline.MediaTimeOffsetSeconds * PlaybackTimeline.VideoTimescale));
        for (var n = 1; n < plan.Count; n++)
            run.Primary.Segments[n].FirstPts.Should().BeApproximately(plan.Boundaries[n], 0.002, $"segment {n} starts on its keyframe in t");

        // A restart at k is byte-identical (the source-clock seek lands one segment early, as for any file).
        var k = plan.Count - 2;
        var restart = media.NewDirectory("late-copy-k");
        var rk = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.VideoCopyRun(Input(name), plan, k, new VideoCopySpec()), new DirectorySegmentSink(restart), CancellationToken.None);
        rk.Primary.Issues.Should().BeEmpty(rk.StandardError);
        for (var n = k; n < plan.Count; n++)
            File.ReadAllBytes(Path.Combine(restart, $"{n}.m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(full, $"{n}.m4s")));
    }

    [FfmpegFact]
    public async Task A_matroska_file_starting_late_ends_where_its_media_ends()
    {
        // Matroska's Segment Duration is the end timestamp; the start time is not added to it again.
        var path = media.Get("late-2500.mkv");
        var source = await SourceAsync(path);
        source.StartTimeSeconds.Should().BeApproximately(2.5, 0.05);
        source.TimelineOrigin.Should().Be(0, "a Matroska file starting within 10 s keeps t = source PTS");
        var frames = PlaybackTestMedia.ProbeFrames(path);
        source.TimelineEnd.Should().BeApproximately(frames[^1] + 1001.0 / 24000, 0.06, "the timeline ends with the last frame, not 2.5 s later");
    }

    [FfmpegFact]
    public async Task An_accurate_chunk_on_a_file_starting_late_lands_on_its_boundary()
    {
        // ffmpeg's accurate seek trims at ss + the container start under -copyts: on this 1.4 s-start MP4 a fixed-plan
        // chunk began 1.4 s after its boundary (and was refused). The keyframe seek + trim filter lands exactly.
        var source = await SourceAsync(media.Get("h264-offset.mp4"));
        var plan = SegmentPlanner.Plan(null, source.TimelineEnd, SegmentPlanMode.Fixed, 30, source.StartTimeSeconds, origin: source.TimelineOrigin);
        plan.Origin.Should().Be(0);
        var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
        var dir = media.NewDirectory("accurate-late");
        var run = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(Input("h264-offset.mp4"), plan, 1, 1, spec), new DirectorySegmentSink(dir), CancellationToken.None);
        run.Primary.Issues.Should().BeEmpty(run.StandardError);
        run.Primary.Segments.Single().FirstPts.Should().BeApproximately(plan.Boundaries[1], 1 / 30.0 + 0.001);
    }

    [FfmpegFact]
    public async Task A_long_gop_ts_recording_transcodes_every_chunk_from_its_own_boundary()
    {
        // ffmpeg seeks MPEG-TS by timestamp search, and "-noaccurate_seek -ss keyframe + 0.135" lands just past the keyframe,
        // so decoding would begin at the NEXT keyframe — every chunk after the first 2.5–4 s late (StartMismatch, the late
        // segment published with a hole). Chunks seek a margin before the previous plan keyframe and trim to the boundary.
        const string name = "longgop-600.ts";
        var source = await SourceAsync(media.Get(name));
        PlaybackTimeline.SeeksBySearch(source.Container).Should().BeTrue("MPEG-TS is seeked by timestamp search");
        PlaybackTimeline.SeeksBySearch("matroska").Should().BeFalse();
        PlaybackTimeline.SeeksBySearch("mp4").Should().BeFalse();
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(media.Get(name)) };
        var plan = SegmentPlanner.Plan(index, source.TimelineEnd, SegmentPlanMode.TwoLevel, source.FrameRate, source.StartTimeSeconds,
                                       origin: source.TimelineOrigin, seekBySearch: true);
        plan.SeekBySearch.Should().BeTrue();
        plan.Hash.Should().NotBe((plan with { SeekBySearch = false }).Hash, "chunks made with the old seek must never be served again");
        var starts = Enumerable.Range(1, plan.Count - 1).Where(n => plan.ChunkStart[n]).ToList();
        starts.Should().HaveCountGreaterThan(5);
        starts.Should().OnlyContain(n => plan.NeedsAccurateSeek(n));

        foreach (var encoder in TranscodeEncoders())
        {
            var spec = new VideoTranscodeSpec { Encoder = encoder, Width = 320, Height = 180, Bitrate = 400_000, Level = "3.0" };
            byte[]? firstInit = null;
            foreach (var k in starts.Prepend(0))
            {
                var end = k + 1;
                while (end < plan.Count && !plan.ChunkStart[end]) end++;
                var dir = media.NewDirectory($"ts-{encoder}-{k}");
                var run = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(Input(name), plan, k, end - k, spec), new DirectorySegmentSink(dir), CancellationToken.None);
                run.Primary.Issues.Should().BeEmpty($"{encoder} chunk {k}: {run.StandardError}");
                run.Primary.Segments.Select(x => x.Index).Should().Equal(Enumerable.Range(k, end - k), $"{encoder} chunk {k} writes all its segments");
                if (k > 0) run.Primary.Segments[0].FirstPts.Should().BeApproximately(plan.Boundaries[k], 0.05, $"{encoder} chunk {k} starts on its boundary, not a GOP late");
                var init = File.ReadAllBytes(Path.Combine(dir, "init.mp4"));
                firstInit ??= init;
                Fmp4InitParser.Parse(init).IsCompatibleWith(Fmp4InitParser.Parse(firstInit)).Should().BeTrue($"{encoder} chunk {k}'s init matches the first chunk's");
            }
        }

        // Transcoded audio restarted at a chunk start begins at its boundary too (it seeks early and trims to the grid).
        var k2 = starts[2];
        var audioDir = media.NewDirectory("ts-audio-k");
        var audio = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.AudioRun(Input(name), plan, k2, new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Aac }, end: k2 + 2),
                                                        new DirectorySegmentSink(audioDir), CancellationToken.None);
        audio.Primary.Issues.Should().BeEmpty(audio.StandardError);
        audio.Primary.Segments[0].FirstPts.Should().BeApproximately(plan.Boundaries[k2], 0.03);
    }

    private static IEnumerable<string> TranscodeEncoders()
    {
        yield return PlaybackEncoders.Libx264;
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxH264)) yield return PlaybackEncoders.VideoToolboxH264;
    }

    private PlaybackInput Input(string name) => media.Input(name);
}
