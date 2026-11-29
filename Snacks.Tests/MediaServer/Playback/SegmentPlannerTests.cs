using System.Text.RegularExpressions;
using FluentAssertions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Segment plans and their hashes. The golden cases are reference plans computed independently for a 3-minute
///     irregular-GOP title (keyframes from its packet scan) and an open-GOP title: the planner reproduces them exactly.
/// </summary>
public sealed class SegmentPlannerTests
{
    // The packet scan of the 3-minute irregular-GOP title, and its reference copy and two-level plans.
    private static readonly double[] IrregularGopKeyframes =
    [
        0.021, 5.109, 7.946, 12.617, 20.625, 26.256, 30.843, 37.058, 37.976, 45.441, 48.069, 58.496, 60.415, 62.584, 64.627, 72.677, 83.104,
        85.231, 95.658, 96.534, 100.079, 102.165, 107.086, 109.714, 116.387, 122.518, 131.819, 135.99, 140.328, 142.455, 149.754, 160.181,
        163.935, 174.362, 175.071,
    ];

    private static readonly double[] IrregularGopCopyPlan =
    [
        0, 5.109, 12.617, 20.625, 26.256, 30.843, 37.058, 45.441, 48.069, 58.496, 62.584, 72.677, 83.104, 85.231, 95.658, 100.079, 107.086,
        116.387, 122.518, 131.819, 135.99, 140.328, 149.754, 160.181, 163.935, 174.362,
    ];

    private static readonly double[] IrregularGopTwoLevelPlan =
    [
        0, 2.565, 5.109, 8.863, 12.617, 15.286, 17.956, 20.625, 23.461, 26.256, 28.55, 30.843, 33.93, 37.058, 39.852, 42.647, 45.441, 48.069,
        51.531, 55.034, 58.496, 60.54, 62.584, 65.962, 69.299, 72.677, 76.139, 79.642, 83.104, 85.231, 88.693, 92.196, 95.658, 97.869, 100.079,
        103.583, 107.086, 110.173, 113.301, 116.387, 119.432, 122.518, 125.605, 128.733, 131.819, 133.905, 135.99, 138.159, 140.328, 143.456,
        146.626, 149.754, 153.216, 156.719, 160.181, 163.935, 167.397, 170.9, 174.362, 177.24,
    ];

    private static KeyframeIndex Index(double[] keyframes, double[]? leads = null, bool? openGop = null)
        => new() { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes, Leads = leads, OpenGop = openGop ?? (leads?.Any(l => l > 0)) };

    [Fact]
    public void The_copy_plan_of_an_irregular_gop_title_matches_its_golden_plan()
    {
        var plan = SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.Copy);
        plan.Mode.Should().Be(SegmentPlanMode.Copy);
        plan.Boundaries.Should().Equal(IrregularGopCopyPlan);
        plan.KeyframeAt[0].Should().Be(0.021, "boundaries[0] = 0 while the first keyframe is at 0.021");
        plan.KeyframeAt.Skip(1).Should().Equal(IrregularGopCopyPlan.Skip(1));
        plan.ChunkStart.Should().OnlyContain(c => c);
        plan.TargetDuration.Should().Be(11, "keyint 250 forces a 10.43 s segment");
        plan.DurationOf(plan.Count - 1).Should().BeApproximately(180.117 - 174.362, 1e-9);
    }

    [Fact]
    public void The_two_level_plan_of_an_irregular_gop_title_matches_its_golden_sub_plan()
    {
        var plan = SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.TwoLevel, frameRate: 24000.0 / 1001);
        plan.Mode.Should().Be(SegmentPlanMode.TwoLevel);
        plan.Boundaries.Should().Equal(IrregularGopTwoLevelPlan);
        Enumerable.Range(0, plan.Count).Max(plan.DurationOf).Should().BeLessThanOrEqualTo(3.76, "pieces are ≤ ~4 s (frame-snapped)");
        // Chunks may only start at copy boundaries (clean source keyframes), which stay a subset of the sub-boundaries.
        var starts = Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).Select(n => plan.Boundaries[n]).ToList();
        starts.Should().Equal(IrregularGopCopyPlan);
        Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).Select(n => plan.KeyframeAt[n]).Should().Equal(IrregularGopChunkKeyframes());
        plan.CopyIndex.Should().BeInAscendingOrder();
    }

    private static double[] IrregularGopChunkKeyframes() => [0.021, .. IrregularGopCopyPlan.Skip(1)];

    [Fact]
    public void Regular_keyframes_give_five_second_segments_and_no_short_tail()
    {
        var keyframes = Enumerable.Range(0, 61).Select(i => (double)i).ToArray();      // one keyframe per second, 60.5 s
        var plan = SegmentPlanner.Plan(Index(keyframes), 60.5, SegmentPlanMode.Copy);
        plan.Boundaries.Should().Equal(0, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55);
        plan.DurationOf(plan.Count - 1).Should().BeApproximately(5.5, 1e-9, "a 0.5 s tail is merged into the last segment");
    }

    [Fact]
    public void Long_gops_force_long_segments_and_the_ratio_rule_prefers_the_closer_candidate()
    {
        // Keyframes every 10 s: no keyframe in [4, 6] → the first one after 6 s.
        SegmentPlanner.Plan(Index([0, 10, 20, 30]), 40, SegmentPlanMode.Copy).Boundaries.Should().Equal(0, 10, 20, 30);
        // From 0: nothing in [4, 6]; 2.6 s (ratio 1.92) beats 13 s (ratio 2.6).
        SegmentPlanner.Plan(Index([0, 2.6, 13, 20]), 25, SegmentPlanMode.Copy).Boundaries.Should().Equal(0, 2.6, 13, 20);
        // 1.0 s is below the 1.5 s floor and is never chosen.
        SegmentPlanner.Plan(Index([0, 1.0, 9, 14]), 20, SegmentPlanMode.Copy).Boundaries.Should().Equal(0, 9, 14);
    }

    [Fact]
    public void A_keyframe_followed_by_another_within_the_seek_margin_is_a_boundary_whose_chunks_seek_accurately()
    {
        // 5.0 is followed by 5.1: a no-preroll seek to 5.0 + 0.135 could land on 5.1, so a transcode chunk starting at 5.0
        // seeks accurately to it instead (dropping 5.0 as a candidate would collapse all-intra streams).
        var plan = SegmentPlanner.Plan(Index([0, 5.0, 5.1, 10, 15]), 20, SegmentPlanMode.Copy);
        plan.Boundaries.Should().Equal(0, 5.0, 10, 15);
        plan.CloseKeyframe.Should().Equal(false, true, false, false);
        plan.NeedsAccurateSeek(1).Should().BeTrue();
        plan.NeedsAccurateSeek(2).Should().BeFalse();
    }

    [Fact]
    public void An_all_intra_stream_gets_five_second_segments_and_chunks_that_start_at_every_one()
    {
        // One hour at 29.97 fps, every frame a keyframe (DV, MJPEG, ProRes, H.264 -g 1): never ONE segment.
        var keyframes = Enumerable.Range(0, 107_892).Select(i => Math.Round(i * 1001.0 / 30000, 6)).ToArray();
        var copy = SegmentPlanner.Plan(Index(keyframes), 3600, SegmentPlanMode.Copy);
        copy.Count.Should().BeInRange(700, 740);
        Enumerable.Range(0, copy.Count - 1).Max(copy.DurationOf).Should().BeLessThanOrEqualTo(6.0001);
        Enumerable.Range(1, copy.Count - 1).Should().OnlyContain(n => copy.NeedsAccurateSeek(n), "every boundary has a keyframe one frame later");

        var twoLevel = SegmentPlanner.Plan(Index(keyframes), 3600, SegmentPlanMode.TwoLevel, 30000.0 / 1001);
        var starts = Enumerable.Range(0, twoLevel.Count).Where(n => twoLevel.ChunkStart[n]).ToList();
        starts.Count.Should().Be(copy.Count, "a seek to minute 30 starts a chunk within ~5 s of it, not at 0");
        twoLevel.Boundaries[starts.Last(n => twoLevel.Boundaries[n] <= 1800)].Should().BeGreaterThan(1794);
        starts.Should().OnlyContain(n => n == 0 || twoLevel.NeedsAccurateSeek(n));
    }

    [Fact]
    public void A_fixed_plan_starts_counting_at_the_first_frame_so_no_leading_segment_is_empty()
    {
        // MPEG-TS DVR recording whose first frame is 10 s into a 0-origin timeline (no index yet): boundaries at 4, 8, …
        // from 0 would leave segments 0 and 1 without a frame, and segment 0 could never be produced.
        var plan = SegmentPlanner.Plan(null, 70, SegmentPlanMode.TwoLevel, 25, startTime: 10);
        plan.Mode.Should().Be(SegmentPlanMode.Fixed);
        plan.Boundaries[0].Should().Be(0);
        plan.Boundaries[1].Should().Be(14, "segment 0 is [0, start + 4)");
        plan.KeyframeAt[0].Should().Be(10);
        plan.Boundaries.Skip(1).Should().OnlyContain(b => b >= 10);
    }

    [Fact]
    public void A_plan_with_an_origin_is_on_the_file_s_own_timeline_and_hashes_differently()
    {
        // A TS recording whose clock starts at 54 000 s: t = PTS − origin, so its plan starts at 0 and its anchor is tiny.
        var origin = Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.Origin("mpegts", 54_000.4);
        origin.Should().BeApproximately(54_000.4, 0.0214).And.BeLessThanOrEqualTo(54_000.4);
        (origin * 48000 % 1024).Should().Be(0, "the origin is on the AAC frame grid");
        Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.Origin("matroska", 2.5).Should().Be(0, "Direct Play files keep t = source PTS");
        Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.Origin("matroska", 600).Should().BeGreaterThan(599, "but not when they start 10 minutes in");

        var keyframes = Enumerable.Range(0, 30).Select(i => 54_000.4 + i * 2.0).ToArray();
        var plan = SegmentPlanner.Plan(Index(keyframes), 54_060.4, SegmentPlanMode.Copy, origin: origin);
        plan.Origin.Should().Be(origin);
        plan.Boundaries[0].Should().Be(0);
        plan.KeyframeAt[0].Should().BeApproximately(54_000.4 - origin, 1e-6);
        plan.Duration.Should().BeApproximately(54_060.4 - origin, 1e-6);
        plan.Hash.Should().NotBe(SegmentPlanner.Plan(Index(keyframes.Select(k => k - origin).ToArray()), 54_060.4 - origin, SegmentPlanMode.Copy).Hash);
    }

    [Fact]
    public void Open_gop_leads_move_boundaries_to_the_leading_frames()
    {
        // An open-GOP title: CRAs every 5.005 s with 3 RASL frames (0.125 s), against its reference plan.
        var keyframes = new[] { 0, 5.005, 10.01, 15.015, 20.02, 25.025 };
        var leads = new[] { 0, 0.125, 0.125, 0.125, 0.125, 0.125 };
        var plan = SegmentPlanner.Plan(Index(keyframes, leads), 30.03, SegmentPlanMode.Copy);
        plan.OpenGopAdjusted.Should().BeTrue();
        plan.Boundaries.Should().Equal(0, 4.88, 9.885, 14.89, 19.895, 24.9);
        plan.KeyframeAt.Should().Equal(keyframes, "copy runs still cut on the CRAs");
        plan.NeedsAccurateSeek(0).Should().BeFalse();
        plan.NeedsAccurateSeek(3).Should().BeTrue("transcodes force their IDR at the adjusted boundary with an accurate seek");

        var unknown = SegmentPlanner.Plan(Index(keyframes, null, openGop: true), 30.03, SegmentPlanMode.Copy);
        unknown.OpenGopAdjusted.Should().BeFalse();
        unknown.OpenGopUnadjusted.Should().BeTrue("leads unknown: the plan stays on the CRAs");
        unknown.Boundaries.Should().Equal(0, 5.005, 10.01, 15.015, 20.02, 25.025);
        unknown.NeedsAccurateSeek(3).Should().BeFalse();

        var twoLevel = SegmentPlanner.Plan(Index(keyframes, leads), 30.03, SegmentPlanMode.TwoLevel, 24000.0 / 1001);
        twoLevel.OpenGopAdjusted.Should().BeFalse("transcode-only plans need no adjustment: every segment comes from a transcode");
        twoLevel.Boundaries.Where((b, n) => twoLevel.ChunkStart[n]).Should().Equal(0, 5.005, 10.01, 15.015, 20.02, 25.025);
    }

    [Fact]
    public void Without_an_index_the_plan_is_fixed_four_seconds_transcode_only()
    {
        var plan = SegmentPlanner.Plan(null, 18.6, SegmentPlanMode.Copy, frameRate: 25, startTime: 0);
        plan.Mode.Should().Be(SegmentPlanMode.Fixed);
        plan.Boundaries.Should().Equal(0, 4, 8, 12, 16);
        plan.ChunkStart.Should().OnlyContain(c => c);
        plan.NeedsAccurateSeek(2).Should().BeTrue();
        SegmentPlanner.Plan(null, 16.5, SegmentPlanMode.TwoLevel).Boundaries.Should().Equal(0, 4, 8, 12);
        // Frame-snapped from the first frame: 23.976 fps starting at 0 → boundaries on frame times.
        SegmentPlanner.Plan(null, 9, SegmentPlanMode.TwoLevel, 24000.0 / 1001, 0).Boundaries.Should().Equal(0, 4.004);
    }

    [Fact]
    public void The_segment_at_a_time_is_found_by_boundary()
    {
        var plan = SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.Copy);
        plan.SegmentAt(0).Should().Be(0);
        plan.SegmentAt(5.1).Should().Be(0);
        plan.SegmentAt(5.109).Should().Be(1);
        plan.SegmentAt(126).Should().Be(18);
        plan.SegmentAt(999).Should().Be(plan.Count - 1);
    }

    [Fact]
    public void The_plan_hash_is_stable_url_safe_and_changes_whenever_segment_bytes_would()
    {
        var plan = SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.Copy);
        var hash = plan.Hash;
        hash.Should().MatchRegex("^[A-Za-z0-9_-]{22}$").And.Match(h => Regex.IsMatch(h, "^[A-Za-z0-9_-]{1,128}$"), "the shell's token grammar");
        SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.Copy).Hash.Should().Be(hash, "equal plans hash equally");
        plan.Hash.Should().Be(hash, "stable across reads");

        var moved = (double[])plan.Boundaries.Clone();
        moved[5] += 0.001;
        (plan with { Boundaries = moved }).Hash.Should().NotBe(hash, "a boundary moved");
        var keyed = (double[])plan.KeyframeAt.Clone();
        keyed[0] = 0.022;
        (plan with { KeyframeAt = keyed }).Hash.Should().NotBe(hash, "a run lands elsewhere");
        (plan with { Mode = SegmentPlanMode.TwoLevel }).Hash.Should().NotBe(hash);
        (plan with { Duration = 180.2 }).Hash.Should().NotBe(hash, "the last segment's length changed");
        (plan with { OpenGopAdjusted = true }).Hash.Should().NotBe(hash, "chunks would seek differently");
        (plan with { OpenGopUnadjusted = true }).Hash.Should().Be(hash, "a diagnostic flag changes no bytes");
        SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.TwoLevel, 24000.0 / 1001).Hash.Should().NotBe(hash);
    }

    [Fact]
    public void Rendition_keys_cover_source_version_plan_parameters_and_ffmpeg_build()
    {
        var plan = SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.Copy);
        var source = new SourceVersion(7, 1_000, 99);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0" };
        var audio = new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Aac };
        var copy = new VideoCopySpec();
        const string ff = "ffmpeg version 8.1.3";

        var key = RenditionKeys.Video(source, plan, rung, ff);
        key.Should().MatchRegex("^[A-Za-z0-9_-]{22}$");
        RenditionKeys.Video(source, plan, rung, ff).Should().Be(key);
        var others = new[]
        {
            RenditionKeys.Video(source with { Mtime = 100 }, plan, rung, ff),
            RenditionKeys.Video(source with { Size = 1_001 }, plan, rung, ff),
            RenditionKeys.Video(source, SegmentPlanner.Plan(Index(IrregularGopKeyframes), 180.117, SegmentPlanMode.TwoLevel, 24), rung, ff),
            RenditionKeys.Video(source, plan, rung with { Encoder = PlaybackEncoders.VideoToolboxH264 }, ff),
            RenditionKeys.Video(source, plan, rung with { Bitrate = 7_000_000 }, ff),
            RenditionKeys.Video(source, plan, rung with { Width = 1918 }, ff),
            RenditionKeys.Video(source, plan, rung with { Level = "4.1" }, ff),
            RenditionKeys.Video(source, plan, rung with { ToneMapper = ToneMapper.Zscale }, ff),
            RenditionKeys.Video(source, plan, rung with { FrameDecimation = 2 }, ff),
            RenditionKeys.Video(source, plan, rung with { ColorPrimaries = "smpte170m" }, ff),
            RenditionKeys.Video(source, plan, rung, "ffmpeg version 8.2"),
            RenditionKeys.Video(source, plan, copy, ff),
            RenditionKeys.Video(source, plan, copy with { TagHvc1 = true }, ff),
            RenditionKeys.Video(source, plan, copy with { StripDolbyVisionRpu = true }, ff),
            RenditionKeys.Audio(source, plan, audio, ff),
            RenditionKeys.Audio(source, plan, audio with { StreamIndex = 2 }, ff),
            RenditionKeys.Audio(source, plan, audio with { Channels = 6 }, ff),
            RenditionKeys.Audio(source, plan, audio with { Mode = AudioRenditionMode.Copy }, ff),
        };
        others.Prepend(key).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_timeline_longer_than_any_plan_is_refused_by_the_planner_not_allocated()
    {
        // 100,000 fixed segments (400,000 s) is the bound.
        SegmentPlanner.MaxPlanSeconds.Should().Be(400_000);
        SegmentPlanner.TooLong(400_000).Should().BeFalse();
        SegmentPlanner.TooLong(400_000.001).Should().BeTrue();
        SegmentPlanner.TooLong(400_600, origin: 600).Should().BeFalse("counted from playback time 0");
        SegmentPlanner.TooLong(double.NaN).Should().BeTrue();
        var plan = () => SegmentPlanner.Plan(null, 4_294_989, SegmentPlanMode.Fixed, 24);
        plan.Should().Throw<ArgumentOutOfRangeException>("a 49.7-day timeline is never planned");
        SegmentPlanner.Plan(null, 360_000, SegmentPlanMode.Fixed, 24).Count.Should().Be(90_000, "100 hours still plays");
    }
}
