using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Music;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Whole-file music transcodes behind <c>GET /items/{id}/stream</c>: decided by the probed
///     codec against <c>?codecs=</c>; ALAC → FLAC is lossless (decoded PCM identical), WMA/AC-3 → AAC-in-MP4 plays; the
///     cached output is served with Range; concurrent first requests share one ffmpeg run; no <c>codecs</c> → the original.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MusicTranscodeTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private const string PlayerCodecs = "aac,mp3,opus,flac";

    [Theory]
    [InlineData("alac", PlayerCodecs, MusicDelivery.Flac)]
    [InlineData("pcm_s16be", PlayerCodecs, MusicDelivery.Flac)]      // AIFF
    [InlineData("pcm_s24le", PlayerCodecs, MusicDelivery.Flac)]      // WAV
    [InlineData("ape", PlayerCodecs, MusicDelivery.Flac)]
    [InlineData("dsd_lsbf_planar", PlayerCodecs, MusicDelivery.Flac)]
    [InlineData("alac", "aac,mp3", MusicDelivery.Aac)]               // lossless, but the client has no FLAC
    [InlineData("wmav2", PlayerCodecs, MusicDelivery.Aac)]
    [InlineData("ac3", PlayerCodecs, MusicDelivery.Aac)]
    [InlineData("vorbis", PlayerCodecs, MusicDelivery.Aac)]
    [InlineData("flac", PlayerCodecs, MusicDelivery.Original)]
    [InlineData("mp3", PlayerCodecs, MusicDelivery.Original)]
    [InlineData("aac", PlayerCodecs, MusicDelivery.Original)]
    [InlineData("opus", PlayerCodecs, MusicDelivery.Original)]
    [InlineData("alac", "alac,flac", MusicDelivery.Original)]         // the client says it plays ALAC
    [InlineData("alac", null, MusicDelivery.Original)]                // no codecs: the original, as before
    [InlineData(null, PlayerCodecs, MusicDelivery.Original)]          // no probed codec (unreadable file): the original
    [InlineData("", PlayerCodecs, MusicDelivery.Original)]
    public void The_probed_codec_decides_against_what_the_client_plays(string? probed, string? codecs, MusicDelivery expected)
        => MusicTranscodeService.Decide(probed, codecs?.Split(',')).Should().Be(expected);

    private static async Task<HttpResponseMessage> StreamAsync(SessionHarness h, int track, string? codecs, string? range = null, CancellationToken cancellationToken = default)
        => await h.SendAsync(h.Browse.Adult, HttpMethod.Get, $"items/{track}/stream" + (codecs == null ? "" : "?codecs=" + codecs), range: range, cancellationToken: cancellationToken);

    private static string DecodedMd5(string path)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path, "-map", "0:a:0", "-c:a", "pcm_s32le", "-f", "md5", "-" })
            start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
        return output.Trim();
    }

    private static string Probe(string path, string entries)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfprobePath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-select_streams", "a:0", "-show_entries", entries, "-of", "csv=p=0", path }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output.Trim();
    }

    [FfmpegFact]
    public async Task Music_transcodes_are_bounded_and_one_nobody_waits_for_stops()
    {
        // Queued music transcodes must not run to completion after every requester left, unbounded. A stand-in
        // ffmpeg that never finishes shows the bound and the cancellation.
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(media.NewDirectory("slow-music"), "ffmpeg");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexec sleep 30\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var h = await SessionHarness.StartAsync(services: s => new TestPlaybackBinaries { Ffmpeg = script }
                                                                                .For<MusicTranscodeService>(s.AddSingleton(new MusicTranscodeOptions { MaxPending = 1 })));
        var tracks = h.Browse.Catalog.OfType(CatalogItemType.Track).Take(2).Select(t => t.Id).ToList();
        foreach (var track in tracks) await h.UseMediaAsync(track, media.Get("alac.m4a"));
        var music = h.Services.GetRequiredService<MusicTranscodeService>();

        using var abort = new CancellationTokenSource();
        var first = StreamAsync(h, tracks[0], "aac,mp3", cancellationToken: abort.Token);
        await EngineTestSupport.WaitUntilAsync(() => music.Running == 1, "the first transcode runs");
        (await StreamAsync(h, tracks[1], "aac,mp3")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "another track is refused while the queue is full");

        abort.Cancel();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        await EngineTestSupport.WaitUntilAsync(() => music.Running == 0, "the abandoned transcode stopped (its ffmpeg killed)");
    }

    [FfmpegFact]
    public async Task ALAC_becomes_a_bit_exact_FLAC_served_with_ranges_and_made_once_for_concurrent_requests()
    {
        await using var h = await SessionHarness.StartAsync();
        var track = h.Browse.Catalog.OfType(CatalogItemType.Track).First().Id;
        var source = media.Get("alac.m4a");
        await h.UseMediaAsync(track, source);
        var music = h.Services.GetRequiredService<MusicTranscodeService>();

        // Five players ask at once: one ffmpeg run serves them all.
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => StreamAsync(h, track, PlayerCodecs)));
        responses.Should().AllSatisfy(r => r.StatusCode.Should().Be(HttpStatusCode.OK));
        music.Runs.Should().Be(1, "concurrent first requests share one transcode");
        responses[0].Content.Headers.ContentType!.MediaType.Should().Be("audio/flac");
        var flac = await responses[0].Content.ReadAsByteArrayAsync();
        foreach (var other in responses.Skip(1)) (await other.Content.ReadAsByteArrayAsync()).Should().Equal(flac);

        var directory = media.NewDirectory("music");
        var output = Path.Combine(directory, "out.flac");
        await File.WriteAllBytesAsync(output, flac);
        Probe(output, "stream=codec_name").Should().Be("flac");
        DecodedMd5(output).Should().Be(DecodedMd5(source), "ALAC → FLAC keeps every sample");

        // Range on the cached output; a later request reuses it (no new run).
        var range = await StreamAsync(h, track, PlayerCodecs, "bytes=100-299");
        range.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        range.Content.Headers.ContentRange!.ToString().Should().Be($"bytes 100-299/{flac.Length}");
        (await range.Content.ReadAsByteArrayAsync()).Should().Equal(flac[100..300]);
        music.Runs.Should().Be(1);
        (await StreamAsync(h, track, PlayerCodecs, "bytes=99999999-")).StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);

        // No codecs (or a client that plays ALAC): the original, byte for byte.
        var original = await StreamAsync(h, track, null);
        (await original.Content.ReadAsByteArrayAsync()).Should().Equal(await File.ReadAllBytesAsync(source));
        original.Content.Headers.ContentType!.MediaType.Should().Be("audio/mp4");
        (await (await StreamAsync(h, track, "alac,flac")).Content.ReadAsByteArrayAsync()).Should().Equal(await File.ReadAllBytesAsync(source));

        // The output is cached by (fileId, size, mtime) in the transcode cache's music folder.
        Directory.GetFiles(h.Engine.Cache.FilesDirectory(MusicTranscodeService.CacheKind)).Should().ContainSingle(f => f.EndsWith(".flac", StringComparison.Ordinal));
        music.Running.Should().Be(0);
        h.Services.GetRequiredService<PlaybackLeaseRegistry>().IsLeased(source).Should().BeFalse("leases end with the responses");
    }

    [FfmpegFact]
    public async Task Lossy_codecs_the_client_cannot_play_become_a_playable_AAC_in_MP4()
    {
        await using var h = await SessionHarness.StartAsync();
        var tracks = h.Browse.Catalog.OfType(CatalogItemType.Track).Take(2).Select(t => t.Id).ToList();
        var directory = media.NewDirectory("music-lossy");
        foreach (var (track, clip) in tracks.Zip(new[] { "wma.wma", "ac3.mka" }))
        {
            await h.UseMediaAsync(track, media.Get(clip));
            var response = await StreamAsync(h, track, PlayerCodecs);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            response.Content.Headers.ContentType!.MediaType.Should().Be("audio/mp4");
            response.Headers.AcceptRanges.Should().Contain("bytes");
            var bytes = await response.Content.ReadAsByteArrayAsync();
            System.Text.Encoding.ASCII.GetString(bytes, 4, 4).Should().Be("ftyp");
            // +faststart: the movie box comes before the media data.
            var text = System.Text.Encoding.ASCII.GetString(bytes);
            text.IndexOf("moov", StringComparison.Ordinal).Should().BeLessThan(text.IndexOf("mdat", StringComparison.Ordinal));
            var output = Path.Combine(directory, clip + ".m4a");
            await File.WriteAllBytesAsync(output, bytes);
            Probe(output, "stream=codec_name").Should().Be("aac");
            double.Parse(Probe(output, "stream=duration"), System.Globalization.CultureInfo.InvariantCulture).Should().BeApproximately(5, 0.2);
            DecodedMd5(output).Should().NotBeEmpty();
        }
    }
}
