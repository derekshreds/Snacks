using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     <c>GET /api/media-server/sessions</c> shows what the engine does for each session (the admin "Now playing"): the
///     plan, the ladder with each rung's encoder, pipeline, tone mapper, burn-in, device and expected speed, the variant the
///     client fetches, the measured speed of the session's chunks, its admission share, and the budgets with what is reserved.
/// </summary>
[Collection("EnvConfigOverrides")]                    // the session harness sets SNACKS_WORK_DIR (MediaServerTestSupport)
public sealed class AdminSessionViewTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static readonly string[] Bases = ["measured", "benchmark", "default"];

    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    private static async Task<JsonObject> AdminListAsync(SessionHarness h)
        => (await AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/sessions"))).AsObject();

    private static JsonObject Row(JsonObject list, JsonObject session)
        => list["items"]!.AsArray().Single(i => i!["sessionId"]!.GetValue<string>() == session["sessionId"]!.GetValue<string>())!.AsObject();

    [FfmpegFact]
    public async Task The_admin_list_shows_each_sessions_ladder_pipeline_active_rung_measured_speed_and_share()
    {
        await using var h = await SessionHarness.StartAsync();
        var engineMovie = h.Movie();
        await h.UseMediaAsync(engineMovie, media.Get("engine.mkv"));
        var pgsMovie = h.Movie(1);
        await h.UseMediaAsync(pgsMovie, media.Get("pgs.mkv"));

        // A transcode session whose client fetches its rung sequentially and reports progress on it.
        var transcode = await h.CreateAsync(h.Browse.Adult, new { itemId = engineMovie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        transcode["method"]!.GetValue<string>().Should().Be("transcode");
        var rungId = transcode["variants"]!.AsArray()[0]!["id"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, transcode["playbackUrl"]!.GetValue<string>());
        var uri = master.Split('\n').First(l => l.StartsWith("video/" + rungId + "/", StringComparison.Ordinal)).Trim();
        var folder = uri[..uri.LastIndexOf('/')];
        var playlist = await h.TextAsync(h.Browse.Adult, Base(transcode) + uri);
        var segments = playlist.Split('\n').Count(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal));
        segments.Should().BeGreaterThan(6);
        (await h.BytesAsync(h.Browse.Adult, Base(transcode) + folder + "/init.mp4", Retried503.Preparing)).Should().NotBeEmpty();

        // Chunks that write ≥ 2 segments are measured; fetch on until one has finished.
        JsonObject row = null!;
        for (var n = 0; n < segments; n++)
        {
            (await h.BytesAsync(h.Browse.Adult, Base(transcode) + folder + $"/{n}.m4s", Retried503.Preparing)).Should().NotBeEmpty();
            await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(transcode) + "progress", new { positionSeconds = n * 4.0, state = "playing", variantId = rungId });
            row = Row(await AdminListAsync(h), transcode);
            if (row["measuredChunks"]!.GetValue<int>() >= 1) break;
        }

        row["planMode"]!.GetValue<string>().Should().Be("twoLevel");
        row["videoRange"]!.GetValue<string>().Should().Be("SDR");
        row["sourceClass"]!.GetValue<string>().Should().Be("480-h264-sdr");
        row["toneMapper"].Should().BeNull();
        row["burnInSubtitleId"].Should().BeNull();
        row["activeVariantId"]!.GetValue<string>().Should().Be(rungId, "the client fetches that rung");
        row["pipeline"]!.GetValue<string>().Should().Be("plain");
        row["clientState"]!.GetValue<string>().Should().Be("playing");
        row["playhead"]!.GetValue<double>().Should().BeGreaterThanOrEqualTo(0);
        row["measuredChunks"]!.GetValue<int>().Should().BeGreaterThanOrEqualTo(1, "a chunk of the session wrote two segments or more");
        row["measuredSpeed"]!.GetValue<double>().Should().BeGreaterThan(0);
        var variant = row["variants"]!.AsArray().Single()!;
        variant["id"]!.GetValue<string>().Should().Be(rungId);
        var encoder = variant["encoder"]!.GetValue<string>();
        encoder.Should().NotBeNullOrEmpty();
        variant["pipeline"]!.GetValue<string>().Should().Be("plain");
        variant["toneMapper"].Should().BeNull();
        variant["device"]!.GetValue<string>().Should().Be(PlaybackEncoderRegistry.DeviceOf(encoder));
        variant["expectedSpeed"]!.GetValue<double>().Should().BeGreaterThan(0);
        variant["speedBasis"]!.GetValue<string>().Should().BeOneOf(Bases);
        var share = row["reservation"]!;
        share["device"]!.GetValue<string>().Should().Be(PlaybackEncoderRegistry.DeviceOf(encoder));
        share["share"]!.GetValue<double>().Should().BeInRange(0.0001, 1);
        share["egressBitsPerSecond"]!.GetValue<long>().Should().BeGreaterThan(0);

        // The node mix of a session this server produces alone — one producer, this host, on its encoder's device.
        var producers = row["producers"]!.AsArray();
        producers.Should().ContainSingle();
        producers[0]!["producer"]!.GetValue<string>().Should().Be("local");
        producers[0]!["nodeId"].Should().BeNull();
        producers[0]!["encoder"]!.GetValue<string>().Should().Be(encoder);
        producers[0]!["segments"]!.GetValue<int>().Should().BeGreaterThan(0);
        producers[0]!["share"]!.GetValue<double>().Should().Be(1);
        row["mainProducer"]!.GetValue<string>().Should().Be("local");
        row["transcodeNodes"]!.AsArray().Should().BeEmpty("no cluster node may produce it");

        // A burn-in session (PGS selected at create) and a Direct Play one.
        var burn = await h.CreateAsync(h.Browse.Adult, new { itemId = pgsMovie, subtitleId = "e2", profile = Profiles.Electron });
        burn["method"]!.GetValue<string>().Should().Be("transcode");
        var direct = await h.CreateAsync(h.Browse.Adult, new { itemId = pgsMovie, subtitleId = "off", profile = Profiles.Electron });
        direct["method"]!.GetValue<string>().Should().Be("directPlay");

        var list = await AdminListAsync(h);
        list["items"]!.AsArray().Should().HaveCount(3);
        var burned = Row(list, burn);
        burned["burnInSubtitleId"]!.GetValue<string>().Should().Be("e2");
        burned["subtitleId"]!.GetValue<string>().Should().Be("e2");
        burned["pipeline"]!.GetValue<string>().Should().Be("burnin");
        burned["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).Should().Equal(burn["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()));
        burned["variants"]!.AsArray().Should().OnlyContain(v => v!["pipeline"]!.GetValue<string>() == "burnin" && v["burnIn"]!.GetValue<string>() == "e2");
        burned["activeVariantId"]!.GetValue<string>().Should().Be(burn["variants"]!.AsArray()[0]!["id"]!.GetValue<string>(),
            "before any request the engine primes the session's initial rung (quality auto: the top one)");
        burned["transcodeReason"]!.GetValue<string>().Should().Be("image subtitles are burned in");
        var played = Row(list, direct);
        played["method"]!.GetValue<string>().Should().Be("directPlay");
        played["planMode"].Should().BeNull();
        played["pipeline"]!.GetValue<string>().Should().Be("direct");
        played["activeVariantId"]!.GetValue<string>().Should().Be("orig");
        played["variants"]!.AsArray().Single()!["encoder"].Should().BeNull();
        played["reservation"]!["device"].Should().BeNull("a Direct Play holds upload only");
        played["measuredSpeed"].Should().BeNull();
        played["producers"]!.AsArray().Should().BeEmpty("Direct Play transcodes nothing");
        played["mainProducer"].Should().BeNull();
        list["admission"]!["reserved"]!["sessions"]!.GetValue<int>().Should().Be(3);
        list["admission"]!["throughputShare"]!.GetValue<double>().Should().BeInRange(0.01, 1);
        list["engine"]!["sets"]!.AsArray().Should().HaveCount(2, "the transcode and the burn-in session stream");
        // The engine-wide producer tally and the cluster view of a server without nodes.
        list["engine"]!["producers"]!.AsArray().Should().Contain(p => p!["producer"]!.GetValue<string>() == "local" && p["segments"]!.GetValue<long>() > 0);
        var cluster = list["cluster"]!;
        cluster["localEncodingEnabled"]!.GetValue<bool>().Should().BeTrue();
        cluster["nodes"]!.AsArray().Should().BeEmpty();
        cluster["mediaSourceTokens"]!.GetValue<int>().Should().Be(0, "no node reads a source");
        cluster["placedRemote"]!.GetValue<long>().Should().Be(0);

        foreach (var s in new[] { transcode, burn, direct })
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(s).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var after = await AdminListAsync(h);
        after["admission"]!["reserved"]!["sessions"]!.GetValue<int>().Should().Be(0, "ended sessions release their shares");
        await EngineTestSupport.WaitUntilAsync(() => h.Engine.GetMetrics().RunningTranscodeJobs == 0, "every chunk stopped", TimeSpan.FromSeconds(15));
        var settled = await AdminListAsync(h);
        settled["cluster"]!["playbackRows"]!.GetValue<int>().Should().Be(0, "no playback slot stays booked");
        settled["cluster"]!["localRunning"]!.GetValue<int>().Should().Be(0);
    }

    [FfmpegFact]
    public async Task The_admin_list_names_the_tone_mapper_of_an_sdr_session_and_the_range_of_an_hdr_copy()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("pq-patches.mkv"));

        var sdr = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        sdr["method"]!.GetValue<string>().Should().Be("transcode");
        var hdr = await h.CreateAsync(h.Browse.Adult, new
        {
            itemId = movie,
            profile = new
            {
                directPlay = new { containers = Array.Empty<string>(), videoCodecs = Array.Empty<string>(), audioCodecs = Array.Empty<string>() },
                mse = new { videoCodecs = new object[] { new { codec = "h264", maxLevel = 52 }, new { codec = "hevc", maxBitDepth = 10 } }, audioCodecs = new[] { "aac" } },
                hdr = new[] { "hdr10", "hlg" }, maxWidth = 1920, maxHeight = 1080, maxAudioChannels = 2, audioTrackSwitching = true,
            },
        });
        hdr["method"]!.GetValue<string>().Should().Be("directStream");

        var list = await AdminListAsync(h);
        var mapped = Row(list, sdr);
        var mapper = mapped["toneMapper"]!.GetValue<string>();
        mapper.Should().BeOneOf("videotoolbox", "zscale", "libplacebo", "opencl", "tonemapx", "qsv");
        mapped["videoRange"]!.GetValue<string>().Should().Be("SDR");
        mapped["sourceClass"]!.GetValue<string>().Should().Be("480-hevc-hdr");
        mapped["pipeline"]!.GetValue<string>().Should().Be("tonemap-" + mapper);
        mapped["variants"]!.AsArray().Should().OnlyContain(v => v!["toneMapper"]!.GetValue<string>() == mapper && v["pipeline"]!.GetValue<string>() == "tonemap-" + mapper);
        var copy = Row(list, hdr);
        copy["videoRange"]!.GetValue<string>().Should().Be("PQ");
        copy["planMode"]!.GetValue<string>().Should().Be("copy");
        copy["toneMapper"].Should().BeNull();
        copy["pipeline"]!.GetValue<string>().Should().Be("copy");
        copy["variants"]!.AsArray()[0]!["id"]!.GetValue<string>().Should().Be("orig");
        copy["variants"]!.AsArray()[0]!["encoder"].Should().BeNull();

        foreach (var s in new[] { sdr, hdr })
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(s).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
