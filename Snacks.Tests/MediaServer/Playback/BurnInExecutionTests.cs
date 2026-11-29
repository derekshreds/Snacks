using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     PGS burn-in with real ffmpeg: the track extracted once on the source clock; chunks
///     run by the local executor with their own re-timed <c>.sup</c>; an event spanning a chunk join renders on both sides of
///     it (the first frame of the later chunk included), events start and end on their exact frames, a chunk starting with
///     nothing on screen still renders an event inside it; and on HDR the subtitle is overlaid after the tone map.
///     VobSub and DVB subtitles burn in like PGS: the track is extracted once per file version as Matroska with its event times;
///     every chunk gets a trimmed copy from the last event that starts at or before its first frame, rebased to that event and
///     put back on the source clock with <c>-itsoffset</c>; the track's last event renders to its end — for both formats,
///     embedded, and for a VobSub <c>.idx</c>/<c>.sub</c> sidecar pair (read without following a link).
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class BurnInExecutionTests(PlaybackTestMedia media)
{
    private const int Width = 640, Height = 360;

    /// <summary> pgs.mkv's box (1280×720 canvas, 427,600 426×66) at 640×360: a white interior clear of the bars and border. </summary>
    private static double BoxMean(byte[] frames, int frame) => ToneMapExecutionTests.Mean(frames, Width, 368, 412, 307, 326, frame * Width * Height);

    private static readonly SegmentPlan Plan = new()
    {
        Mode = SegmentPlanMode.Fixed, Duration = 20, Boundaries = [0, 4, 8, 10.5, 13, 16], KeyframeAt = [0, 4, 8, 10.5, 13, 16],
        ChunkStart = [true, true, true, true, true, true], CopyIndex = [0, 1, 2, 3, 4, 5], FrameRate = 24,
    };

    private static string Encoder => OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder("h264_videotoolbox") ? PlaybackEncoders.VideoToolboxH264 : PlaybackEncoders.Libx264;

    private static VideoTranscodeSpec Rung(BurnInSubtitle? burnIn, ToneMapper mapper = ToneMapper.None) => new()
    {
        Encoder = Encoder, Width = Width, Height = Height, Bitrate = 2_000_000, Level = "3.1", ToneMapper = mapper, BurnIn = burnIn,
    };

    private (VttService Subtitles, LocalChunkExecutor Executor) Executor(string label)
    {
        var metadata = media.NewDirectory(label + "-metadata");
        var subtitles = new VttService(new VttOptions(), () => metadata);
        return (subtitles, new LocalChunkExecutor(new LocalChunkExecutorOptions { WorkDirectory = media.NewDirectory(label + "-scratch") }, new BurnInSubtitleSource(subtitles)));
    }

    /// <summary> Runs chunk [k, k + 1) of <paramref name="spec"/> through the executor; returns every frame as 8-bit grey. </summary>
    private async Task<byte[]> ChunkFramesAsync(LocalChunkExecutor executor, string clip, SegmentPlan plan, VideoTranscodeSpec spec, int k, string label)
    {
        var dir = media.NewDirectory(label);
        var work = new ChunkWork
        {
            Id = ChunkWork.NewId(), Primary = RenditionDescriptor.ForTranscode(media.Input(clip), plan, spec, "ffmpeg-test"), Start = k, End = k + 1,
        };
        var outcome = await executor.ExecuteAsync(work, new DirectorySegmentSink(dir), null, CancellationToken.None);
        outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, outcome.Error + " " + outcome.StandardError);
        var joined = Path.Combine(dir, "joined.mp4");
        File.WriteAllBytes(joined, File.ReadAllBytes(Path.Combine(dir, "init.mp4")).Concat(File.ReadAllBytes(Path.Combine(dir, $"{k}.m4s"))).ToArray());
        return ToneMapExecutionTests.GreyFrames(joined);
    }

    [FfmpegFact]
    public async Task An_image_track_is_extracted_once_with_its_source_times_and_a_track_that_is_not_pgs_fails_for_good()
    {
        var (subtitles, executor) = Executor("extract");
        await using var _ = executor;
        var input = media.Input("pgs.mkv");
        var track = new BurnInSubtitle { Id = "e2", StreamIndex = 2 };
        var path = await subtitles.GetImageTrackAsync(input, track, CancellationToken.None);
        path.Should().Be(subtitles.ImageTrackPath(input, track)).And.EndWith($"{input.Version.FileId}-{input.Version.Size}-{input.Version.Mtime}-e2.sup");
        using (var stream = File.OpenRead(path))
            PgsDisplaySets.Index(stream).Sets.Select(s => s.Pts / 90_000.0).Should().Equal([2, 5, 8, 12, 15, 18], "-copyts keeps the source clock");
        var written = File.GetLastWriteTimeUtc(path);
        (await subtitles.GetImageTrackAsync(input, track, CancellationToken.None)).Should().Be(path);
        File.GetLastWriteTimeUtc(path).Should().Be(written, "extracted once per file version and track");
        subtitles.Running.Should().Be(0);

        // The audio stream is no PGS track: it fails for good, and is remembered (no second ffmpeg run).
        var audio = new BurnInSubtitle { Id = "e1", StreamIndex = 1 };
        var act = () => subtitles.GetImageTrackAsync(input, audio, CancellationToken.None);
        await act.Should().ThrowAsync<SubtitleFailedException>();
        await act.Should().ThrowAsync<SubtitleFailedException>();
        Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.partial").Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task An_event_spanning_a_chunk_join_renders_on_both_sides_and_events_start_and_end_on_their_frames()
    {
        var (_, executor) = Executor("join");
        await using var _ = executor;
        var burn = Rung(new BurnInSubtitle { Id = "e2", StreamIndex = 2 });
        var plain = Rung(null);
        // Events: 2–5, 8–12, 15–18 s. Chunks: [4, 8) inside event 1 (joined at 4) which ends at 5, [8, 10.5) event 2 from its
        // first frame, [10.5, 13) event 2 across the join until 12, [13, 16) nothing at its start, event 3 from 15.
        foreach (var k in new[] { 1, 2, 3, 4 })
        {
            var start = Plan.Boundaries[k];
            var burned = await ChunkFramesAsync(executor, "pgs.mkv", Plan, burn, k, $"join-burn-{k}");
            var reference = await ChunkFramesAsync(executor, "pgs.mkv", Plan, plain, k, $"join-plain-{k}");
            var frames = burned.Length / (Width * Height);
            frames.Should().Be(reference.Length / (Width * Height)).And.Be((int)Math.Round((Plan.Boundaries[k + 1] - start) * 24), "frame-exact chunks");
            for (var i = 0; i < frames; i++)
            {
                var t = start + i / 24.0;
                var shown = t is >= 2 and < 5 || t is >= 8 and < 12 || t is >= 15 and < 18;
                var box = BoxMean(burned, i);
                var under = BoxMean(reference, i);
                if (shown)
                    box.Should().BeGreaterThan(215, $"the event is on screen at {t:0.000} s (chunk {k}, frame {i})");
                else
                    Math.Abs(box - under).Should().BeLessThan(8, $"nothing is on screen at {t:0.000} s (chunk {k}, frame {i})");
            }
        }
    }

    [FfmpegFact]
    public async Task A_sup_sidecar_is_copied_never_through_a_link_and_burns_in_like_an_embedded_track()
    {
        // A copy of pgs.mkv whose image track comes from a .sup next to it (the same events, made by the pgs.mjs port).
        var folder = media.NewDirectory("sidecar");
        var video = Path.Combine(folder, "Sidecar Movie.mkv");
        File.Copy(media.Get("pgs.mkv"), video);
        File.WriteAllBytes(Path.Combine(folder, "Sidecar Movie.eng.sup"), PgsTestFiles.BoxEvents(1280, 720, (427, 600, 426, 66), (2, 5), (8, 12), (15, 18)));
        var info = new FileInfo(Path.Combine(folder, "Sidecar Movie.eng.sup"));
        var input = new PlaybackInput(new SourceVersion(7, new FileInfo(video).Length, new FileInfo(video).LastWriteTimeUtc.Ticks), video);
        var sidecar = new BurnInSubtitle { Id = "xside1", SidecarFile = "Sidecar Movie.eng.sup", SidecarVersion = $"{info.Length}-{info.LastWriteTimeUtc.Ticks}" };
        var (subtitles, executor) = Executor("sidecar");
        await using var _ = executor;
        var path = await subtitles.GetImageTrackAsync(input, sidecar, CancellationToken.None);
        path.Should().EndWith($"-xside1-{sidecar.SidecarVersion}.sup", "the sidecar's own version is in its name and key");
        File.ReadAllBytes(path).Should().Equal(File.ReadAllBytes(info.FullName));

        // Burned in from the sidecar: the event 8–12 s on screen in chunk [8, 10.5).
        var dir = media.NewDirectory("sidecar-chunk");
        var work = new ChunkWork { Id = ChunkWork.NewId(), Primary = RenditionDescriptor.ForTranscode(input, Plan, Rung(sidecar), "ffmpeg-test"), Start = 2, End = 3 };
        (await executor.ExecuteAsync(work, new DirectorySegmentSink(dir), null, CancellationToken.None)).Kind.Should().Be(ChunkOutcomeKind.Completed);
        var joined = Path.Combine(dir, "joined.mp4");
        File.WriteAllBytes(joined, File.ReadAllBytes(Path.Combine(dir, "init.mp4")).Concat(File.ReadAllBytes(Path.Combine(dir, "2.m4s"))).ToArray());
        var frames = ToneMapExecutionTests.GreyFrames(joined);
        BoxMean(frames, 0).Should().BeGreaterThan(215);
        BoxMean(frames, frames.Length / (Width * Height) - 1).Should().BeGreaterThan(215);

        // A sidecar that is a link (it could point outside the library) is refused for good; so is one that is not PGS.
        File.CreateSymbolicLink(Path.Combine(folder, "Sidecar Movie.fre.sup"), info.FullName);
        var linked = () => subtitles.GetImageTrackAsync(input, sidecar with { Id = "xside2", SidecarFile = "Sidecar Movie.fre.sup" }, CancellationToken.None);
        await linked.Should().ThrowAsync<SubtitleFailedException>();
        File.WriteAllText(Path.Combine(folder, "Sidecar Movie.ger.sup"), "not a subtitle");
        var garbage = () => subtitles.GetImageTrackAsync(input, sidecar with { Id = "xside3", SidecarFile = "Sidecar Movie.ger.sup" }, CancellationToken.None);
        (await garbage.Should().ThrowAsync<SubtitleFailedException>()).Which.Message.Should().Contain("not valid PGS");
        var traversal = () => subtitles.GetImageTrackAsync(input, sidecar with { Id = "xside4", SidecarFile = "../Sidecar Movie.eng.sup" }, CancellationToken.None);
        await traversal.Should().ThrowAsync<SubtitleFailedException>();
    }

    [FfmpegFact]
    public async Task On_hdr_the_subtitle_is_overlaid_after_the_tone_map()
    {
        var mappers = new List<ToneMapper>();
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasFilter("scale_vt") && PlaybackTestMedia.HasEncoder("h264_videotoolbox")) mappers.Add(ToneMapper.VideoToolbox);
        if (PlaybackTestMedia.HasFilter("zscale")) mappers.Add(ToneMapper.Zscale);
        mappers.Should().NotBeEmpty();
        var (_, executor) = Executor("hdr-burn");
        await using var _ = executor;
        var plan = new SegmentPlan
        {
            Mode = SegmentPlanMode.Fixed, Duration = 4, Boundaries = [0, 2], KeyframeAt = [0, 2], ChunkStart = [true, true], CopyIndex = [0, 1], FrameRate = 24,
        };
        foreach (var mapper in mappers)
        {
            var frames = await ChunkFramesAsync(executor, "pq-pgs.mkv", plan, Rung(new BurnInSubtitle { Id = "e1", StreamIndex = 1 }, mapper), 0, "hdr-burn-" + ToneMappers.Name(mapper));
            frames.Length.Should().Be(48 * Width * Height);
            for (var i = 0; i < 48; i++)
            {
                var offset = i * Width * Height;
                var box = ToneMapExecutionTests.Mean(frames, Width, 290, 405, 308, 325, offset);
                // The palette's white (Y 235) stays white: overlaid on SDR frames, never tone-mapped (that would dim it).
                if (i >= 24) box.Should().BeGreaterThan(215, $"{mapper}: the event (1–2.5 s) at frame {i}");
                else box.Should().BeLessThan(200, $"{mapper}: no event before 1 s (frame {i})");
                ToneMapExecutionTests.Mean(frames, Width, 360, 620, 60, 280, offset).Should().BeInRange(170, 245, $"{mapper}: the bright patch is tone-mapped");
            }
        }
    }

    private (VttService Subtitles, BurnInSubtitleSource Source, LocalChunkExecutor Executor) ExecutorWithSource(string label)
    {
        var metadata = media.NewDirectory(label + "-metadata");
        var subtitles = new VttService(new VttOptions(), () => metadata);
        var source = new BurnInSubtitleSource(subtitles);
        return (subtitles, source, new LocalChunkExecutor(new LocalChunkExecutorOptions { WorkDirectory = media.NewDirectory(label + "-scratch") }, source));
    }

    /// <summary> Runs chunk [k, k + 1) of <paramref name="spec"/> over <paramref name="input"/>; returns every frame as 8-bit grey. </summary>
    private async Task<byte[]> ChunkFramesOfInputAsync(LocalChunkExecutor executor, PlaybackInput input, VideoTranscodeSpec spec, int k, string label)
    {
        var dir = media.NewDirectory(label);
        var work = new ChunkWork
        {
            Id = ChunkWork.NewId(), Primary = RenditionDescriptor.ForTranscode(input, Plan, spec, "ffmpeg-test"), Start = k, End = k + 1,
        };
        var outcome = await executor.ExecuteAsync(work, new DirectorySegmentSink(dir), null, CancellationToken.None);
        outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, outcome.Error + " " + outcome.StandardError);
        var joined = Path.Combine(dir, "joined.mp4");
        File.WriteAllBytes(joined, File.ReadAllBytes(Path.Combine(dir, "init.mp4")).Concat(File.ReadAllBytes(Path.Combine(dir, $"{k}.m4s"))).ToArray());
        return ToneMapExecutionTests.GreyFrames(joined);
    }

    /// <summary>
    ///     Every chunk of <see cref="Plan"/> but the last, burned with <paramref name="burn"/> vs plain, frame by frame, every frame
    ///     exact (without the chunk file's lead, ffmpeg showed an event at the exact time of a frame on the next frame, and which
    ///     of the two varied by build and run). DVB pages too — an event, or the empty page that clears it, on its own frame. A
    ///     0.5 ms lead rounds away on the Matroska clock, so a page would sit on the frame's exact time and the frame at a DVB
    ///     page's time could go either way (FFmpeg 7.1 also draws a VobSub event there one frame late); with whole-millisecond
    ///     leads (<see cref="BurnInSubtitleSource.MatroskaClock"/>) every frame is exact on 7.1 and 8.1.
    /// </summary>
    private async Task EveryChunkShowsTheEventsOnTheirFramesAsync(LocalChunkExecutor executor, PlaybackInput input, BurnInSubtitle burn, string label)
    {
        // Events: 2–5, 8–12, 15–18 s. Chunks: [0, 4) from nothing to event 1; [4, 8) inside event 1 (joined at 4), which ends at 5;
        // [8, 10.5) event 2 from its first frame; [10.5, 13) event 2 across the join until 12; [13, 16) nothing at its start, event 3
        // (the track's last) from 15.
        var wrong = new List<string>();
        foreach (var k in new[] { 0, 1, 2, 3, 4 })
        {
            var start = Plan.Boundaries[k];
            var burned = await ChunkFramesOfInputAsync(executor, input, Rung(burn), k, $"{label}-burn-{k}");
            var reference = await ChunkFramesOfInputAsync(executor, input, Rung(null), k, $"{label}-plain-{k}");
            var frames = burned.Length / (Width * Height);
            frames.Should().Be(reference.Length / (Width * Height)).And.Be((int)Math.Round((Plan.Boundaries[k + 1] - start) * 24), "frame-exact chunks");
            for (var i = 0; i < frames; i++)
            {
                var t = start + i / 24.0;
                var shown = t is >= 2 and < 5 || t is >= 8 and < 12 || t is >= 15 and < 18;
                var box = BoxMean(burned, i);
                var under = BoxMean(reference, i);
                if (shown ? box <= 200 : Math.Abs(box - under) >= 8)
                    wrong.Add(FormattableString.Invariant($"chunk {k} {t:0.000} s {(shown ? "not drawn" : "drawn")} ({box:0}/{under:0})"));
            }
        }
        wrong.Should().BeEmpty($"every frame of every {label} chunk shows exactly the events on screen then");
    }

    [FfmpegFact]
    public async Task A_vobsub_or_dvb_track_is_extracted_once_as_matroska_with_its_event_times()
    {
        var (subtitles, _, executor) = ExecutorWithSource("extract");
        await using var _ = executor;
        foreach (var (clip, format, events) in new[]
                 {
                     ("vobsub.mkv", BurnInFormat.VobSub, new double[] { 2, 8, 15 }),
                     ("dvbsub.mkv", BurnInFormat.Dvb, new double[] { 2, 5, 8, 12, 15, 18 }),        // DVB clears with an empty page
                 })
        {
            var input = media.Input(clip);
            var track = new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = format };
            var path = await subtitles.GetImageTrackAsync(input, track, CancellationToken.None);
            path.Should().Be(subtitles.ImageTrackPath(input, track)).And.EndWith($"{input.Version.FileId}-{input.Version.Size}-{input.Version.Mtime}-e2.mks");
            File.ReadAllBytes(path).AsSpan(0, 4).ToArray().Should().Equal([0x1A, 0x45, 0xDF, 0xA3], "a Matroska file");
            VttService.ReadEventList(path).Should().Equal(events, "-copyts keeps the source clock");
            var written = File.GetLastWriteTimeUtc(path);
            (await subtitles.GetImageTrackAsync(input, track, CancellationToken.None)).Should().Be(path);
            File.GetLastWriteTimeUtc(path).Should().Be(written, "extracted once per file version and track");
            Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.partial").Should().BeEmpty();
        }
        subtitles.Running.Should().Be(0);

        // The audio stream is no subtitle track: it fails for good.
        var audio = () => subtitles.GetImageTrackAsync(media.Input("vobsub.mkv"), new BurnInSubtitle { Id = "e1", StreamIndex = 1, Format = BurnInFormat.VobSub },
                                                       CancellationToken.None);
        await audio.Should().ThrowAsync<SubtitleFailedException>();
    }

    [FfmpegFact]
    public async Task A_vobsub_track_renders_across_chunk_joins_and_its_events_start_and_end_on_their_frames()
    {
        var (_, source, executor) = ExecutorWithSource("vobsub-join");
        await using var _ = executor;
        await EveryChunkShowsTheEventsOnTheirFramesAsync(executor, media.Input("vobsub.mkv"), new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.VobSub },
                                                         "vobsub");
        source.MatroskaChunks.Should().Be(5, "every burned chunk got its own trimmed copy");
    }

    [FfmpegFact]
    public async Task A_pgs_track_renders_on_every_chunk_including_the_first_with_the_same_frame_rule()
    {
        // The PGS baseline under the same check (BurnInExecutionTests starts at chunk 1): exact on every frame, 2.000 s included.
        var (_, _, executor) = ExecutorWithSource("pgs-join");
        await using var _ = executor;
        await EveryChunkShowsTheEventsOnTheirFramesAsync(executor, media.Input("pgs.mkv"), new BurnInSubtitle { Id = "e2", StreamIndex = 2 }, "pgs");
    }

    [FfmpegFact]
    public async Task A_dvb_track_renders_across_chunk_joins_and_its_events_start_and_end_on_their_frames()
    {
        var (_, _, executor) = ExecutorWithSource("dvb-join");
        await using var _ = executor;
        await EveryChunkShowsTheEventsOnTheirFramesAsync(executor, media.Input("dvbsub.mkv"), new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.Dvb },
                                                         "dvb");
    }

    [FfmpegFact]
    public async Task A_vobsub_sidecar_pair_is_read_never_through_a_link_and_burns_in_like_an_embedded_track()
    {
        var folder = media.NewDirectory("vobsub-sidecar");
        var video = Path.Combine(folder, "Sidecar Movie.mkv");
        File.Copy(media.Get("pgs.mkv"), video);
        media.WriteVobSubSidecar(folder, "Sidecar Movie.eng");
        var input = new PlaybackInput(new SourceVersion(9, new FileInfo(video).Length, new FileInfo(video).LastWriteTimeUtc.Ticks), video);
        var sidecar = new BurnInSubtitle { Id = "xvob1", SidecarFile = "Sidecar Movie.eng.idx", SidecarVersion = "1-2", Format = BurnInFormat.VobSub };
        var (subtitles, _, executor) = ExecutorWithSource("vobsub-sidecar");
        await using var _ = executor;
        var path = await subtitles.GetImageTrackAsync(input, sidecar, CancellationToken.None);
        path.Should().EndWith("-xvob1-1-2.mks", "the sidecar's own version is in its name and key");
        VttService.ReadEventList(path).Should().Equal([2, 8, 15], "the .idx times, on the sidecar's clock");
        await EveryChunkShowsTheEventsOnTheirFramesAsync(executor, input, sidecar, "vobsub-sidecar");

        // A pair whose .idx or .sub is a link (it could point outside the library) is refused for good; so is an .idx without its .sub.
        File.CreateSymbolicLink(Path.Combine(folder, "Linked.eng.idx"), Path.Combine(folder, "Sidecar Movie.eng.idx"));
        File.Copy(Path.Combine(folder, "Sidecar Movie.eng.sub"), Path.Combine(folder, "Linked.eng.sub"));
        var linkedIdx = () => subtitles.GetImageTrackAsync(input, sidecar with { Id = "xvob2", SidecarFile = "Linked.eng.idx" }, CancellationToken.None);
        await linkedIdx.Should().ThrowAsync<SubtitleFailedException>();
        File.Copy(Path.Combine(folder, "Sidecar Movie.eng.idx"), Path.Combine(folder, "Data.eng.idx"));
        File.CreateSymbolicLink(Path.Combine(folder, "Data.eng.sub"), Path.Combine(folder, "Sidecar Movie.eng.sub"));
        var linkedSub = () => subtitles.GetImageTrackAsync(input, sidecar with { Id = "xvob3", SidecarFile = "Data.eng.idx" }, CancellationToken.None);
        await linkedSub.Should().ThrowAsync<SubtitleFailedException>();
        File.Copy(Path.Combine(folder, "Sidecar Movie.eng.idx"), Path.Combine(folder, "Lone.eng.idx"));
        var lone = () => subtitles.GetImageTrackAsync(input, sidecar with { Id = "xvob4", SidecarFile = "Lone.eng.idx" }, CancellationToken.None);
        (await lone.Should().ThrowAsync<SubtitleFailedException>()).Which.Message.Should().Contain(".sub");
        Directory.EnumerateDirectories(Path.GetDirectoryName(path)!).Should().BeEmpty("the private copies are removed");
    }

    // Every copy reaches past the first event after the read end (to + 2 ms on): the overlay's subtitle frame after the chunk's
    // last video frame.
    [Theory]
    [InlineData(9.0, 13.0, 8.0, 15.001)]        // inside event 2: from its start, to past the event at 15
    [InlineData(8.0, 10.5, 5.0, 12.001)]        // an event starting on the chunk's first frame: from the one before (the clear at 5)
    [InlineData(5.5, 8.0, 5.0, 12.001)]         // after a clear (DVB): from the clear; an event on the read end itself is no frame after it
    [InlineData(0.5, 1.5, 0.0, 2.5)]            // before the first event: from up to a second earlier, holding it (never an empty copy)
    [InlineData(0.0, 4.0, 0.0, 5.001)]          // the first chunk: from 0, to past the event at 5
    [InlineData(30.0, 34.0, 18.0, 35.0)]        // past the last event: a second past the read end (the sentinel follows)
    public void A_chunk_copies_from_the_last_event_before_its_first_frame(double from, double to, double start, double end)
    {
        double[] events = [2, 5, 8, 12, 15, 18];
        BurnInSubtitleSource.TrimRange(events, from, to).Should().Be((start, end));
    }

    /// <summary>
    ///     FFmpeg 7.1 drops a subtitle input's end that reaches the filtergraph before its first video frame, and the small copy
    ///     can be read to its end in that window: an overlay waiting for that end would wait forever. So every chunk's copy holds a
    ///     subtitle frame after its last video frame — the track's next event, or, past the track's last event, a sentinel: the
    ///     copy's last event once more at the copy's end.
    /// </summary>
    [Theory]
    [InlineData(13.0, 16.5, false)]             // the event at 18 follows
    [InlineData(16.0, 17.99, false)]            // 18 is past the read end (+2 ms)
    [InlineData(16.0, 17.999, true)]            // an event within 2 ms of the read end is written up to 1.5 ms before it: no frame after it
    [InlineData(30.0, 34.0, true)]              // past the last event
    public void A_chunk_past_the_tracks_last_event_gets_a_sentinel(double from, double to, bool sentinel)
    {
        double[] events = [2, 5, 8, 12, 15, 18];
        BurnInSubtitleSource.NeedsSentinel(events, to).Should().Be(sentinel);
        var (start, end) = BurnInSubtitleSource.TrimRange(events, from, to);
        if (!sentinel) events.Should().Contain(e => e > to + BurnInSubtitleSource.SentinelMargin && e < end, "the copy holds an event after the read end");
        else start.Should().BeLessThan(end);
    }

    /// <summary>
    ///     The subtitle file reaches past the latest frame the chunk's input decodes, not only past its stop — a preroll seek
    ///     reads on by up to its preroll, and the overlay keeps those frames (measured on the deterministic trigger:
    ///     chunk [10.5, 13) read to 16 s; a copy with the event at 15 s still hung).
    /// </summary>
    [Theory]
    [InlineData(0, 4.5)]                        // from the file's start to the stop
    [InlineData(1, 8.5)]                        // the preroll (8 s) cannot land before the start: -ss 0, -t 8.5
    [InlineData(3, 16.0)]                       // -ss 2.5, -t 13.5: 2.5 s past the stop (13.5)
    [InlineData(4, 21.5)]                       // -ss 5, -t 16.5
    public void A_chunks_read_end_is_its_inputs_seek_plus_duration(int k, double readEnd)
    {
        FfmpegPlaybackArgs.ChunkReadEnd(Plan, k, 1).Should().BeApproximately(readEnd, 1e-9);
        var args = FfmpegPlaybackArgs.TranscodeChunk(new PlaybackInput(new SourceVersion(1, 1, 1), "/media/Movie.mkv"), Plan, k, 1, Rung(null)).Arguments.Arguments.ToList();
        var ss = double.Parse(args[args.IndexOf("-ss") + 1], CultureInfo.InvariantCulture);
        var t  = double.Parse(args[args.IndexOf("-t") + 1], CultureInfo.InvariantCulture);
        (ss + t).Should().BeApproximately(readEnd, 1e-6, "the same window the argv reads");
    }

    /// <summary>
    ///     Every chunk file of the joins — VobSub, DVB and PGS, the track's last chunks too — ends with a subtitle frame after the
    ///     latest frame its chunk's input decodes, so no overlay waits for the subtitle input's end.
    /// </summary>
    [FfmpegFact]
    public async Task Every_burn_in_chunk_file_holds_a_subtitle_frame_after_the_last_frame_its_input_decodes()
    {
        var (_, source, executor) = ExecutorWithSource("after-last");
        await using var _ = executor;
        var dir = media.NewDirectory("after-last-files");
        static double[] Packets(string file) => PlaybackTestMedia.Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-show_entries", "packet=pts_time", "-of", "csv=p=0", file)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => double.Parse(l.Trim().TrimEnd(','), CultureInfo.InvariantCulture)).ToArray();
        foreach (var (clip, burn) in new[]
                 {
                     ("vobsub.mkv", new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.VobSub }),
                     ("dvbsub.mkv", new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.Dvb }),
                     ("pgs.mkv", new BurnInSubtitle { Id = "e2", StreamIndex = 2 }),
                 })
        {
            for (var k = 0; k < Plan.Count; k++)
            {
                var from = Plan.Boundaries[k];
                var to = FfmpegPlaybackArgs.ChunkReadEnd(Plan, k, 1);
                var chunk = await source.PrepareChunkAsync(media.Input(clip), burn, from, to, dir, $"{Path.GetFileNameWithoutExtension(clip)}-{k}", CancellationToken.None);
                var last = burn.Matroska ? Packets(chunk.Path).Max() : PgsDisplaySets.Index(new MemoryStream(File.ReadAllBytes(chunk.Path))).Sets.Max(s => s.Pts) / (double)PgsDisplaySets.Clock;
                (last + chunk.OffsetSeconds).Should().BeGreaterThan(to + 0.0015, $"{clip} chunk {k} (decodes to {to} s) has a subtitle frame after its last frame");
            }
        }
    }

    /// <summary> The executor asks for the chunk's subtitle file through the latest frame its input decodes. </summary>
    [Fact]
    public async Task The_executor_prepares_a_burn_in_chunks_subtitles_through_its_inputs_read_end()
    {
        var recorder = new RecordingSubtitles();
        await using var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { WorkDirectory = media.NewDirectory("read-end-scratch") }, recorder);
        var input = media.Input("vobsub.mkv");
        foreach (var k in new[] { 0, 3, 4 })
        {
            var work = new ChunkWork
            {
                Id = ChunkWork.NewId(), Start = k, End = k + 1,
                Primary = RenditionDescriptor.ForTranscode(input, Plan, Rung(new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.VobSub }), "ffmpeg-test"),
            };
            var outcome = await executor.ExecuteAsync(work, new DirectorySegmentSink(media.NewDirectory($"read-end-{k}")), null, CancellationToken.None);
            outcome.Kind.Should().Be(ChunkOutcomeKind.Unavailable, "the recorder stops the chunk there");
            recorder.Asked.Last().Should().Be((Plan.Boundaries[k], FfmpegPlaybackArgs.ChunkReadEnd(Plan, k, 1)));
        }
        recorder.Asked.Select(a => a.To).Should().Equal(4.5, 16.0, 21.5);
    }

    private sealed class RecordingSubtitles : IBurnInSubtitleSource
    {
        public List<(double From, double To)> Asked { get; } = [];

        public Task<BurnInChunk> PrepareChunkAsync(PlaybackInput input, BurnInSubtitle subtitle, double from, double to, string directory, string name,
                                                   CancellationToken cancellationToken)
        {
            Asked.Add((from, to));
            throw new BurnInUnavailableException("recorded");
        }
    }

    [FfmpegFact]
    public async Task A_sentinel_copy_holds_the_chunks_events_then_its_last_event_again_at_the_copys_end()
    {
        var (subtitles, _, executor) = ExecutorWithSource("sentinel");
        await using var _ = executor;
        var input = media.Input("vobsub.mkv");
        var track = await subtitles.GetImageTrackAsync(input, new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.VobSub }, CancellationToken.None);
        VttService.ReadEventList(track).Should().Equal(2, 8, 15);
        var dir = media.NewDirectory("sentinel-copies");
        // The VobSub join's last chunk [13, 16): from the event at 8 to a second past the read end (16.5); no event follows 15.
        var (from, to) = BurnInSubtitleSource.TrimRange([2, 8, 15], 13, 16.5);
        BurnInSubtitleSource.NeedsSentinel([2, 8, 15], 16.5).Should().BeTrue();
        var plain = Path.Combine(dir, ".plain.mks.partial");
        var guarded = Path.Combine(dir, ".guarded.mks.partial");
        await subtitles.TrimImageTrackAsync(track, from, to, plain, CancellationToken.None);
        await subtitles.TrimImageTrackAsync(track, from, to, guarded, CancellationToken.None, sentinel: 15);
        static double[] Packets(string file) => PlaybackTestMedia.Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-show_entries", "packet=pts_time", "-of", "csv=p=0", file)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => Math.Round(double.Parse(l.Trim().TrimEnd(','), CultureInfo.InvariantCulture), 3)).ToArray();
        Packets(plain).Should().Equal(0, 7);
        Packets(guarded).Should().Equal([0, 7, to - from], "the copy's events, then the last one at the copy's end (after every frame)");
        Directory.EnumerateFiles(dir).Select(Path.GetFileName).Should().BeEquivalentTo([".plain.mks.partial", ".guarded.mks.partial"], "the cut, the sentinel and the list are removed");
    }

    /// <summary>
    ///     A VobSub or DVB chunk file and its <c>-itsoffset</c> sit on whole milliseconds (Matroska's time base, into which ffmpeg
    ///     rounds the offset too), and every event the copy holds lands 0.5–1.5 ms before its own time on the source clock — so it
    ///     shows on the frame at its time. A 0.5 ms lead (offset 1.9995 s for the event at 8 s in chunk [8, 10.5)) is applied as
    ///     2.000 s: the event would sit on the frame's exact time, which FFmpeg 7.1 draws one frame late.
    /// </summary>
    [Theory]
    [InlineData(8.0, 10.5, 0.0)]                // the event at 8 s on chunk 2's first frame (from the one before: 5 s)
    [InlineData(8.0, 10.5, 0.021)]              // a sidecar of a source that starts 21 ms in (the AAC priming)
    [InlineData(9.0, 13.0, 0.0213)]             // a start that is no whole millisecond
    [InlineData(0.0, 4.0, 0.0)]                 // the first chunk of an embedded track: the copy starts 1 ms in
    [InlineData(0.5, 1.5, 0.0)]                 // before the first event: the copy starts 1 ms in
    [InlineData(1.541667, 3.5, 0.0)]            // before the first event, a second before a start on no whole millisecond
    [InlineData(4.041667, 8.083333, 0.0)]       // a frame boundary that is no whole millisecond
    [InlineData(30.0, 34.0, 0.0)]               // past the last event
    public void A_vobsub_or_dvb_chunk_file_puts_every_event_a_whole_millisecond_before_its_frame(double from, double to, double shift)
    {
        double[] events = [2, 5, 8, 12, 15, 18];
        static bool WholeMs(double seconds) => Math.Abs(seconds * 1000 - Math.Round(seconds * 1000)) < 1e-6;
        var (start, end, offset) = BurnInSubtitleSource.MatroskaClock(events, from - shift, to - shift, shift);
        WholeMs(start).Should().BeTrue($"the copy starts on a whole millisecond (got {start:R})");
        WholeMs(offset).Should().BeTrue($"the offset is a whole millisecond (got {offset:R})");
        offset.Should().BeGreaterThanOrEqualTo(0);
        var copied = events.Where(e => e >= start - 1e-9 && e < end).ToArray();
        copied.Should().NotBeEmpty("a copy always holds an event");
        foreach (var e in copied)
        {
            var landed = e - start + offset;                                  // the packet's time in the chunk, on the source clock
            WholeMs(landed).Should().BeTrue($"the event at {e} lands on a whole millisecond (got {landed:R})");
            var lead = (e + shift - landed) * 1000;
            lead.Should().BeInRange(0.5 - 1e-6, 1.5 + 1e-6, $"the event at {e} lands just before its frame (lead {lead:R} ms)");
        }
    }

    [Fact]
    public void An_event_in_the_first_millisecond_of_an_embedded_track_is_the_one_left_unshifted()
    {
        double[] events = [0, 8];
        var (start, _, offset) = BurnInSubtitleSource.MatroskaClock(events, 0, 4, 0);
        (start, offset).Should().Be((0.0, 0.0), "the offset never goes below 0, and the copy keeps the event at 0");
    }

    [Fact]
    public void A_vobsub_or_dvb_chunk_reads_its_trimmed_matroska_and_stretches_the_canvas_while_pgs_keeps_its_graph()
    {
        var plan = new SegmentPlan
        {
            Mode = SegmentPlanMode.Fixed, Duration = 20, Boundaries = [0, 4, 8], KeyframeAt = [0, 4, 8], ChunkStart = [true, true, true], CopyIndex = [0, 1, 2],
            FrameRate = 24,
        };
        var input = new PlaybackInput(new SourceVersion(1, 1, 1), "/media/Movie.mkv");
        var pgs = Rung(new BurnInSubtitle { Id = "e2", StreamIndex = 2 });
        var vobsub = Rung(new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = BurnInFormat.VobSub });

        var pgsArgs = FfmpegPlaybackArgs.TranscodeChunk(input, plan, 1, 1, pgs, burnIn: new BurnInChunk("/tmp/c.sup", 3)).Arguments.Arguments.ToList();
        pgsArgs[pgsArgs.IndexOf("-i", pgsArgs.IndexOf("-itsoffset")) - 1].Should().Be("sup");
        FfmpegPlaybackArgs.BurnInGraph(pgs).Should().Contain("[1:s]scale=640:360:force_original_aspect_ratio=decrease[s]", "the PGS graph is unchanged");

        var vobArgs = FfmpegPlaybackArgs.TranscodeChunk(input, plan, 1, 1, vobsub, burnIn: new BurnInChunk("/tmp/c.mks", 2)).Arguments.Arguments.ToList();
        var offset = vobArgs.IndexOf("-itsoffset");
        vobArgs[offset + 1].Should().Be("2.000000", "time 0 of the copy is the event it starts from");
        vobArgs[offset + 2].Should().Be("-f");
        vobArgs[offset + 3].Should().Be("matroska");
        FfmpegPlaybackArgs.BurnInGraph(vobsub).Should().Contain("[1:s]scale=640:360[s]", "a disc or broadcast canvas covers the frame: stretched");
        vobsub.Canonical.Should().NotBe(pgs.Canonical, "another graph, another key");
    }

    private static readonly BurnInSubtitle Embedded = new() { Id = "e2", StreamIndex = 2 };

    /// <summary> A metadata root resolver that always answers the same directory. </summary>
    private static Func<string> Fixed(string directory) => () => directory;

    /******************************************************************
     *  Sidecar clock
     ******************************************************************/

    [FfmpegFact]
    public async Task A_sup_sidecar_is_read_on_the_zero_based_clock_its_srt_siblings_use()
    {
        // An MKV whose clock starts at 10 s with a .sup and an .srt carrying the same cues: the SRT read as sidecar time + start_time
        // would show them 10 s late, the burned PGS read as source PTS 10 s early — the first cue never shown.
        var folder = media.NewDirectory("sup-sidecar");
        var video = Path.Combine(folder, "Late Clock.mkv");
        File.Copy(media.Get("pgs.mkv"), video);
        File.WriteAllBytes(Path.Combine(folder, "Late Clock.eng.sup"), PgsTestFiles.BoxEvents(1280, 720, (427, 600, 426, 66), (5, 8), (15, 18)));
        var info = new FileInfo(Path.Combine(folder, "Late Clock.eng.sup"));
        var input = new PlaybackInput(new SourceVersion(9, new FileInfo(video).Length, new FileInfo(video).LastWriteTimeUtc.Ticks), video);
        var subtitles = new VttService(new VttOptions(), Fixed(media.NewDirectory("sup-sidecar-metadata")));
        var file = new LibraryFile { Id = 9, Path = video, StartTimeSeconds = 10 };
        var sidecar = new BurnInSubtitle
        {
            Id = "xlate", SidecarFile = "Late Clock.eng.sup", SidecarVersion = $"{info.Length}-{info.LastWriteTimeUtc.Ticks}",
            SidecarShiftSeconds = subtitles.SidecarShiftSeconds(file), SourceStartSeconds = 10,
        };
        sidecar.SidecarShiftSeconds.Should().Be(10, "the text sidecars' rule: the container start");
        sidecar.Canonical.Should().Contain("@s10000000", "the shift changes the burned bytes: it is in the key");
        var source = new BurnInSubtitleSource(subtitles);

        // Source 14–20 s = sidecar 4–10 s: the 5–8 s cue shows at source 15–18 s, the 15–18 s cue at 25–28 s.
        foreach (var (from, to, first) in new[] { (14.0, 20.0, 15.0), (24.0, 30.0, 25.0) })
        {
            var chunk = await source.PrepareChunkAsync(input, sidecar, from, to, media.NewDirectory("sup-sidecar-scratch"), "sup-sidecar" + from, CancellationToken.None);
            chunk.OffsetSeconds.Should().Be(BurnInSubtitleSource.OffsetFor(from), "the -itsoffset stays source time");
            await using var stream = File.OpenRead(chunk.Path);
            var shown = PgsDisplaySets.Index(stream).Sets.Where(s => s.Objects > 0).Select(s => s.Pts / (double)PgsDisplaySets.Clock + chunk.OffsetSeconds).ToList();
            shown.Should().NotBeEmpty();
            shown[0].Should().BeApproximately(first - PgsDisplaySets.DisplayLead / (double)PgsDisplaySets.Clock, 0.002, $"the cue shows at source {first} s, where its .srt sibling shows");
        }
        // An embedded track keeps source PTS: no shift.
        TrackClock.Of(Embedded with { SidecarShiftSeconds = 10 }, 14, 20, 13).From.Should().Be(14);
    }

    [FfmpegFact]
    public async Task A_rebuilt_leading_set_renders_the_same_screen_as_the_whole_epoch()
    {
        // The rebuilt state (merged palette, both objects, the second in two fragments) is what ffmpeg's pgssubdec shows after
        // replaying the epoch: the chunk's first frame equals the frame of the whole track burned from the start.
        var sup = PgsTestFiles.UpdatedEpoch(1280, 720, 2, 12);
        var dir = media.NewDirectory("rebuilt");
        var whole = Path.Combine(dir, "whole.sup");
        await File.WriteAllBytesAsync(whole, sup);
        var index = PgsDisplaySets.Index(new MemoryStream(sup));
        var chunk = Path.Combine(dir, "chunk.sup");
        await using (var output = File.Create(chunk))
            PgsDisplaySets.WriteChunk(new MemoryStream(sup), index, 6, 8, 4, output).Should().Be(2, "the rebuilt state and the clear at 12 s");
        byte[] Frame(string supPath, double offset, double at)
        {
            var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x606060:s=1280x720:r=24:d=14",
                                      "-itsoffset", offset.ToString(CultureInfo.InvariantCulture), "-f", "sup", "-i", supPath,
                                      "-filter_complex", "[1:s]scale=1280:720:force_original_aspect_ratio=decrease[s];[0:v][s]overlay=eof_action=pass,trim=start=" + at.ToString(CultureInfo.InvariantCulture) + ",format=gray",
                                      "-frames:v", "1", "-f", "rawvideo", "pipe:1" })
                start.ArgumentList.Add(a);
            using var process = Process.Start(start)!;
            using var buffer = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(buffer);
            process.WaitForExit();
            return buffer.ToArray();
        }
        var replayed = Frame(whole, 0, 6.5);
        var rebuilt = Frame(chunk, 4, 6.5);
        replayed.Length.Should().Be(1280 * 720);
        rebuilt.Should().Equal(replayed, "the same pixels as replaying the epoch");
        var background = replayed[0];
        replayed.Take(200 * 1280).Count(b => b != background).Should().BeGreaterThan(1000, "the second object (top) is on screen");
        replayed.Skip(560 * 1280).Count(b => b != background).Should().BeGreaterThan(1000, "the first object (bottom) is on screen");
    }

    /******************************************************************
     *  m7 — no scratch file left when writing fails
     ******************************************************************/

    [FfmpegFact]
    public async Task A_burn_in_chunk_file_whose_write_fails_is_removed()
    {
        // The per-chunk .sup.partial is created before WriteChunk, which can throw (a full disk, a track changing under the
        // read); deleting only a returned path would leave one in tmp/ at every failing retry.
        var folder = media.NewDirectory("failed-write");
        var video = Path.Combine(folder, "Failing.mkv");
        File.Copy(media.Get("pgs.mkv"), video);
        File.WriteAllBytes(Path.Combine(folder, "Failing.eng.sup"), PgsTestFiles.BoxEvents(1280, 720, (427, 600, 426, 66), (2, 5), (8, 12)));
        var info = new FileInfo(Path.Combine(folder, "Failing.eng.sup"));
        var input = new PlaybackInput(new SourceVersion(10, new FileInfo(video).Length, new FileInfo(video).LastWriteTimeUtc.Ticks), video);
        var subtitles = new VttService(new VttOptions(), Fixed(media.NewDirectory("failed-write-metadata")));
        var sidecar = new BurnInSubtitle { Id = "xfail", SidecarFile = "Failing.eng.sup", SidecarVersion = $"{info.Length}-{info.LastWriteTimeUtc.Ticks}" };
        var source = new BurnInSubtitleSource(subtitles);
        var scratch = media.NewDirectory("failed-write-scratch");
        await source.PrepareChunkAsync(input, sidecar, 9, 13, scratch, "ok", CancellationToken.None);            // indexes and caches the track
        var track = subtitles.ImageTrackPath(input, sidecar);
        var written = File.GetLastWriteTimeUtc(track);
        await File.WriteAllBytesAsync(track, new byte[new FileInfo(track).Length]);                          // same length, garbage bytes
        File.SetLastWriteTimeUtc(track, written);                                                             // the cached index still matches
        var act = () => source.PrepareChunkAsync(input, sidecar, 9, 13, scratch, "fails", CancellationToken.None);
        await act.Should().ThrowAsync<PgsFormatException>();
        File.Exists(Path.Combine(scratch, ".fails.sup" + DirectorySegmentSink.PartialSuffix)).Should().BeFalse("the failed chunk file is removed");
    }
}
