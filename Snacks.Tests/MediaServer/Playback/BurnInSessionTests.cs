using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Image-subtitle burn-in through the session API: selecting a PGS track at create transcodes every
///     rung with it (its segments show it), PATCH off returns to the previous mode and on again reuses the same burned
///     renditions; the reload after a PATCH starts at the rung the client was playing; forced defaults choose a PGS track.
/// </summary>
[Collection("EnvConfigOverrides")]                    // the session harness sets SNACKS_WORK_DIR (MediaServerTestSupport)
public sealed class BurnInSessionTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    /// <summary> <c>EXT-X-STREAM-INF</c> rows of a master: variant id, URI, BANDWIDTH. </summary>
    private static List<(string Variant, string Uri, long Bandwidth)> Variants(string master)
    {
        var lines = master.Split('\n');
        var rows = new List<(string, string, long)>();
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var bandwidth = long.Parse(Regex.Match(lines[i], @"[:,]BANDWIDTH=(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
            rows.Add((lines[i + 1].Split('/')[1], lines[i + 1].Trim(), bandwidth));
        }
        return rows;
    }

    private static List<string> Lines(string text, string prefix) => text.Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    private static string VideoUri(string master, string variant)
        => master.Split('\n').First(l => l.StartsWith("video/" + variant + "/", StringComparison.Ordinal)).Trim();

    /// <summary>
    ///     These tests are about burn-in, not admission. Admission prices a rung by the encode speed measured on this host —
    ///     refined by every chunk these tests run — and a loaded host can measure the 720p burn-in below 1.43× (70 % of a
    ///     device), so a later PATCH's ladder would shrink to 480 and the test lose the rung it compares. A fixed speed (20×,
    ///     the benchmark seed of a fast encoder) keeps every rung admitted whatever the host's load; admission has its own tests
    ///     (PlaybackAdmissionTests).
    /// </summary>
    private static Task<SessionHarness> StartAsync()
        => SessionHarness.StartAsync(services: s => s.AddSingleton(new Snacks.MediaServer.Playback.Sessions.PlaybackAdmissionController(
            () => new Snacks.MediaServer.Playback.Sessions.AdmissionBudget(0.7, 0, 1L << 40, 160), (_, _, _) => 20.0)));

    [FfmpegFact]
    public async Task A_pgs_track_is_burned_into_every_rung_and_turning_it_off_returns_to_direct_play()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("pgs.mkv"));

        var plain = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "off", profile = Profiles.Electron });
        plain["method"]!.GetValue<string>().Should().Be("directPlay", "MKV H.264 + AAC direct-plays");
        var pgs = plain["subtitleTracks"]!.AsArray().Single(t => t!["imageBased"]!.GetValue<bool>())!;
        pgs["id"]!.GetValue<string>().Should().Be("e2");
        pgs["url"].Should().BeNull();

        // On: a transcode of the whole ladder with the track burned in; the player reloads (the burned id changed).
        var on = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(plain).TrimEnd('/'), new { subtitleId = "e2", positionSeconds = 9 })).Content.ReadAsStringAsync())!.AsObject();
        on["sessionId"]!.GetValue<string>().Should().Be(plain["sessionId"]!.GetValue<string>());
        on["method"]!.GetValue<string>().Should().Be("transcode");
        on["transcode"]!["reason"]!.GetValue<string>().Should().Be("image subtitles are burned in");
        on["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).Should().Equal("720", "480");
        on["subtitleTracks"]!.AsArray().Where(t => t!["selected"]!.GetValue<bool>()).Select(t => t!["id"]!.GetValue<string>()).Should().Equal("e2");
        var master = await h.TextAsync(h.Browse.Adult, on["playbackUrl"]!.GetValue<string>());
        Lines(master, "#EXT-X-STREAM-INF").Should().HaveCount(2);
        var rung = VideoUri(master, "720");
        var playlist = await h.TextAsync(h.Browse.Adult, Base(on) + rung);
        // The segment covering 9 s (event 8–12 s) shows the box; decoded with its init.
        var bounds = new List<double>();
        var at = 0.0;
        foreach (var line in playlist.Split('\n'))
        {
            if (!line.StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
            bounds.Add(at);
            at += double.Parse(line[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture);
        }
        var n = bounds.FindLastIndex(b => b <= 9);
        var folder = rung[..rung.LastIndexOf('/')];
        var dir = media.NewDirectory("burn-session");
        var joined = Path.Combine(dir, "joined.mp4");
        File.WriteAllBytes(joined, (await h.BytesAsync(h.Browse.Adult, Base(on) + folder + "/init.mp4", Retried503.Preparing))
            .Concat(await h.BytesAsync(h.Browse.Adult, Base(on) + folder + $"/{n}.m4s", Retried503.Preparing)).ToArray());
        var frames = ToneMapExecutionTests.GreyFrames(joined);
        var count = frames.Length / (1280 * 720);
        count.Should().BeGreaterThan(0);
        for (var i = 0; i < count; i++)
        {
            var t = bounds[n] + i / 24.0;
            if (t is >= 8 and < 12)
                ToneMapExecutionTests.Mean(frames, 1280, 736, 824, 614, 652, i * 1280 * 720).Should().BeGreaterThan(215, $"the event is burned in at {t:0.000} s");
        }

        // Off: decided again without it — Direct Play, as before.
        var off = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(plain).TrimEnd('/'), new { subtitleId = "off", positionSeconds = 9 })).Content.ReadAsStringAsync())!.AsObject();
        off["method"]!.GetValue<string>().Should().Be("directPlay");
        off["subtitleTracks"]!.AsArray().Should().NotContain(t => t!["selected"]!.GetValue<bool>());

        // On again: the same burned renditions (same keys, the cache serves them), not a plain 720 transcode's.
        var again = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(plain).TrimEnd('/'), new { subtitleId = "e2", positionSeconds = 9 })).Content.ReadAsStringAsync())!.AsObject();
        VideoUri(await h.TextAsync(h.Browse.Adult, again["playbackUrl"]!.GetValue<string>()), "720").Should().Be(rung);
        var burnedLow = VideoUri(master, "480");
        var locked = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(plain).TrimEnd('/'), new { subtitleId = "off", quality = "480", positionSeconds = 9 })).Content.ReadAsStringAsync())!.AsObject();
        locked["method"]!.GetValue<string>().Should().Be("transcode", "a lower quality than the 720p source");
        var plainLow = VideoUri(await h.TextAsync(h.Browse.Adult, locked["playbackUrl"]!.GetValue<string>()), "480");
        plainLow.Split('/')[2].Should().NotBe(burnedLow.Split('/')[2], "the burned track is in the rung's key");

        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(plain).TrimEnd('/'));
        h.Engine.GetMetrics().Counters.JobsFailed.Should().Be(0);
    }

    [FfmpegFact]
    public async Task Turning_burn_in_on_primes_the_rung_the_client_was_playing()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("pgs.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "off", profile = Profiles.TranscodeOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        // The client plays the 480 rung (an ABR down-switch or a lock): its requests make it the engine's active rendition.
        var low = VideoUri(master, "480");
        var lowFolder = low[..low.LastIndexOf('/')];
        await h.BytesAsync(h.Browse.Adult, Base(session) + lowFolder + "/init.mp4", Retried503.Preparing);
        await h.BytesAsync(h.Browse.Adult, Base(session) + lowFolder + "/0.m4s", Retried503.Preparing);

        var on = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { subtitleId = "e2", positionSeconds = 2 })).Content.ReadAsStringAsync())!.AsObject();
        on["method"]!.GetValue<string>().Should().Be("transcode");
        var burned = await h.TextAsync(h.Browse.Adult, on["playbackUrl"]!.GetValue<string>());
        var burnedLow = VideoUri(burned, "480");
        burnedLow.Should().NotBe(low);
        var key = burnedLow.Split('/')[2];
        // The new stream set's active video (primed at open) is the burned 480 rung, not the top of the ladder.
        h.Engine.GetMetrics().Sets.Should().Contain(s => s.ActiveVideo == key, "the reload starts where the client was");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
    }

    [FfmpegFact]
    public async Task A_forced_pgs_track_is_a_default_and_an_xsub_one_never_is()
    {
        await using var h = await StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("pgs.mkv"), file =>
            file.SubtitleStreamsJson = StoredJson.SerializeList(StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson)
                .Select(t => t with { Forced = true }).ToList()));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, "me/preferences", new { subtitleMode = "forced", subtitleLanguage = "eng" })).IsSuccessStatusCode.Should().BeTrue();
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("transcode", "the forced PGS track is chosen and burned in");
        session["subtitleTracks"]!.AsArray().Single(t => t!["selected"]!.GetValue<bool>())!["id"]!.GetValue<string>().Should().Be("e2");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));

        // The same forced track as XSUB (VobSub and DVB burn in): not burnable, so not a default — Direct Play
        // without subtitles.
        var other = h.Movie(1);
        await h.UseMediaAsync(other, media.Get("pgs.mkv"), file =>
            file.SubtitleStreamsJson = StoredJson.SerializeList(StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson)
                .Select(t => t with { Forced = true, Codec = "xsub" }).ToList()));
        var vobsub = await h.CreateAsync(h.Browse.Adult, new { itemId = other, profile = Profiles.Electron });
        vobsub["method"]!.GetValue<string>().Should().Be("directPlay");
        vobsub["subtitleTracks"]!.AsArray().Should().NotContain(t => t!["selected"]!.GetValue<bool>());
        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "playback/sessions", new { itemId = other, subtitleId = "e2", profile = Profiles.Electron });
        refused.StatusCode.Should().Be((HttpStatusCode)422);
        JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("subtitle_burnin_unavailable");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(vobsub).TrimEnd('/'));
    }

    /// <summary> A cluster whose producers burn no subtitle in (nodes of an earlier build, local encoding off). </summary>
    private sealed class NoBurnInCluster : IPlaybackCapacitySource, IRenditionProducers
    {
        public IReadOnlyList<AdmissionDevice> DevicesFor(VideoTranscodeSpec rung, string sourceClass)
            => rung.BurnIn != null ? [] : [new AdmissionDevice("cpu-synthetic", 50)];

        public bool MayBurnIn(VideoTranscodeSpec rung) => rung.BurnIn == null;

        public bool MayMix(VideoTranscodeSpec rung) => false;

        public IReadOnlyList<string> NodesFor(VideoTranscodeSpec rung) => [];
    }

    [FfmpegFact]
    public async Task An_image_subtitle_no_producer_can_burn_in_is_dropped_as_a_default_and_refused_when_selected()
    {
        // A master newer than every node (local encoding off): no producer burns VobSub, so admission finds no device for any burned
        // rung. A 503 capacity reason "busy" on every attempt would make the default track under "subtitles always" leave the title
        // unplayable; instead a default track is dropped (the title plays without it) and an explicit one gets 422
        // subtitle_burnin_unavailable, as for a format nobody can burn.
        var cluster = new NoBurnInCluster();
        await using var h = await SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<IPlaybackCapacitySource>(cluster);
            s.AddSingleton<IRenditionProducers>(cluster);
        });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("vobsub.mkv"));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, "me/preferences", new { subtitleMode = "always", subtitleLanguage = "eng" })).IsSuccessStatusCode.Should().BeTrue();

        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("directStream", "the default VobSub track is dropped: the copy plays without it");
        session["subtitleTracks"]!.AsArray().Should().NotContain(t => t!["selected"]!.GetValue<bool>(), "no track is burned in");

        var explicitly = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly });
        explicitly.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "not 503 busy: no retry can help");
        JsonNode.Parse(await explicitly.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be(UnplayableReasons.SubtitleBurnInUnavailable);

        // A PATCH to the track is refused too, and the session plays on unchanged.
        var patch = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { subtitleId = "e2", positionSeconds = 1 });
        patch.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await patch.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be(UnplayableReasons.SubtitleBurnInUnavailable);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, session["playbackUrl"]!.GetValue<string>())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>
    ///     Producers burn the subtitle in below the top rung only — the top burned rung has no device and no configured producer,
    ///     the lower ones have both. Only every burned rung without one is "nobody burns this"; one placeable rung is a budget trim.
    /// </summary>
    private sealed class TopRungNoBurnInCluster : IPlaybackCapacitySource, IRenditionProducers
    {
        public int Top { get; set; }

        private bool Burns(VideoTranscodeSpec rung) => rung.BurnIn == null || rung.Height < Top;

        public IReadOnlyList<AdmissionDevice> DevicesFor(VideoTranscodeSpec rung, string sourceClass)
            => Burns(rung) ? [new AdmissionDevice("cpu-synthetic", 50)] : [];

        public bool MayBurnIn(VideoTranscodeSpec rung) => Burns(rung);

        public bool MayMix(VideoTranscodeSpec rung) => false;

        public IReadOnlyList<string> NodesFor(VideoTranscodeSpec rung) => [];
    }

    [FfmpegFact]
    public async Task An_image_subtitle_burned_by_some_rungs_trims_the_ladder_instead_of_being_refused()
    {
        var cluster = new TopRungNoBurnInCluster();
        await using var h = await SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<IPlaybackCapacitySource>(cluster);
            s.AddSingleton<IRenditionProducers>(cluster);
        });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("vobsub.mkv"));
        // The ladder the burned track gets when every rung can be made.
        cluster.Top = int.MaxValue;
        var full = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly });
        full["method"]!.GetValue<string>().Should().Be("transcode");
        var ladder = full["variants"]!.AsArray().Select(v => v!["quality"]!.GetValue<string>()).ToList();
        ladder.Should().HaveCountGreaterThan(1, "the burned track is burned into every rung of a ladder");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(full).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // No producer burns the top rung: admitted with the rest (limitedBy "encode"), the track still burned in — not 422.
        cluster.Top = int.Parse(ladder[0], System.Globalization.CultureInfo.InvariantCulture);
        var trimmed = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly });
        trimmed["method"]!.GetValue<string>().Should().Be("transcode");
        trimmed["variants"]!.AsArray().Select(v => v!["quality"]!.GetValue<string>()).Should().Equal(ladder.Skip(1), "only the top rung is dropped");
        trimmed["transcode"]!["limitedBy"]!.GetValue<string>().Should().Be("encode");
        trimmed["subtitleTracks"]!.AsArray().Single(t => t!["selected"]!.GetValue<bool>())!["id"]!.GetValue<string>().Should().Be("e2");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(trimmed).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_vobsub_track_whose_only_burner_cools_down_is_retried_with_503_not_refused_for_the_session()
    {
        // Local encoding off; an old-build node (it burns PGS only) is ready, and the one node that burns VobSub cools down after a
        // failed chunk. "No device now" is not "nobody burns this": a 422 subtitle_burnin_unavailable would make the player turn
        // subtitles off for the session (an explicit VobSub track), and a default one would be dropped for the whole session. A
        // cooling node is back in 30 s: 503 capacity "busy" with Retry-After; once it is usable the same request plays; with the old
        // node alone the 422 stands.
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(media.NewDirectory("cooling-burner-cluster")) { LocalEnabled = false };
        var encoders = new[] { Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264),
                               Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.VideoToolboxH264) };
        cluster.AddNode("node-old", encoders, tweak: a => a.BurnInFormats = ["pgs"]);
        cluster.AddNode("node-burner", encoders, tweak: a => a.BurnInFormats = ["pgs", "vobsub", "dvb"]);
        // The burner fails a VobSub chunk: 30 s of cool-down.
        var vobsubRung = Snacks.Tests.MediaServer.Realtime.PlacementCluster.Rung1080(PlaybackEncoders.Libx264) with
        {
            BurnIn = new BurnInSubtitle { Id = "e2", Format = BurnInFormat.VobSub, StreamIndex = 2 },
        };
        var placed = cluster.Place(Snacks.Tests.MediaServer.Realtime.PlacementCluster.Open(vobsubRung)).Placement!;
        placed.NodeId.Should().Be("node-burner", "the only node that burns VobSub");
        cluster.Placement.Failed(placed);
        cluster.Placement.Release(placed);

        await using var h = await SessionHarness.StartAsync(services: s =>
        {
            s.AddSingleton<IPlaybackCapacitySource>(cluster.Placement);
            s.AddSingleton<IRenditionProducers>(cluster.Placement);
        });
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("vobsub.mkv"));
        async Task Busy(object body, string because)
        {
            var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions", body);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, because + ": " + text);
            var error = JsonNode.Parse(text)!.AsObject();
            error["error"]!.GetValue<string>().Should().Be("capacity");
            error["reason"]!.GetValue<string>().Should().Be(CapacityReasons.Busy);
            response.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.Zero);
        }
        await Busy(new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly }, "an explicit VobSub track while its burner cools down");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, "me/preferences", new { subtitleMode = "always", subtitleLanguage = "eng" })).IsSuccessStatusCode.Should().BeTrue();
        await Busy(new { itemId = movie, profile = Profiles.MseOnly }, "a default VobSub track is not dropped for a cool-down");

        // A suspect burner (the liveness probe's flag) is the same passing state.
        cluster.Nodes.Set(cluster.Nodes.Nodes.Single(n => n.NodeId == "node-burner") with { Suspect = true });
        await Busy(new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly }, "an explicit VobSub track while its burner is suspect");
        // So is a burner restarting (self-testing again after its cool-down).
        cluster.Now += TimeSpan.FromSeconds(31);
        cluster.AddNode("node-old", encoders, tweak: a => a.BurnInFormats = ["pgs"]);
        cluster.AddNode("node-burner", encoders, tweak: a => { a.BurnInFormats = ["pgs", "vobsub", "dvb"]; a.State = "testing"; });
        await Busy(new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly }, "an explicit VobSub track while its burner self-tests");

        // The node is ready again: the same request plays with the track burned in.
        cluster.AddNode("node-old", encoders, tweak: a => a.BurnInFormats = ["pgs"]);
        cluster.AddNode("node-burner", encoders, tweak: a => a.BurnInFormats = ["pgs", "vobsub", "dvb"]);
        var played = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly });
        played["method"]!.GetValue<string>().Should().Be("transcode");
        played["subtitleTracks"]!.AsArray().Single(t => t!["selected"]!.GetValue<bool>())!["id"]!.GetValue<string>().Should().Be("e2");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(played).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // With the old-build node alone nobody can burn VobSub: the explicit track is refused, the default one dropped.
        cluster.Nodes.Remove("node-burner");
        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, subtitleId = "e2", profile = Profiles.MseOnly });
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be(UnplayableReasons.SubtitleBurnInUnavailable);
        var dropped = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.MseOnly });
        dropped["subtitleTracks"]!.AsArray().Should().NotContain(t => t!["selected"]!.GetValue<bool>());
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(dropped).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /******************************************************************
     *  VobSub and DVB through the session API
     ******************************************************************/

    [FfmpegFact]
    public async Task A_vobsub_track_is_a_default_like_pgs_and_is_burned_into_the_segments_and_a_dvb_track_can_be_selected()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("vobsub.mkv"));
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Put, "me/preferences", new { subtitleMode = "always", subtitleLanguage = "eng" })).IsSuccessStatusCode.Should().BeTrue();

        // The preferences choose the English VobSub track, and it is burned in.
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("transcode");
        session["transcode"]!["reason"]!.GetValue<string>().Should().Be("image subtitles are burned in");
        var track = session["subtitleTracks"]!.AsArray().Single(t => t!["selected"]!.GetValue<bool>())!;
        track["id"]!.GetValue<string>().Should().Be("e2");
        track["label"]!.GetValue<string>().Should().EndWith("(VobSub)");
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var rung = master.Split('\n').First(l => l.StartsWith("video/720/", StringComparison.Ordinal)).Trim();
        var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + rung);
        var bounds = new List<double>();
        var at = 0.0;
        foreach (var line in playlist.Split('\n'))
        {
            if (!line.StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
            bounds.Add(at);
            at += double.Parse(line[8..].TrimEnd(','), CultureInfo.InvariantCulture);
        }
        var n = bounds.FindLastIndex(b => b <= 9);
        var folder = rung[..rung.LastIndexOf('/')];
        var joined = Path.Combine(media.NewDirectory("vobsub-session"), "joined.mp4");
        File.WriteAllBytes(joined, (await h.BytesAsync(h.Browse.Adult, Base(session) + folder + "/init.mp4", Retried503.Preparing))
            .Concat(await h.BytesAsync(h.Browse.Adult, Base(session) + folder + $"/{n}.m4s", Retried503.Preparing)).ToArray());
        var frames = ToneMapExecutionTests.GreyFrames(joined);
        var count = frames.Length / (1280 * 720);
        count.Should().BeGreaterThan(0);
        var drawn = 0;
        for (var i = 0; i < count; i++)
        {
            var t = bounds[n] + i / 24.0;
            if (t is < 8.05 or >= 11.95) continue;
            ToneMapExecutionTests.Mean(frames, 1280, 736, 824, 614, 652, i * 1280 * 720).Should().BeGreaterThan(200, $"the event is burned in at {t:0.000} s");
            drawn++;
        }
        drawn.Should().BeGreaterThan(0, "the segment covers part of the 8–12 s event");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));

        // DVB: selecting it at create burns it in; PATCH off returns to Direct Play (no 422 either way).
        var other = h.Movie(1);
        await h.UseMediaAsync(other, media.Get("dvbsub.mkv"));
        var dvb = await h.CreateAsync(h.Browse.Adult, new { itemId = other, subtitleId = "e2", profile = Profiles.Electron });
        dvb["method"]!.GetValue<string>().Should().Be("transcode");
        dvb["subtitleTracks"]!.AsArray().Single(t => t!["selected"]!.GetValue<bool>())!["label"]!.GetValue<string>().Should().EndWith("(DVB)");
        var off = JsonNode.Parse(await (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(dvb).TrimEnd('/'), new { subtitleId = "off", positionSeconds = 3 }))
                                     .Content.ReadAsStringAsync())!.AsObject();
        off["method"]!.GetValue<string>().Should().Be("directPlay");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(dvb).TrimEnd('/'));
        h.Engine.GetMetrics().Counters.JobsFailed.Should().Be(0);
    }

    private static async Task<JsonObject> BodyAsync(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

    /// <summary> pgs.mkv copied next to a malformed (END without a composition) and an empty <c>.sup</c> sidecar. </summary>
    private (string Video, Action<LibraryFile> Adjust) WithBrokenSidecars()
    {
        var folder = media.NewDirectory("broken-sup");
        var video = Path.Combine(folder, "Broken Subs.mkv");
        File.Copy(media.Get("pgs.mkv"), video);
        File.WriteAllBytes(Path.Combine(folder, "Broken Subs.ger.sup"), PgsTestFiles.SegmentTicks(90_000, Snacks.MediaServer.Playback.Subtitles.PgsDisplaySets.EndSegment, []));
        File.WriteAllBytes(Path.Combine(folder, "Broken Subs.fre.sup"), []);
        return (video, file =>
        {
            var tracks = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson).ToList();
            tracks.Add(new StoredSubtitleStream { Id = "xger", Source = "sidecar", File = "Broken Subs.ger.sup", Codec = "sup", Language = "ger", ImageBased = true });
            tracks.Add(new StoredSubtitleStream { Id = "xfre", Source = "sidecar", File = "Broken Subs.fre.sup", Codec = "sup", Language = "fre", ImageBased = true, Forced = true, Default = true });
            file.SubtitleStreamsJson = JsonSerializer.Serialize(tracks, StoredJson.Options);
        });
    }

    [FfmpegFact]
    public async Task An_image_subtitle_that_cannot_be_burned_in_is_refused_when_selected_and_the_session_is_unchanged()
    {
        // A PATCH to a malformed PGS track must not answer 200 transcode and then every segment 503 capacity forever.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        var (video, adjust) = WithBrokenSidecars();
        await h.UseMediaAsync(movie, video, adjust);
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "off", profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directPlay");

        foreach (var id in new[] { "xger", "xfre" })
        {
            var patch = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { subtitleId = id, positionSeconds = 3 });
            patch.StatusCode.Should().Be((HttpStatusCode)422, $"{id} cannot be burned in");
            (await BodyAsync(patch))["error"]!.GetValue<string>().Should().Be("subtitle_burnin_unavailable");
        }
        var progress = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, Base(session) + "progress", new { positionSeconds = 3, state = "playing" });
        progress.StatusCode.Should().Be(HttpStatusCode.OK, "the session plays on as it was");

        // A create that asks for one is refused; a default that chose one (the forced French track) plays without it.
        var refused = await h.SendAsync(h.Browse.Adult, HttpMethod.Post, "/api/media/v1/playback/sessions", new { itemId = movie, subtitleId = "xger", profile = Profiles.Electron });
        refused.StatusCode.Should().Be((HttpStatusCode)422);
        var defaulted = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        defaulted["subtitleTracks"]!.AsArray().Should().NotContain(t => t!["selected"]!.GetValue<bool>() && t["imageBased"]!.GetValue<bool>(),
            "a broken default is dropped, not burned");
    }

    /// <summary> An executor whose every run reports what <c>LocalChunkExecutor</c> reports for a <c>BurnInUnavailableException</c>. </summary>
    private sealed class UnburnableExecutor : IChunkExecutor
    {
        private int _runs;

        public string Name => "unburnable";

        public int Runs => Volatile.Read(ref _runs);

        public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            return Task.FromResult(ChunkOutcome.Unavailable("The subtitle track cannot be burned in: test", 1));
        }
    }

    // The segments and inits of a burn-in rendition the engine marks unavailable answer a terminal 422 on every try.
    [FfmpegFact]
    public async Task The_segments_and_inits_of_a_rendition_whose_subtitle_cannot_be_burned_in_answer_422_every_time()
    {
        // The controller's Unavailable branch is pinned here: without it these routes would answer 503 capacity, which a player
        // retries for ever.
        var executor = new UnburnableExecutor();
        await using var h = await SessionHarness.StartAsync(services: s => s.AddSingleton<IChunkExecutor>(executor));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("pgs.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, subtitleId = "e2", profile = Profiles.TranscodeOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode", "a burned-in image subtitle forces a transcode");
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var rendition = masterUrl[..(masterUrl.LastIndexOf('/') + 1)] + Variants(master)[0].Uri[..(Variants(master)[0].Uri.LastIndexOf('/') + 1)];

        foreach (var attempt in new[] { "first", "again" })
        foreach (var route in new[] { "0.m4s", "init.mp4", "init/0.mp4", "1.m4s", "init/1.mp4" })
        {
            var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, rendition + route);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be((HttpStatusCode)422, $"{attempt} GET {route}: {body}");
            JsonNode.Parse(body)!["error"]!.GetValue<string>().Should().Be("subtitle_burnin_unavailable", route);
            response.Headers.RetryAfter.Should().BeNull($"{route}: terminal, nothing to retry");
        }
        executor.Runs.Should().BeGreaterThan(0, "the engine ran this executor (the test's, not the local one)");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
