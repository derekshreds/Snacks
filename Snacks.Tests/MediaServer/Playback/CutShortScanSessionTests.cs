using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Tests.Pipeline;
using Xunit;
using static Snacks.Tests.MediaServer.Playback.EngineTestSupport;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     A packet scan cut short, through real sessions. A scan a session started (an
///     MPEG-TS has no container index, so its first session queues one) and a read cut short keeps nothing, and the next whole
///     scan of that version is kept; a Direct Stream session whose video-byte scan of a Matroska file was cut short plays on
///     the container estimate, and the next session does not scan that version again within
///     <see cref="KeyframeIndexOptions.ScanRetryAfter"/>. The ffprobe stand-in is a bash script around the real one (POSIX only,
///     like every real-ffmpeg suite): it counts the whole-file scans and hands out only their first 40 packet lines, exit 0 —
///     what ffprobe does when a read error stops it.
/// </summary>
[Collection("EnvConfigOverrides")]                    // the session harness sets SNACKS_WORK_DIR (MediaServerTestSupport)
public sealed class CutShortScanSessionTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>();

    /// <summary> The truncating, counting ffprobe stand-in (header reads and the open-GOP head probe pass through untouched). </summary>
    private (string Script, Func<int> Scans) Truncating(string label)
    {
        var directory = media.NewDirectory("cut-session-" + label);
        var count = Path.Combine(directory, "scans");
        var script = Path.Combine(directory, "ffprobe.sh");
        File.WriteAllText(script, "#!/bin/bash\nFFPROBE='" + PlaybackBinaries.FfprobePath.Replace("'", "'\\''", StringComparison.Ordinal) + "'\n"
                                  + "case \"$*\" in *read_intervals*|*stream=index*) exec \"$FFPROBE\" \"$@\" ;; esac\n"
                                  + "\"$FFPROBE\" \"$@\" | head -n 40\necho x >> '" + count.Replace("'", "'\\''", StringComparison.Ordinal) + "'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (script, () => File.Exists(count) ? File.ReadAllLines(count).Length : 0);
    }

    [FfmpegFact]
    public async Task A_scan_a_session_queued_that_a_read_cut_short_keeps_nothing_and_the_next_whole_scan_is_kept()
    {
        // In the live flow the session's create queues the TS's scan and the title's seek-thumbnail job (started for
        // the session) joins it, so the session's path is the main one. While every read is cut short nothing is kept; once a whole
        // scan runs, its index is kept. A version whose packets ended early is not read in full again — by the next
        // session, the queue or a job — until ScanRetryAfter has passed (not on every play, nor five times per job attempt).
        var (script, scans) = Truncating("ts");
        var metadata = media.NewDirectory("cut-session-ts-metadata");
        var options = new KeyframeIndexOptions { MetadataPathOverride = metadata };
        var binaries = new TestPlaybackBinaries { Ffprobe = script };
        await using var h = await SessionHarness.StartAsync(services: s => binaries.For<KeyframeIndexService>(s.AddSingleton(options)));
        var movie = h.Movie();
        var path = media.Get("h264.ts");
        var fileId = await h.UseMediaAsync(movie, path);
        var info = new FileInfo(path);
        var version = new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks);
        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var store = new KeyframeIndexStore(metadata);

        var first = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        first["method"]!.GetValue<string>().Should().Be("transcode", "no index yet: the fixed transcode-only plan");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(first))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitUntilAsync(() => scans() >= 1 && keyframes.ScansInFlight == 0, "the queued scan ran and ended", TimeSpan.FromSeconds(60));
        File.Exists(store.PathOf(version)).Should().BeFalse($"nothing of the {scans()} cut-short scans is kept");
        (await store.LoadAsync(version, CancellationToken.None)).Should().BeNull();

        // The real ffprobe from now on. Within the retry time the next session reads nothing: no scan is queued for the version.
        binaries.Ffprobe = null;
        var cut = scans();
        keyframes.EndedEarly(version).Should().NotBeNull("the version's packets ended early");
        var second = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(second))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        keyframes.EnqueueScan(new KeyframeSource(version, path, "mpegts", "h264")).Should().BeFalse("no session queues another whole-file read meanwhile");
        (keyframes.ScansInFlight, scans(), File.Exists(store.PathOf(version))).Should().Be((0, cut, false));

        // Once the retry time has passed, the next session queues the scan again, and the whole one is kept.
        options.ScanRetryAfter = TimeSpan.Zero;
        var third = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(third))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitUntilAsync(() => File.Exists(store.PathOf(version)), "the next session's scan was kept", TimeSpan.FromSeconds(60));
        (await store.LoadAsync(version, CancellationToken.None))!.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(path));
    }

    [FfmpegFact]
    public async Task A_direct_stream_session_whose_video_byte_scan_was_cut_short_plays_on_the_container_estimate_and_the_next_does_not_scan_again()
    {
        // The session waits for the one-time video-byte scan of a multi-audio Matroska file (Cues positions
        // count every interleaved track). Cut short, the wait answers "no index" (the create does not fail) and the session
        // declares the container bound; the failure is remembered, so the next session plays at once without reading the file.
        var (script, scans) = Truncating("mkv");
        var metadata = media.NewDirectory("cut-session-mkv-metadata");
        await using var h = await SessionHarness.StartAsync(
            new PlaybackSessionOptions { SweepInterval = TimeSpan.FromHours(1), ReplacedRenditionGrace = TimeSpan.FromMilliseconds(300), VideoBytesScanWait = TimeSpan.FromMinutes(2) },
            s => new TestPlaybackBinaries { Ffprobe = script }.For<KeyframeIndexService>(s.AddSingleton(new KeyframeIndexOptions { MetadataPathOverride = metadata })));
        var movie = h.Movie(1);
        var path = media.Get("ds1080multi.mkv");
        await h.UseMediaAsync(movie, path);
        var videoRate = PlaybackTestMedia.ProbeVideoBytes(path) * 8 / PlaybackTestMedia.ProbeDuration(path);

        async Task<long> PlayAsync(string label)
        {
            var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
            session["method"]!.GetValue<string>().Should().Be("directStream", $"{label}: AC-3 is never direct-played");
            // The Original's EXT-X-STREAM-INF row (its URI, on the next line, names the variant second: "<kind>/orig/…").
            var lines = (await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>())).Split('\n');
            var original = Enumerable.Range(0, lines.Length - 1)
                                     .Where(i => lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) && lines[i + 1].Trim().Split('/') is [_, "orig", ..])
                                     .Select(i => lines[i]).Single();
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session))).StatusCode.Should().Be(HttpStatusCode.NoContent);
            return long.Parse(Regex.Match(original, @"[:,]AVERAGE-BANDWIDTH=(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        }

        (await PlayAsync("first")).Should().BeGreaterThan((long)(2 * videoRate), "the Cues estimate counts every interleaved track (an upper bound)");
        scans().Should().Be(1, "the first session waited for the one scan, which was cut short");
        (await PlayAsync("second")).Should().BeGreaterThan((long)(2 * videoRate), "still the container estimate");
        scans().Should().Be(1, "a version whose scan was cut short is not read again within ScanRetryAfter");
    }

    [FfmpegFact]
    public async Task A_file_whose_packet_scan_stopped_short_is_not_said_to_be_waiting_for_its_index()
    {
        // A TS has no container index: its first session waits for the packet scan ("not ready yet"). A stand-in ffprobe hands
        // the scan only its first 40 packet lines (a read cut short): the version then has no index for an hour, which the
        // next session names as such.
        if (OperatingSystem.IsWindows()) return;
        var directory = media.NewDirectory("cut-scan");
        var script = Path.Combine(directory, "ffprobe-cut.sh");
        var ffprobe = Snacks.MediaServer.Playback.Ffmpeg.PlaybackBinaries.FfprobePath;
        File.WriteAllText(script, "#!/bin/bash\ncase \"$*\" in *stream=index*) exec '" + ffprobe + "' \"$@\" ;; esac\n'" + ffprobe + "' \"$@\" | head -n 40\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var h = await SessionHarness.StartAsync(services: s =>
            new TestPlaybackBinaries { Ffprobe = script }.For<KeyframeIndexService>(
                s.AddSingleton(new KeyframeIndexOptions { MetadataPathOverride = media.NewDirectory("cut-scan-metadata") })));
        var movie = h.Movie();
        var fileId = await h.UseMediaAsync(movie, media.Get("h264.ts"));
        var first = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        first["method"]!.GetValue<string>().Should().Be("transcode");
        first["transcode"]!["reason"]!.GetValue<string>().Should().Be("the keyframe index is not ready yet");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(first).TrimEnd('/'));

        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var info = new FileInfo(media.Get("h264.ts"));
        var version = new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks);
        using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            while (!keyframes.ScanFailedLately(version)) await Task.Delay(50, wait.Token);   // the queued scan's own verdict

        var second = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        second["method"]!.GetValue<string>().Should().Be("transcode");
        second["transcode"]!["reason"]!.GetValue<string>().Should().Be("the file's keyframes could not be read to its end");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(second).TrimEnd('/'));
    }
}
