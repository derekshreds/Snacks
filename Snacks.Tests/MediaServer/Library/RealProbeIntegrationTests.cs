using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     The real probe path (<see cref="FfprobeMediaProbe"/> over the transcoder's <see cref="FfprobeService"/>)
///     on tiny generated media. Skipped cleanly when ffmpeg/ffprobe are not on PATH (<see cref="FfmpegFactAttribute"/>,
///     <c>FFMPEG_PATH</c>/<c>FFPROBE_PATH</c> honoured).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class RealProbeIntegrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("snacks-realprobe-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Generate(string name, params string[] args)
    {
        var path = Path.Combine(_dir, name);
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-y", .. args, path]);
        return path;
    }

    [FfmpegFact]
    public async Task Ffprobe_facts_chapters_and_streams_map_from_a_real_matroska_file()
    {
        var chapters = Path.Combine(_dir, "chapters.txt");
        await File.WriteAllTextAsync(chapters, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=Intro\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=1000\nEND=2000\ntitle=Credits\n");
        var path = Generate("clip.mkv",
            "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
            "-f", "ffmetadata", "-i", chapters,
            "-map", "0:v", "-map", "1:a", "-map_metadata", "2", "-map_chapters", "2",
            "-vf", "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc",
            "-c:v", "libx265", "-x265-params", "log-level=error",
            "-c:a", "aac", "-metadata:s:a:0", "language=eng");

        var probe = new FfprobeMediaProbe(new FfprobeService());
        var outcome = await probe.ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);

        outcome.Error.Should().BeNull();
        var facts = outcome.Facts!;
        facts.Container.Should().Be("matroska");
        facts.DurationSeconds.Should().BeApproximately(2, 0.2);
        (facts.VideoCodec, facts.Width, facts.Height, facts.BitDepth, facts.FrameRate).Should().Be(("hevc", 320, 240, 10, 25.0));
        facts.ColorTransfer.Should().Be("smpte2084");
        facts.HdrFormat.Should().Be(HdrFormat.Hdr10, "PQ without HDR10+ frame metadata or a Dolby Vision record");
        facts.AudioStreams.Should().ContainSingle(a => a.Codec == "aac" && a.Language == "eng");
        facts.Chapters.Select(c => c.Title).Should().Equal("Intro", "Credits");
        facts.Chapters[1].Start.Should().BeApproximately(1.0, 0.01);
    }

    [FfmpegFact]
    public async Task Tagged_audio_and_a_missing_file_map_through_the_real_probe()
    {
        var path = Generate("song.flac",
            "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=44100:duration=1",
            "-metadata", "title=Probe Song", "-metadata", "artist=Probe Band", "-metadata", "album=Probe Album",
            "-metadata", "track=2/9", "-metadata", "date=2019-04-01", "-c:a", "flac");

        var probe = new FfprobeMediaProbe(new FfprobeService());
        var outcome = await probe.ProbeAsync(path, LibraryFileKind.Audio, CancellationToken.None);
        outcome.Facts!.Container.Should().Be("flac");
        var tags = outcome.Facts.MusicTags!;
        (tags.Title, tags.Album, tags.Track, tags.TrackTotal, tags.Year).Should().Be(("Probe Song", "Probe Album", 2, 9, 2019));
        tags.Artists.Should().Equal("Probe Band");

        var missing = await probe.ProbeAsync(Path.Combine(_dir, "nope.flac"), LibraryFileKind.Audio, CancellationToken.None);
        missing.Succeeded.Should().BeFalse();
        missing.Error.Should().Be("file not found");
    }

    [FfmpegFact]
    public async Task A_real_scan_probes_and_catalogs_generated_media()
    {
        using var h = new RealProbeHarness();
        var library = await h.Inner.CreateLibraryAsync(LibraryKind.Video);
        var target = h.Inner.PathOf("Real Clip (2024)/Real Clip (2024).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        FfmpegTestSupport.Run("-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=24:duration=1",
                              "-c:v", "libx265", "-x265-params", "log-level=error", target);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));

        await h.Inner.ScanAndProbeAsync(library);

        var file = await h.Inner.FileAsync("Real Clip (2024)/Real Clip (2024).mkv");
        (file.VideoCodec, file.Width, file.ProbeError).Should().Be(("hevc", 160, (string?)null));
        var movie = (await h.Inner.ItemsAsync(CatalogItemType.Movie)).Single();
        (movie.Title, movie.DefaultFileId).Should().Be(("Real Clip", file.Id));
        movie.DurationSeconds.Should().BeApproximately(1, 0.2);
    }

    /// <summary> <see cref="LibraryHarness"/> with the real ffprobe instead of the fake. </summary>
    private sealed class RealProbeHarness : IDisposable
    {
        public RealProbeHarness()
        {
            Inner = new LibraryHarness();
            var real = new FfprobeMediaProbe(new FfprobeService());
            // Swap the probe the scanner and probe service were built with.
            Inner.Probe.Delegate = real;
        }

        public LibraryHarness Inner { get; }

        public void Dispose() => Inner.Dispose();
    }

    [FfmpegFact]
    public async Task A_real_matroska_whose_subtitle_runs_ten_hours_probes_at_its_pictures_length()
    {
        var directory = Directory.CreateTempSubdirectory("snacks-long-cue-probe-").FullName;
        try
        {
            var path = ProbeTestMedia.LongCueMkv(directory);
            var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
            probe.Facts!.DurationSeconds.Should().BeInRange(29.9, 30.2, "the 10-hour subtitle cue no longer sets the title's length");
            probe.Facts.Bitrate.Should().BeGreaterThan(50_000);
            probe.Facts.EmbeddedSubtitles.Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
