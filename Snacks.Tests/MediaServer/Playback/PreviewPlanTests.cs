using System.Text.RegularExpressions;
using FluentAssertions;
using Snacks.MediaServer;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Extras;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Motion previews and resume frames, the pure parts: the output
///     size (≥ 1920×1080 for HD and larger, never above the source), the window range (intro and credits chapters, the first 8 %,
///     the last third), candidate spread, the stage-1 rules (black, flat, dark, static; centre preference), the stage-2 verdict,
///     the URL token (the player's regex, one canonical form), the encode argv (no audio, no metadata, faststart, H.264 High
///     yuv420p, the VBV cap under the shell's 12 MiB), content keys, and the resume frame's keyframe rule. Synthetic values only.
/// </summary>
public sealed partial class PreviewPlanTests
{
    [GeneratedRegex(@"^/api/media/v1/previews/[A-Za-z0-9_-]{16,128}\.mp4$")]
    private static partial Regex PlayerPreviewUrl();

    private static LibraryFile File(int width = 1920, int height = 1080, double duration = 120, double? start = 0, string? chapters = null, int? sarNum = null,
                                    int? sarDen = null, HdrFormat hdr = HdrFormat.None, string? transfer = null, double? frameRate = 24, string? fieldOrder = null,
                                    int? rotation = null, string container = "matroska")
        => new()
        {
            Id = 7, Path = "/library/Synthetic Title (2024)/Synthetic Title (2024).mkv", Kind = LibraryFileKind.Video, VideoCodec = "h264", Width = width, Height = height,
            DurationSeconds = duration, StartTimeSeconds = start, ChaptersJson = chapters, SarNum = sarNum, SarDen = sarDen, HdrFormat = hdr, ColorTransfer = transfer,
            FrameRate = frameRate, FieldOrder = fieldOrder, Rotation = rotation, Container = container, Size = 123_456_789, Mtime = 638_000_000_000_000_000,
        };

    private static LibraryFile With(LibraryFile file, Action<LibraryFile> change)
    {
        change(file);
        return file;
    }

    private static string Chapters(params (double Start, double End, string Title)[] chapters)
        => System.Text.Json.JsonSerializer.Serialize(chapters.Select(c => new StoredChapter(c.Start, c.End, c.Title)).ToList(), StoredJson.Options);

    /******************************************************************
     *  Output size
     ******************************************************************/

    [Theory]
    [InlineData(1920, 1080, null, null, null, 1920, 1080)]   // 1080p stays 1080p
    [InlineData(3840, 2160, null, null, null, 1920, 1080)]   // 4K fits the box (never 4K at 4 Mb/s)
    [InlineData(3840, 1606, null, null, null, 1920, 802)]    // scope keeps its shape
    [InlineData(1280, 720, null, null, null, 1280, 720)]     // never above the source
    [InlineData(1440, 1080, null, null, null, 1440, 1080)]   // 4:3 HD: the height is the limit
    [InlineData(720, 480, 32, 27, null, 852, 480)]           // anamorphic: displayed width, square pixels
    [InlineData(1920, 1080, null, null, 90, 1080, 1920)]     // rotated phone video: the box turned
    [InlineData(640, 360, null, null, null, 640, 360)]
    public void The_output_is_the_displayed_size_fitted_into_1920_by_1080_and_never_enlarged(int width, int height, int? sarNum, int? sarDen, int? rotation,
                                                                                               int expectedWidth, int expectedHeight)
    {
        var (w, h) = PreviewPlan.OutputSize(width, height, sarNum, sarDen, rotation);
        (w, h).Should().Be((expectedWidth, expectedHeight));
        (w % 2, h % 2).Should().Be((0, 0));
    }

    [Theory]
    [InlineData(23.976, null)]
    [InlineData(30.0, null)]
    [InlineData(59.94, 29.97)]
    [InlineData(50.0, 25.0)]
    [InlineData(119.88, 29.97)]
    [InlineData(48.0, 24.0)]
    public void Fast_sources_are_written_at_half_their_rate_up_to_30(double source, double? expected)
        => PreviewPlan.OutputFrameRate(source).Should().Be(expected);

    /******************************************************************
     *  Range
     ******************************************************************/

    [Fact]
    public void Windows_start_after_the_first_eight_percent_and_end_within_two_thirds()
    {
        var range = PreviewPlan.Range(0, 100, [])!.Value;
        range.Start.Should().BeApproximately(8, 1e-9);
        range.End.Should().BeApproximately(66 - PreviewPlan.ClipSeconds, 1e-9, "the window ends by 66 % of the runtime");
        var late = PreviewPlan.Range(600, 100, [])!.Value;
        (late.Start, late.End).Should().Be((608, 646), "source PTS: a recording whose clock starts 10 minutes in");
    }

    [Fact]
    public void The_intro_chapter_and_the_credits_chapter_bound_the_range()
    {
        var chapters = new List<StoredChapter> { new(0, 30, "Intro"), new(30, 70, "Chapter 2"), new(70, 100, "End Credits") };
        var range = PreviewPlan.Range(0, 120, chapters)!.Value;
        range.Start.Should().Be(30, "after the intro (later than 8 % = 9.6 s)");
        range.End.Should().Be(50, "ending by the credits at 70 s (earlier than 66 % = 79.2 s)");
        PreviewPlan.Range(0, 120, [new(0, 5, "Opening Titles"), new(5, 120, "Story")])!.Value.Start.Should().BeApproximately(9.6, 1e-9, "8 % is later than this intro");
        PreviewPlan.Range(0, 120, [new(0, 30, "Bed"), new(30, 60, "Shopping")])!.Value.Start.Should().BeApproximately(9.6, 1e-9, "anchored titles: no false markers");
    }

    [Fact]
    public void A_title_too_short_for_a_window_has_no_preview()
    {
        PreviewPlan.Range(0, 30, []).Should().BeNull("0.58 × 30 s < 20 s");
        PreviewPlan.Range(0, 60, [new(0, 30, "Intro")]).Should().BeNull("intro to 30 s and two thirds at 39.6 s leave no 20 s window");
        PreviewPlan.For(File(duration: 24)).Should().BeNull();
        PreviewPlan.For(File(duration: 120)).Should().NotBeNull();
        PreviewPlan.For(With(File(), f => f.DolbyVisionProfile = 5)).Should().BeNull("Dolby Vision profile 5 has no CPU tone mapper");
        PreviewPlan.For(With(File(), f => f.Kind = LibraryFileKind.Audio)).Should().BeNull("never music");
    }

    [Fact]
    public void The_plan_carries_tone_mapping_deinterlacing_and_the_container_start()
    {
        var plan = PreviewPlan.For(File(hdr: HdrFormat.Hdr10, transfer: "smpte2084", fieldOrder: "tt", start: 1.4, frameRate: 59.94))!;
        (plan.ToneMap, plan.Deinterlace, plan.ContainerStart, plan.FrameRate).Should().Be((true, true, 1.4, 29.97));
        PreviewPlan.FromJson(plan.ToJson()).Should().Be(plan);
        var chain = plan.PictureChain(File(hdr: HdrFormat.Hdr10));
        chain.Should().Contain("zscale").And.Contain("tonemap=hable").And.Contain("bwdif").And.Contain("sidedata=mode=delete")
             .And.Contain("color_trc=bt709").And.Contain("fps=29.97");
        PreviewPlan.For(File())!.PictureChain(File()).Should().Contain("out_color_matrix=bt709").And.Contain("in_color_matrix=bt709", "untagged HD is BT.709")
                                                     .And.NotContain("zscale").And.NotContain("fps=");
    }

    /******************************************************************
     *  Window choice
     ******************************************************************/

    private static PreviewPlan Plan(double start = 10, double end = 50) => new() { Width = 1920, Height = 1080, RangeStart = start, RangeEnd = end };

    /// <summary> A 64×36 sample: a horizontal gradient with <paramref name="contrast"/>, offset by <paramref name="shift"/> (motion). </summary>
    private static LumaSample Sample(double time, double mean = 120, double contrast = 60, int shift = 0)
    {
        var pixels = new byte[PreviewPlan.SampleWidth * PreviewPlan.SampleHeight];
        for (var y = 0; y < PreviewPlan.SampleHeight; y++)
            for (var x = 0; x < PreviewPlan.SampleWidth; x++)
            {
                var phase = ((x + shift + y * 3) % 16) / 15.0 - 0.5;
                pixels[y * PreviewPlan.SampleWidth + x] = (byte)Math.Clamp(Math.Round(mean + phase * contrast * 2), 0, 255);
            }
        return new LumaSample(time, pixels);
    }

    private static IReadOnlyList<LumaSample> Moving(double start, double mean = 120, double contrast = 60)
        => Enumerable.Range(0, 4).Select(i => Sample(start + i * 5, mean, contrast, shift: i * 5)).ToList();

    [Fact]
    public void Candidates_are_keyframes_inside_the_range_spread_over_it()
    {
        var keyframes = Enumerable.Range(0, 400).Select(i => i * 0.5).ToList();
        var candidates = Plan(10, 50).Candidates(keyframes);
        candidates.Should().HaveCount(PreviewPlan.MaxCandidates).And.OnlyContain(k => k >= 10 && k <= 50).And.BeInAscendingOrder();
        (candidates[^1] - candidates[0]).Should().BeGreaterThan(35, "spread over the whole range, not its start");
        Plan(10, 12).Candidates(keyframes).Should().Equal([10, 10.5, 11, 11.5, 12]);
        Plan(10, 12).Candidates([0, 9.9, 12.1]).Should().BeEmpty("no keyframe inside the range: no window");
    }

    [Fact]
    public void A_window_is_sampled_at_its_start_and_at_keyframes_spread_inside_it()
    {
        var keyframes = Enumerable.Range(0, 100).Select(i => (double)i).ToList();
        PreviewPlan.SampleKeyframes(30, keyframes).Should().Equal(30, 35, 40, 45);
        PreviewPlan.SampleKeyframes(30, [30, 41, 80]).Should().Equal([30, 41], "only keyframes inside the window");
    }

    [Fact]
    public void Black_flat_dark_and_static_windows_are_rejected()
    {
        var plan = Plan();
        var ranked = plan.Rank(new Dictionary<double, IReadOnlyList<LumaSample>>
        {
            [20] = Moving(20),
            [21] = [Sample(21), Sample(26, mean: 4, contrast: 2), Sample(31, shift: 9)],
            [22] = [Sample(22), Sample(27, mean: 120, contrast: 0), Sample(32, shift: 9)],
            [23] = Moving(23, mean: 22, contrast: 20),
            [24] = [Sample(24), Sample(29), Sample(34)],
            [25] = [],
        });
        ranked[0].Start.Should().Be(20);
        ranked.Single(c => c.Start == 21).Rejected.Should().Be("black", "a fade to black inside the window");
        ranked.Single(c => c.Start == 22).Rejected.Should().Be("flat", "a blank card");
        ranked.Single(c => c.Start == 23).Rejected.Should().Be("dark");
        double.IsFinite(ranked.Single(c => c.Start == 23).Score).Should().BeTrue("a dark window stays usable when nothing better exists");
        ranked[1].Start.Should().Be(23, "dark ranks right after every clean window");
        ranked.Single(c => c.Start == 24).Rejected.Should().Be("static", "the same picture at every keyframe");
        ranked.Single(c => c.Start == 25).Rejected.Should().Be("unsampled");
        ranked.Skip(2).Should().OnlyContain(c => c.Rejected != null && c.Rejected != "dark" && double.IsNegativeInfinity(c.Score));
    }

    [Fact]
    public void Of_two_equal_windows_the_one_nearer_the_middle_of_the_range_wins_and_more_detail_wins_over_position()
    {
        var plan = Plan(10, 50);
        plan.Rank(new Dictionary<double, IReadOnlyList<LumaSample>> { [12] = Moving(12), [30] = Moving(30), [48] = Moving(48) })[0].Start.Should().Be(30);
        plan.Rank(new Dictionary<double, IReadOnlyList<LumaSample>> { [12] = Moving(12, contrast: 70), [30] = Moving(30, contrast: 12) })[0].Start
            .Should().Be(12, "a detailed picture beats a dull one in the middle");
    }

    /******************************************************************
     *  Stage 2
     ******************************************************************/

    [Fact]
    public void The_analysis_log_rejects_black_runs_freezes_and_flashes()
    {
        PreviewPlan.Verify(["[Parsed_scdet_7 @ 0x1] lavfi.scd.score: 72.000, lavfi.scd.time: 3.5"]).Passed.Should().BeTrue("one hard cut");
        PreviewPlan.Verify(["[Parsed_blackdetect_3 @ 0x7a] black_start:4.2 black_end:5.1 black_duration:0.9"]).Rejected.Should().Be("black");
        PreviewPlan.Verify(["[Parsed_freezedetect_4 @ 0x7a] lavfi.freezedetect.freeze_start: 8"]).Rejected.Should().Be("static");
        PreviewPlan.Verify(["lavfi.scd.score: 95.1, lavfi.scd.time: 3.0", "lavfi.scd.score: 88.0, lavfi.scd.time: 3.4", "lavfi.scd.score: 91.0, lavfi.scd.time: 4.6"])
                   .Rejected.Should().Be("flashes", "three strong changes within 2 s");
        PreviewPlan.Verify(["lavfi.scd.score: 95.1, lavfi.scd.time: 3.0", "lavfi.scd.score: 88.0, lavfi.scd.time: 5.4", "lavfi.scd.score: 91.0, lavfi.scd.time: 7.6"])
                   .Passed.Should().BeTrue("strong cuts more than 2 s apart");
        PreviewPlan.Verify(["lavfi.scd.score: 35.0, lavfi.scd.time: 3.0", "lavfi.scd.score: 40.0, lavfi.scd.time: 3.2", "lavfi.scd.score: 41.0, lavfi.scd.time: 3.4"])
                   .Passed.Should().BeTrue("ordinary cuts (scores ≤ 60) are not flashes");
    }

    /******************************************************************
     *  Wire: keys, URLs, argv
     ******************************************************************/

    [Fact]
    public void Preview_urls_are_base64url_of_the_random_key_match_the_player_and_resolve_only_in_their_canonical_form()
    {
        for (var i = 0; i < 200; i++)
        {
            var urlKey = TrickplayLayout.NewUrlKey();
            var url = PreviewGenerator.Url(urlKey);
            PlayerPreviewUrl().IsMatch(url).Should().BeTrue(url);
            var token = url[PreviewGenerator.UrlPrefix.Length..^4];
            token.Should().HaveLength(43);
            PreviewGenerator.TryResolve(token, out var back).Should().BeTrue();
            back.Should().Be(urlKey);
        }
        var key = TrickplayLayout.NewUrlKey();
        var good = PreviewGenerator.Token(key);
        foreach (var bad in new[] { good + "=", good[..42], good + "A", key, "+" + good[1..], "../" + good[3..] })
            PreviewGenerator.TryResolve(bad, out _).Should().BeFalse(bad);
        // Case matters: another case is another key (which names no file), never this one.
        var flipped = string.Concat(good.Select(c => char.IsLower(c) ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)));
        if (flipped != good && PreviewGenerator.TryResolve(flipped, out var other)) other.Should().NotBe(key);
        // The last character carries 4 of its 6 bits: a variant with the 2 spare bits set decodes to the same bytes, so it is refused.
        var spare = good[..42] + (char)(good[42] + 1);
        PreviewGenerator.TryResolve(spare, out _).Should().BeFalse("only the canonical form names the file");
    }

    [Fact]
    public void The_encode_is_silent_metadata_free_faststart_high_profile_yuv420p_under_the_size_cap_and_reads_only_the_window()
    {
        var file = File(start: 1.4);
        var plan = PreviewPlan.For(file)!;
        var args = plan.EncodeArguments(file, 40, PreviewPlan.RateKbps, "/scratch/preview.mp4", PreviewPlan.Detectors.All);
        string After(string flag) => args[args.ToList().IndexOf(flag) + 1];
        After("-ss").Should().Be("38.600000", "-ss counts from the container start: keyframe 40 − start 1.4");
        After("-t").Should().Be("20.000000");
        args.ToList().IndexOf("-ss").Should().BeLessThan(args.ToList().IndexOf("-i"), "input-side: the analysis branch ends with the clip");
        args.Should().ContainInOrder("-map", "[clip]").And.Contain("-an").And.Contain("-sn").And.Contain("-dn");
        (After("-map_metadata"), After("-map_chapters"), After("-c:v"), After("-profile:v"), After("-pix_fmt")).Should().Be(("-1", "-1", "libx264", "high", "yuv420p"));
        (After("-maxrate"), After("-bufsize"), After("-movflags")).Should().Be(("4200k", "4200k", "+faststart"));
        After("-filter_complex").Should().Contain("split=2[clip][check]").And.Contain("blackdetect=d=0.5:pic_th=0.98").And.Contain("freezedetect=n=0.003:d=3")
                                .And.Contain("scdet=threshold=60").And.EndWith("nullsink");
        After("-i").Should().Be("file:" + file.Path);
        args.Should().NotContain(a => a.Contains("-c:a", StringComparison.Ordinal));
        // (4.2 Mb/s × 20 s + one 4.2 Mb buffer) / 8 — the worst case stays under the shell's 12 MiB with room for the index.
        ((PreviewPlan.RateKbps * 1000.0 * PreviewPlan.ClipSeconds + PreviewPlan.RateKbps * 1000.0) / 8).Should().BeLessThan(PreviewPlan.MaxBytes);
        PreviewPlan.MaxBytes.Should().BeLessThan(12 * 1024 * 1024);
        plan.EncodeArguments(file, 40, PreviewPlan.FallbackRateKbps, "/x.mp4", new PreviewPlan.Detectors(false, false, false))
            .Should().NotContain(a => a.Contains("blackdetect", StringComparison.Ordinal));
    }

    [Fact]
    public void Content_keys_change_with_the_version_and_the_generator_but_not_with_the_window()
    {
        var file = File();
        var plan = PreviewPlan.For(file)!;
        var key = plan.ContentKey(file);
        key.Should().MatchRegex("^[0-9a-f]{64}$");
        plan.ContentKey(With(File(), f => f.Size = file.Size + 1)).Should().NotBe(key);
        plan.ContentKey(With(File(), f => f.Mtime = file.Mtime + 1)).Should().NotBe(key);
        plan.ContentKey(With(File(), f => f.Id = 8)).Should().NotBe(key);
        (plan with { Width = 1280 }).ContentKey(file).Should().NotBe(key);
        plan.ContentKey(file).Should().Be(key, "deterministic");
    }

    /******************************************************************
     *  In-memory index (/home)
     ******************************************************************/

    [Fact]
    public void The_index_finds_a_versions_newest_preview_and_a_seasons_lowest_numbered_episode_and_follows_drops()
    {
        var index = new PreviewIndex();
        index.BeginLoad(1);
        index.EndLoad([new(1, 10, "a", null, null, null, null), new(2, 10, "b", null, null, null, null),
                       new(3, 20, "c", null, 7, 2, 2), new(4, 21, "d", null, 7, 2, 1), new(5, 22, "e", null, 7, 1, 1), new(6, 23, "f", null, 7, 2, 9)]);
        index.IsLoaded(1).Should().BeTrue();
        index.IsLoaded(2).Should().BeFalse("a new enabled period loads again");
        index.ByFile(10)!.AssetId.Should().Be(2, "the newest of a version");
        index.ByShowSeason(7, 2)!.AssetId.Should().Be(4, "the season's lowest-numbered episode");
        index.ByShowSeason(7, 1)!.AssetId.Should().Be(5);
        index.ByShowSeason(7, 3).Should().BeNull();
        index.Remove(4);
        index.ByShowSeason(7, 2)!.AssetId.Should().Be(3, "then the next one; episode 9 is never a season's opening");
        index.Remove(3);
        index.ByShowSeason(7, 2).Should().BeNull();
        index.ByFile(21).Should().BeNull();

        // A load that overlaps hooks: a removal meanwhile is never brought back, an addition meanwhile is kept.
        index.BeginLoad(2);
        index.Remove(2);
        index.Add(new(7, 30, "g", null, null, null, null));
        index.EndLoad([new(1, 10, "a", null, null, null, null), new(2, 10, "b", null, null, null, null)]);
        index.ByFile(10)!.AssetId.Should().Be(1);
        index.ByFile(30)!.AssetId.Should().Be(7);
        index.Count.Should().Be(2);
    }

    [Fact]
    public void Preview_settings_have_defaults_and_bounds()
    {
        var settings = new MediaServerSettings();
        (settings.PreviewsEnabled, settings.PreviewCacheMaxGb).Should().Be((true, 10));
        settings.Validate().Should().BeEmpty();
        // The setting that made previews for the rest of the library is gone: a saved file that still names it loads as before.
        typeof(MediaServerSettings).GetProperty("PreviewsBackfill").Should().BeNull();
        System.Text.Json.JsonSerializer.Deserialize<MediaServerSettings>("""{"PreviewsEnabled":false,"PreviewsBackfill":true,"PreviewCacheMaxGb":7}""",
                                                                         new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
            .Should().Match<MediaServerSettings>(s => !s.PreviewsEnabled && s.PreviewCacheMaxGb == 7);
        new MediaServerSettings { PreviewCacheMaxGb = 0 }.Validate().Should().ContainSingle(e => e.Contains("Motion previews size"));
        new MediaServerSettings { PreviewCacheMaxGb = 100_001 }.Validate().Should().ContainSingle(e => e.Contains("Motion previews size"));
    }

    /******************************************************************
     *  Resume frames
     ******************************************************************/

    [Fact]
    public void A_resume_frame_shows_the_keyframe_at_or_before_the_stored_position_counted_from_the_container_start()
    {
        var file = File(start: 1.4);
        var plan = ResumeFramePlan.For(file, 7.3)!;
        plan.Target.Should().BeApproximately(8.7, 1e-9, "stored positions count from the container start");
        var keyframes = new[] { 1.4, 2.4, 3.4, 4.4, 5.4, 6.4, 7.4, 8.4, 9.4 };
        plan.KeyframeFor(keyframes).Should().Be(8.4, "at or before 8.7 (never the nearer 9.4 after it)");
        ResumeFramePlan.For(file, 7.0)!.KeyframeFor(keyframes).Should().Be(8.4, "8.4 exactly");
        ResumeFramePlan.For(file, 0).Should().BeNull("position 0 is no resume point");
        ResumeFramePlan.For(File(start: 600), 3)!.KeyframeFor([600.2, 601.2, 602.2, 603.2, 604.2]).Should().Be(602.2, "a recording whose clock starts at 600 s");
        ResumeFramePlan.For(file, 0.5)!.KeyframeFor(keyframes).Should().Be(1.4, "before the first keyframe: the first");
        // Up to the source's own width for a 4K source (a 4K-density Continue stage shows it unscaled), never
        // enlarged, never above 3840×2160.
        (ResumeFramePlan.For(File(width: 3840, height: 2160), 10)!.Width, ResumeFramePlan.For(File(width: 1280, height: 720), 10)!.Width).Should().Be((3840, 1280));
        var eightK = ResumeFramePlan.For(File(width: 7680, height: 4320), 10)!;
        (eightK.Width, eightK.Height).Should().Be((3840, 2160));
        var scope = ResumeFramePlan.For(File(width: 4096, height: 1716), 10)!;
        (scope.Width, scope.Height).Should().Be((3840, 1608), "a DCI scope source fits the box by its width");
        (ResumeFramePlan.For(File(width: 1920, height: 1080), 10)!.Width).Should().Be(1920);
    }

    [Fact]
    public void A_resume_frames_content_key_is_per_profile_title_version_and_position()
    {
        var file = File();
        var plan = ResumeFramePlan.For(file, 812.25)!;
        var key = plan.ContentKey(1, 42, file);
        plan.ContentKey(2, 42, file).Should().NotBe(key, "another profile's frame is another asset");
        plan.ContentKey(1, 43, file).Should().NotBe(key);
        ResumeFramePlan.For(file, 813.25)!.ContentKey(1, 42, file).Should().NotBe(key, "a moved position is a new frame");
        plan.ContentKey(1, 42, With(File(), f => f.Mtime = file.Mtime + 1)).Should().NotBe(key);
        ResumeFramePlan.FromJson(plan.ToJson()).Should().Be(plan);
    }
}
