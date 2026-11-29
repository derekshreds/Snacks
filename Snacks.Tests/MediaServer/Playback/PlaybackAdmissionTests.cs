using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.Json;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Admission budgets: a session reserves its top rung's share of the encode device
///     (1 / speed), its upload and its cache window; over a budget its ladder shrinks from the top (recorded), else it is
///     refused; running sessions keep what they reserved; a version over the upload budget is decided again under a cap.
/// </summary>
public sealed class PlaybackAdmissionTests
{
    private static DeviceProfile Profile() => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
        Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
        Hdr = [], MaxWidth = 1920, MaxHeight = 1080, MaxAudioChannels = 2, AudioTrackSwitching = true,
    }, out _)!;

    private static readonly PlaybackCapabilities Caps = new() { H264Encoder = PlaybackEncoders.VideoToolboxH264 };

    /// <summary> A 1080p MPEG-2 file (always transcoded): the ladder 1080/720/480. </summary>
    private static PlaybackSource Mpeg2() => new()
    {
        FileId = 1, Container = "matroska", DurationSeconds = 600, Bitrate = 20_000_000, VideoCodec = "mpeg2video", Width = 1920, Height = 1080,
        BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24, Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Channels = 2, Default = true, Profile = "LC" }],
    };

    /// <summary> The same as an H.264 MP4 (Direct Play for <see cref="Profile"/>), 6 Mb/s. </summary>
    private static PlaybackSource H264Mp4() => Mpeg2() with { Container = "mp4", VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40, Bitrate = 6_000_000 };

    /// <summary> Speeds (× realtime) by rung height: 1080 → 2, 720 → 4, 480 → 10. </summary>
    private static double Speed(string encoder, string source, VideoTranscodeSpec rung) => rung.Height >= 1080 ? 2 : rung.Height >= 720 ? 4 : 10;

    private static PlaybackAdmissionController Controller(int percent = 70, long egressMbps = 0, long cacheBytes = 1L << 40)
        => new(() => new AdmissionBudget(percent / 100.0, egressMbps * 1_000_000, cacheBytes, 160), Speed);

    private static PlaybackDecision Decide(PlaybackSource source, PlaybackOptions? options = null)
        => PlaybackDecider.Decide(source, Profile(), options ?? new PlaybackOptions(), Caps);

    private static string Ids(PlaybackDecision decision) => string.Join(",", decision.Variants.Select(v => v.Id));

    [Fact]
    public void Over_the_encode_budget_a_new_session_gets_a_lower_rung_then_capacity_and_running_sessions_keep_theirs()
    {
        var admission = Controller(percent: 70);
        var decision = Decide(Mpeg2());
        Ids(decision).Should().Be("1080,720,480");

        var first = admission.Admit(decision, Mpeg2());
        first.Should().Match<AdmissionResult>(r => r.Admitted && r.LimitedBy == null);
        Ids(first.Decision).Should().Be("1080,720,480", "1080p at 2× realtime takes half of the encoder; 70 % is allowed");

        var second = admission.Admit(decision, Mpeg2());
        second.Admitted.Should().BeTrue();
        second.LimitedBy.Should().Be("encode");
        Ids(second.Decision).Should().Be("480", "0.5 + 0.5 and 0.5 + 0.25 exceed 70 %; 0.5 + 0.1 fits");

        var third = admission.Admit(decision, Mpeg2());
        Ids(third.Decision).Should().Be("480");
        var fourth = admission.Admit(decision, Mpeg2());
        fourth.Admitted.Should().BeFalse("0.7 is reserved: nothing fits");
        fourth.LimitedBy.Should().Be("encode");
        fourth.Reservation.Should().BeNull();
        admission.Snapshot().DeviceShares["videotoolbox"].Should().Be(0.7, "the first session's reservation was never reduced");

        // A PATCH re-admits against everything but its own reservation; an ended session frees its share.
        var patched = admission.Admit(decision, Mpeg2(), replacing: first.Reservation);
        Ids(patched.Decision).Should().Be("1080,720,480");
        patched.Reservation!.Dispose();
        first.Reservation!.Dispose();
        first.Reservation.Dispose();                                   // twice is harmless
        Ids(admission.Admit(decision, Mpeg2()).Decision).Should().Be("1080,720,480", "0.2 + 0.5 fits once the first session ended");
    }

    [Fact]
    public void Direct_stream_reserves_only_its_lowest_rung_and_keeps_its_original_when_even_that_does_not_fit()
    {
        // A Direct Stream session plays a copy; it reserves the share of its lowest rung (the
        // down-switch that keeps a slow link playing), not its top one, and keeps every rung (a soft overbook).
        var admission = Controller(percent: 40);
        var source = H264Mp4() with { Container = "matroska" };
        var profile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] }, MaxWidth = 1920, MaxHeight = 1080,
        }, out _)!;
        var decision = PlaybackDecider.Decide(source, profile, new PlaybackOptions(), Caps);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        Ids(decision).Should().Be("orig,720,480", "an 8 Mb/s 1080p rung is not lower than this 6 Mb/s Original");
        for (var i = 1; i <= 4; i++)
        {
            var admitted = admission.Admit(decision, source);
            Ids(admitted.Decision).Should().Be("orig,720,480", $"session {i} reserves 0.1 (480p at 10×) of 0.4");
            admitted.LimitedBy.Should().BeNull();
        }
        admission.Snapshot().DeviceShares["videotoolbox"].Should().Be(0.4);
        var full = admission.Admit(decision, source);
        full.Admitted.Should().BeTrue("the Original is a copy");
        Ids(full.Decision).Should().Be("orig");
        full.LimitedBy.Should().Be("encode");
    }

    [Fact]
    public void A_direct_stream_viewer_on_a_cpu_host_leaves_room_for_the_next_users_transcode()
    {
        // libx264 on the cpu device at 1.5× / 3× / 5× for 1080 / 720 / 480: a Direct Stream session reserves its 480p floor
        // (0.2), not its top rung (0.67, which would refuse the next user's transcode at every rung on an idle CPU), and the
        // transcode gets 720p.
        static double Cpu(string encoder, string source, VideoTranscodeSpec rung) => rung.Height >= 1080 ? 1.5 : rung.Height >= 720 ? 3 : 5;
        var admission = new PlaybackAdmissionController(() => new AdmissionBudget(0.7, 0, 1L << 40, 160), Cpu);
        var caps = new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264 };
        var profile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] }, MaxWidth = 1920, MaxHeight = 1080,
        }, out _)!;
        var copy = H264Mp4() with { Container = "matroska", Bitrate = 12_000_000 };
        var direct = PlaybackDecider.Decide(copy, profile, new PlaybackOptions(), caps);
        direct.Method.Should().Be(PlaybackMethod.DirectStream);
        Ids(direct).Should().Be("orig,1080,720,480");
        var viewer = admission.Admit(direct, copy);
        Ids(viewer.Decision).Should().Be("orig,1080,720,480");
        admission.Describe(viewer.Reservation)!.Share.Should().Be(0.2, "the 480p floor at 5×");

        var transcode = PlaybackDecider.Decide(Mpeg2(), profile, new PlaybackOptions(), caps);
        var next = admission.Admit(transcode, Mpeg2());
        next.Admitted.Should().BeTrue();
        Ids(next.Decision).Should().Be("720,480", "0.2 + 0.67 is over 0.7; 0.2 + 0.33 fits");
        next.LimitedBy.Should().Be("encode");
    }

    [Fact]
    public void Over_the_upload_budget_direct_play_is_decided_again_under_a_cap_and_rungs_are_dropped()
    {
        var admission = Controller(percent: 100, egressMbps: 10);
        var direct = Decide(H264Mp4());
        direct.Method.Should().Be(PlaybackMethod.DirectPlay);
        admission.Admit(direct, H264Mp4()).Admitted.Should().BeTrue("6 Mb/s of 10");

        var second = admission.Admit(direct, H264Mp4());
        second.Admitted.Should().BeFalse();
        second.LimitedBy.Should().Be("bandwidth");
        second.MaxBitrate.Should().Be(4_000_000, "decide again under the 4 Mb/s left");
        var capped = Decide(H264Mp4(), new PlaybackOptions { MaxBitrate = second.MaxBitrate });
        capped.Method.Should().Be(PlaybackMethod.Transcode);
        var admitted = admission.Admit(capped, H264Mp4());
        admitted.Admitted.Should().BeTrue();
        admitted.Decision.Variants[0].Bitrate.Should().BeLessThanOrEqualTo(4_000_000 - 128_000);

        Controller(percent: 100, egressMbps: 1).Admit(Decide(Mpeg2()), Mpeg2()).Should().Match<AdmissionResult>(r => !r.Admitted && r.LimitedBy == "bandwidth",
            "under 1 Mb/s no rung fits");
        Controller(percent: 100, cacheBytes: 1_000_000).Admit(Decide(Mpeg2()), Mpeg2()).Should().Match<AdmissionResult>(r => !r.Admitted && r.LimitedBy == "cache");
    }

    // Admission's part of measuring the copy: a copied Original reserves the upload it sends.
    [Fact]
    public void A_direct_stream_copy_reserves_its_measured_upload_rate_not_the_files()
    {
        var admission = new PlaybackAdmissionController(() => new AdmissionBudget(0.7, 20_000_000, 1L << 40, 160), Speed);
        var source = DeciderTestSupport.H264(1920, 1080, 12_675_762);
        var decision = PlaybackDecider.Decide(source, DeciderTestSupport.Profile(), new PlaybackOptions { CopyPeak = new CopyPeakBound(5_550_000, 2.0, 5_150_000) },
                                              DeciderTestSupport.MacHevc);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        var reservations = new List<IDisposable>();
        for (var viewer = 0; viewer < 3; viewer++)
        {
            var admitted = admission.Admit(decision, source);
            admitted.Admitted.Should().BeTrue($"viewer {viewer}: three copies of 5.31 Mb/s fit 20 Mb/s (the file's 12.8 Mb/s each did not)");
            admitted.LimitedBy.Should().BeNull();
            admission.Describe(admitted.Reservation)!.EgressBitsPerSecond.Should().Be(5_150_000 + 160_000);
            reservations.Add(admitted.Reservation!);
        }
        admission.Admit(decision, source).Should().Match<AdmissionResult>(r => !r.Admitted && r.LimitedBy == "bandwidth", "a fourth does not fit");
        foreach (var reservation in reservations) reservation.Dispose();
    }
}

/// <summary> Admission through the session API: <c>transcode.limitedBy</c> on a shrunk ladder, then <c>503 capacity</c>. </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlaybackAdmissionSessionTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    [FfmpegFact]
    public async Task Sessions_over_the_encode_budget_get_a_lower_rung_then_capacity_with_retry_after()
    {
        await using var h = await SessionHarness.StartAsync();
        await PlaybackLadderSessionTests.SetAsync(h, "transcodeThroughputPercent", 10);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var env = await h.Services.GetRequiredService<PlaybackCapabilityProbe>().GetAsync();
        var registry = h.Services.GetRequiredService<PlaybackEncoderRegistry>();
        registry.UseEnvironment(env);
        // Measured speeds: the 1080 class takes 20 % of the encoder, 720 8 %, 480 2 % (the budget is 10 %).
        foreach (var (rungClass, speed) in new[] { ("1080-h264", 5.0), ("1080-hevc", 5.0), ("720-h264", 12.5), ("480-h264", 50.0) })
            foreach (var encoder in new[] { env.Capabilities.H264Encoder!, env.Capabilities.HevcEncoder ?? env.Capabilities.H264Encoder! })
                registry.RecordSpeed(new SpeedKey(env.SignatureOf(encoder).Id, "1080-mpeg2-sdr", rungClass, "plain"), speed);

        var first = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        first["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).Should().Equal("720", "480");
        first["transcode"]!["limitedBy"]!.GetValue<string>().Should().Be("encode");
        var second = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        second["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).Should().Equal("480");

        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(10));
        JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("capacity");

        // Ending a session frees its share: the next create fits again.
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, "/api/media/v1/playback/sessions/" + first["sessionId"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var third = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        third["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).Should().Equal("720", "480");
        foreach (var s in new[] { second, third })
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, "/api/media/v1/playback/sessions/" + s["sessionId"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    [FfmpegFact]
    public async Task A_session_whose_copy_runs_would_not_fit_is_refused_with_reason_busy_until_one_ends()
    {
        await using var h = await SessionHarness.StartAsync();
        // One Direct Stream session's runs fill the master: one single-demux process (two on Windows).
        h.Services.GetRequiredService<PlaybackEngineOptions>().MaxResidentRunsOverride = OperatingSystem.IsWindows() ? 2 : 1;
        var first = h.Movie();
        var second = h.Movie(1);
        await h.UseMediaAsync(first, media.Get("h264.mkv"));
        await h.UseMediaAsync(second, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = first, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("directStream");

        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions",
                                        new { itemId = second, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });
        var text = await refused.Content.ReadAsStringAsync();
        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, text);
        var body = JsonNode.Parse(text)!.AsObject();
        body["error"]!.GetValue<string>().Should().Be("capacity");
        body["reason"]!.GetValue<string>().Should().Be(CapacityReasons.Busy);
        refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(10));

        // Direct Play needs no run: still admitted.
        var direct = await h.CreateAsync(h.Browse.Adult, new { itemId = second, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.Electron });
        direct["method"]!.GetValue<string>().Should().Be("directPlay");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(direct).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var admitted = await h.CreateAsync(h.Browse.Adult, new { itemId = second, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });
        admitted["method"]!.GetValue<string>().Should().Be("directStream", "the ended session's runs no longer count");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(admitted).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>
    ///     A cluster where no producer of HEVC is live (every VideoToolbox node offline) while H.264 encoders have room: admission
    ///     sees no device at all for an HEVC rung. Pinned rungs only (this host encodes too).
    /// </summary>
    private sealed class NoHevcCluster : IPlaybackCapacitySource, IRenditionProducers
    {
        public int HevcAsked;

        public IReadOnlyList<AdmissionDevice> DevicesFor(VideoTranscodeSpec rung, string sourceClass)
        {
            if (rung.VideoCodec != "hevc") return [new AdmissionDevice("cpu-synthetic", 50)];
            Interlocked.Increment(ref HevcAsked);
            return [];
        }

        public bool MayBurnIn(VideoTranscodeSpec rung) => true;

        public bool MayMix(VideoTranscodeSpec rung) => false;

        public IReadOnlyList<string> NodesFor(VideoTranscodeSpec rung) => [];
    }

    [FfmpegFact]
    public async Task With_no_live_producer_of_HEVC_the_1080_class_comes_as_H264_instead_of_being_dropped()
    {
        // The 1080-class rung is not HEVC merely because this host's ffmpeg has an HEVC encoder: with no live producer of HEVC,
        // admission would drop the class (720p at most, limitedBy "encode") while an H.264 client gets 1080p.
        var cluster = new NoHevcCluster();
        await using var h = await SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<IPlaybackCapacitySource>(cluster);
            s.AddSingleton<IRenditionProducers>(cluster);
        });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, subtitleId = "off", profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var top = session["variants"]!.AsArray()[0]!;
        top["quality"]!.GetValue<string>().Should().Be("1080", "the class is kept");
        top["codec"]!.GetValue<string>().Should().Be("h264", "as H.264, which a live encoder makes");
        session["transcode"]!["limitedBy"].Should().BeNull("no budget trimmed it");
        // A host whose ffmpeg has an HEVC encoder (macOS) planned HEVC first, found no device for it and decided again; elsewhere
        // HEVC was never planned.
        if (OperatingSystem.IsMacOS()) cluster.HevcAsked.Should().BeGreaterThan(0, "the HEVC rung was planned and found unplaceable");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /******************************************************************
     *  Every create-time 503 reason on the wire
     ******************************************************************/

    private static async Task<JsonObject> RefusedAsync(SessionHarness h, int movie, object profile)
    {
        var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, startPositionSeconds = 0, profile });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, text);
        var body = JsonNode.Parse(text)!.AsObject();
        body["error"]!.GetValue<string>().Should().Be("capacity");
        response.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().Be(body["retryAfterSeconds"]!.GetValue<int>());
        return body;
    }

    /// <summary> Sets one media server setting through the admin API (any JSON value). </summary>
    private static async Task SetAsync(SessionHarness h, string name, JsonNode value)
    {
        var settings = (await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/settings")))["settings"]!.AsObject();
        settings[name] = value;
        (await h.Browse.Accounts.Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary> A harness whose PIN tokens live <paramref name="pinToken"/> (a renewal extends one only near its end). </summary>
    private async Task<(SessionHarness H, int Movie)> StartWithPinTokensAsync(TimeSpan pinToken, PlaybackSessionOptions? options = null, int maxTokens = 10)
    {
        var h = await SessionHarness.StartAsync(options, s => s.AddSingleton(new PlayerAccountOptions { AccessTokenLifetime = pinToken, MaxAccessTokensPerProfile = maxTokens }));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        return (h, movie);
    }

    [FfmpegFact]
    public async Task A_create_with_no_encoder_online_answers_no_encoder_retry_after_5()
    {
        // Local playback encoding off on a server with no node: no producer can make a rung (the engine's admission, checked before the
        // budgets).
        await using var h = await SessionHarness.StartAsync();
        await SetAsync(h, "playbackLocalEncodingEnabled", false);
        h.Engine.GetAdmission().TranscodeSlots.Should().Be(0);
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var body = await RefusedAsync(h, movie, Profiles.TranscodeOnly);
        body["reason"]!.GetValue<string>().Should().Be("no_encoder", body.ToJsonString());
        body["retryAfterSeconds"]!.GetValue<int>().Should().Be(5);
    }

    [FfmpegFact]
    public async Task A_create_while_the_keyframe_index_builds_are_all_taken_answers_busy_retry_after_5()
    {
        // One pending index build at most, held by a file that never answers (a FIFO nobody writes): the create's own build is refused.
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton(new KeyframeIndexOptions { MaxPendingBuilds = 1 }));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var fifo = Path.Combine(media.NewDirectory("create-fifo"), "pending.mkv");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", [fifo])) await mkfifo!.WaitForExitAsync();
        using var abandon = new CancellationTokenSource();
        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var pending = keyframes.GetAsync(new KeyframeSource(new SourceVersion(424242, 1, 1), fifo, "matroska", "h264", null), abandon.Token);
        await Task.Delay(100);
        pending.IsCompleted.Should().BeFalse("its ffprobe waits for a writer");
        var body = await RefusedAsync(h, movie, Profiles.TranscodeOnly);
        body["reason"]!.GetValue<string>().Should().Be("busy");
        body["retryAfterSeconds"]!.GetValue<int>().Should().Be(5);
        body["message"]!.GetValue<string>().Should().Contain("reading other titles");
        abandon.Cancel();
        try { await pending; } catch (OperationCanceledException) { /* abandoned */ }
    }

    [FfmpegFact]
    public async Task A_create_whose_first_segment_cannot_come_within_the_admission_horizon_answers_busy_retry_after_5()
    {
        // A measured first segment of 25 s (the fake producer, on the engine's test clock): a new session's could not come within the 20 s horizon.
        var fake = new FakeChunkExecutor();
        double clock = 1000;
        var options = new PlaybackEngineOptions { TickInterval = TimeSpan.FromMilliseconds(40), SingleDemuxDirectStream = false, Clock = () => Volatile.Read(ref clock) };
        await using var h = await SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<IChunkExecutor>(fake);
            s.AddSingleton(options);
        });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var first = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var masterUrl = first["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var variant = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal)).Trim();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + variant[..(variant.LastIndexOf('/') + 1)];
        var segment = h.SendAsync(h.Browse.Adult, HttpMethod.Get, root + "0.m4s");
        FakeRun run;
        do run = await fake.NextAsync(TimeSpan.FromSeconds(10));
        while (run.Work.Primary.Kind != RenditionKind.VideoTranscode || run.Work.Start != 0);
        Interlocked.Exchange(ref clock, 1025);
        await run.WriteAsync(0);
        (await segment).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Engine.GetMetrics().Counters.AverageTranscodeFirstSegmentSeconds.Should().Be(25);
        var body = await RefusedAsync(h, movie, Profiles.TranscodeOnly);
        body["reason"]!.GetValue<string>().Should().Be("busy");
        body["retryAfterSeconds"]!.GetValue<int>().Should().Be(5);
        body["message"]!.GetValue<string>().Should().Contain("Every playback encoder is busy");
    }
}
