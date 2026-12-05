using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary> WebVTT cleanup and the default subtitle choice (pure). </summary>
public sealed class SubtitleRulesTests
{
    [Fact]
    public void The_sanitizer_keeps_timing_and_basic_markup_and_drops_what_webvtt_cannot_show()
    {
        const string input = "WEBVTT\r\n\r\n00:02.400 --> 00:04.400\r\n<b>Bold</b> and <i>italic</i>\r\nsecond line\r\n\r\n"
                           + "00:05.400 --> 00:07.400\n{\\an8}<font color=\"#ff0000\">A sign</font>\n\n"
                           + "00:06.400 --> 00:07.900\nm 0 0 l 100 0 100 100 0 100\n\n"
                           + "00:08.400 --> 00:09.400\nFade <tag> & co --> next &amp; done\n\n"
                           + "NOTE a comment\n\n00:10.000 --> 00:11.000\n   \n";
        var output = WebVttSanitizer.Sanitize(input);
        output.Should().Be("WEBVTT\n\n"
                         + "00:02.400 --> 00:04.400\n<b>Bold</b> and <i>italic</i>\nsecond line\n\n"
                         + "00:05.400 --> 00:07.400\nA sign\n\n"
                         + "00:08.400 --> 00:09.400\nFade &lt;tag> &amp; co -> next &amp; done\n");
    }

    [Theory]
    [InlineData("never",   "eng", "eng", null)]
    [InlineData("foreign", "eng", "eng", "e5")]   // own language: forced only
    [InlineData("foreign", "eng", "fre", "e3")]   // foreign audio: full English track
    [InlineData("always",  "eng", "eng", "e3")]
    [InlineData("forced",  "eng", "fre", "e5")]
    [InlineData("foreign", "ger", "eng", null)]   // no German track
    [InlineData("always",  null,  "eng", "e3")]   // no subtitle language → audio-language preference (eng)
    public void Defaults_follow_the_preferences(string mode, string? subtitleLanguage, string audio, string? expected)
    {
        var tracks = new List<StoredSubtitleStream>
        {
            new() { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip", Language = "eng" },
            new() { Id = "e4", Source = "embedded", Index = 4, Codec = "subrip", Language = "en", HearingImpaired = true },
            new() { Id = "e5", Source = "embedded", Index = 5, Codec = "ass", Language = "eng", Forced = true },
            new() { Id = "e6", Source = "embedded", Index = 6, Codec = "hdmv_pgs_subtitle", Language = "ger", ImageBased = true },
            new() { Id = "e7", Source = "embedded", Index = 7, Codec = "subrip", Language = "fre" },
        };
        SubtitleDefaults.Choose(tracks, audio, subtitleLanguage, "eng", mode).Should().Be(expected);
    }

    [Theory]
    [InlineData("regular", "always",  "eng", "e3")]   // regular first
    [InlineData("sdh",     "always",  "eng", "e4")]   // SDH first
    [InlineData("forced",  "always",  "eng", "e5")]   // forced first
    [InlineData("sdh",     "foreign", "fre", "e4")]   // foreign audio: a full track, SDH first
    [InlineData("forced",  "foreign", "fre", "e5")]
    [InlineData("sdh",     "foreign", "eng", "e5")]   // own language: still only the forced track
    [InlineData(null,      "always",  "eng", "e3")]   // no preference: regular
    [InlineData("loud",    "always",  "eng", "e3")]   // unknown: regular
    public void The_preferred_type_is_picked_first_in_the_wanted_language(string? type, string mode, string audio, string expected)
    {
        var tracks = new List<StoredSubtitleStream>
        {
            new() { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip", Language = "eng" },
            new() { Id = "e4", Source = "embedded", Index = 4, Codec = "subrip", Language = "en", HearingImpaired = true },
            new() { Id = "e5", Source = "embedded", Index = 5, Codec = "ass", Language = "eng", Forced = true },
            new() { Id = "e7", Source = "embedded", Index = 7, Codec = "subrip", Language = "fre", HearingImpaired = true },
        };
        SubtitleDefaults.Choose(tracks, audio, "eng", null, mode, type: type).Should().Be(expected);
    }

    [Theory]
    [InlineData("sdh",     "e3")]   // no SDH in English: regular, then forced
    [InlineData("forced",  "e3")]   // no forced in English: regular first
    [InlineData("regular", "e3")]
    public void A_missing_type_falls_back_through_the_others_in_the_wanted_language(string type, string expected)
    {
        var tracks = new List<StoredSubtitleStream>
        {
            new() { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip", Language = "eng" },
            new() { Id = "e8", Source = "embedded", Index = 8, Codec = "subrip", Language = "fre", HearingImpaired = true },
            new() { Id = "e9", Source = "embedded", Index = 9, Codec = "subrip", Language = "fre", Forced = true },
        };
        SubtitleDefaults.Choose(tracks, "jpn", "eng", null, "always", type: type).Should().Be(expected, "the wanted language before any other");
        var onlyForced = new List<StoredSubtitleStream> { new() { Id = "e5", Source = "embedded", Index = 5, Codec = "subrip", Language = "eng", Forced = true } };
        SubtitleDefaults.Choose(onlyForced, "jpn", "eng", null, "always", type: type).Should().Be("e5", "the last kind left in the wanted language");
    }

    [Theory]
    [InlineData("forced")]
    [InlineData("always")]
    [InlineData("foreign")]
    public void A_wanted_language_without_a_track_means_none_never_another_language(string mode)
    {
        // Japanese audio, English wanted; the file has only Japanese and French tracks (a forced Japanese one among them).
        var tracks = new List<StoredSubtitleStream>
        {
            new() { Id = "j1", Source = "embedded", Index = 1, Codec = "subrip", Language = "jpn" },
            new() { Id = "j2", Source = "embedded", Index = 2, Codec = "subrip", Language = "jpn", Forced = true, Default = true },
            new() { Id = "f3", Source = "embedded", Index = 3, Codec = "subrip", Language = "fre", Default = true },
        };
        foreach (var type in new[] { "regular", "sdh", "forced" })
            SubtitleDefaults.Choose(tracks, "jpn", "eng", null, mode, type: type).Should().BeNull($"{mode}, {type}: no English track");
    }

    [Theory]
    [InlineData("foreign", "eng", null)]          // own language: only a forced track would show, and none may
    [InlineData("foreign", "fre", "e3")]          // foreign audio: the full English track, as with forced allowed
    [InlineData("forced",  "fre", null)]          // forced only, none allowed: none
    [InlineData("always",  "eng", "e3")]
    public void With_forced_tracks_kept_out_of_automatic_picks_none_is_ever_chosen(string mode, string audio, string? expected)
    {
        var tracks = new List<StoredSubtitleStream>
        {
            new() { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip", Language = "eng" },
            new() { Id = "e5", Source = "embedded", Index = 5, Codec = "subrip", Language = "eng", Forced = true, Default = true },
            new() { Id = "e6", Codec = "hdmv_pgs_subtitle", Language = "eng", Forced = true, ImageBased = true },
        };
        SubtitleDefaults.Choose(tracks, audio, "eng", null, mode, allowImageBased: true, allowForced: false).Should().Be(expected);
        // The preferred kind "forced" stands aside: the other kinds in the language, never a forced one.
        SubtitleDefaults.Choose(tracks, "fre", "eng", null, "always", allowImageBased: true, type: "forced", allowForced: false).Should().Be("e3");
        // A language with only forced tracks (a burn-in PGS among them): none, not a transcode.
        var onlyForced = tracks.Where(t => t.Forced).ToList();
        foreach (var type in new[] { "regular", "sdh", "forced" })
            SubtitleDefaults.Choose(onlyForced, "fre", "eng", null, "always", allowImageBased: true, type: type, allowForced: false).Should().BeNull(type);
        // Allowed (the default), the same forced track as before.
        SubtitleDefaults.Choose(tracks, "eng", "eng", null, "foreign", allowImageBased: true).Should().Be("e5");
    }

    [Fact]
    public void With_no_language_set_the_audio_s_language_is_the_only_one_never_the_file_s_default_in_another()
    {
        var tracks = new List<StoredSubtitleStream>
        {
            new() { Id = "f3", Source = "embedded", Index = 3, Codec = "subrip", Language = "fre", Default = true },
            new() { Id = "e4", Source = "embedded", Index = 4, Codec = "subrip", Language = "eng" },
        };
        SubtitleDefaults.Choose(tracks, "eng", null, null, "always").Should().Be("e4", "English audio plays: English");
        SubtitleDefaults.Choose(tracks, "jpn", null, null, "always").Should().BeNull("Japanese audio, no Japanese track: none, not the French default");
    }

    [Fact]
    public void Image_tracks_are_never_a_default_in_A5a()
    {
        var tracks = new List<StoredSubtitleStream> { new() { Id = "e6", Codec = "hdmv_pgs_subtitle", Language = "eng", ImageBased = true } };
        SubtitleDefaults.Choose(tracks, "fre", "eng", null, "always").Should().BeNull();
        SubtitleDefaults.Choose(tracks, "fre", "eng", null, "always", allowImageBased: true).Should().Be("e6");
    }

    [Theory]
    [InlineData('&')]
    [InlineData('<')]
    public void A_megabyte_line_of_reserved_characters_sanitizes_in_linear_time(char c)
    {
        // An unanchored entity search per '&' and an unbounded '>' search per '<' would make one crafted 1 MB cue line cost
        // tens of minutes of CPU.
        // The budgets are wall clock on a shared machine, so they are seconds, not milliseconds; the quadratic scans they
        // guard against take minutes, so seconds still tell them apart.
        var line = new string(c, 1 << 20);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var cleaned = WebVttSanitizer.CleanLine(line);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "CleanLine is linear");
        cleaned.Should().StartWith(c == '&' ? "&amp;&amp;" : "&lt;&lt;");

        watch.Restart();
        var document = WebVttSanitizer.Sanitize("WEBVTT\n\n00:01.000 --> 00:02.000\n" + line + "\n");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        document.Split('\n')[3].Length.Should().BeLessThanOrEqualTo(WebVttSanitizer.MaxLineLength * 5, "a cue line is capped before cleaning");
        WebVttSanitizer.CleanLine("a &amp; b &#233; c &averyveryverylongnamethatisnotanentityatall; <i>x</i> <b")
                       .Should().Be("a &amp; b &#233; c &amp;averyveryverylongnamethatisnotanentityatall; <i>x</i> &lt;b");
    }

    [Fact]
    public void Utf8_detection_accepts_utf8_and_boms_and_rejects_windows_1252()
    {
        VttService.LooksUtf8OrUnicode(Encoding.UTF8.GetBytes("Café")).Should().BeTrue();
        VttService.LooksUtf8OrUnicode([0xFF, 0xFE, 0x41, 0x00]).Should().BeTrue();
        VttService.LooksUtf8OrUnicode([0x43, 0x61, 0x66, 0xE9]).Should().BeFalse("é in Windows-1252 is not valid UTF-8");
    }
}

/// <summary>
///     Text subtitles → WebVTT on real ffmpeg: an MKV starting at t = 1.4 s with SRT and ASS tracks (cue
///     times stay source PTS), ASS styling stripped sanely, sidecars shifted by the container start, a Windows-1252
///     sidecar decoded, one extraction for all embedded tracks, and old versions removed.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class VttServiceTests(PlaybackTestMedia media) : IDisposable
{
    private readonly string _metadata = EngineTestSupport.TempDirectory("vtt");

    public void Dispose()
    {
        try { Directory.Delete(_metadata, recursive: true); } catch { /* best effort */ }
    }

    private const string Ass = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 640
        PlayResY: 360

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        Dialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,{\b1}Bold{\b0} and {\i1}italic{\i0}\Nsecond line
        Dialogue: 0,0:00:04.00,0:00:06.00,Default,,0,0,0,,{\pos(320,50)\c&H00FF00&}A sign
        Dialogue: 0,0:00:05.00,0:00:06.50,Default,,0,0,0,,{\p1}m 0 0 l 100 0 100 100 0 100{\p0}
        Dialogue: 0,0:00:07.00,0:00:08.00,Default,,0,0,0,,Fish & chips
        """;

    private const string Srt = "1\n00:00:01,000 --> 00:00:03,000\nFirst <i>cue</i>\n\n2\n00:00:05,500 --> 00:00:07,000\nSecond cue\n";

    /// <summary> An MKV starting at 1.4 s with an SRT track (stream 1) and an ASS track (stream 2). </summary>
    private LibraryFile OffsetFile(out string directory)
    {
        directory = media.NewDirectory("vtt");
        var srt = Path.Combine(directory, "src.srt");
        var ass = Path.Combine(directory, "src.ass");
        File.WriteAllText(srt, Srt);
        File.WriteAllText(ass, Ass);
        var path = Path.Combine(directory, "Offset Title (2020).mkv");
        FfmpegTestSupport.Run("-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=10",
            "-i", srt, "-i", ass, "-map", "0:v", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast",
            "-c:s:0", "srt", "-c:s:1", "ass", "-output_ts_offset", "1.4", path);
        var info = new FileInfo(path);
        var subtitles = new List<StoredSubtitleStream>
        {
            new() { Id = "e1", Source = "embedded", Index = 1, Codec = "subrip", Language = "eng" },
            new() { Id = "e2", Source = "embedded", Index = 2, Codec = "ass", Language = "eng" },
        };
        return new LibraryFile
        {
            Id = 77, Path = path, Directory = directory, FileName = Path.GetFileName(path), Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
            StartTimeSeconds = 1.4, SubtitleStreamsJson = JsonSerializer.Serialize(subtitles, StoredJson.Options),
        };
    }

    private static List<double> CueStarts(string vtt)
        => vtt.Split('\n').Where(l => l.Contains("-->")).Select(l => ParseTime(l.Split("-->")[0].Trim())).ToList();

    private static double ParseTime(string text)
    {
        var parts = text.Split(':');
        var seconds = double.Parse(parts[^1], CultureInfo.InvariantCulture);
        var scale = 60;
        for (var i = parts.Length - 2; i >= 0; i--, scale *= 60) seconds += int.Parse(parts[i], CultureInfo.InvariantCulture) * scale;
        return seconds;
    }

    [FfmpegFact]
    public async Task Embedded_srt_and_ass_become_webvtt_on_the_source_timeline()
    {
        var file = OffsetFile(out _);
        var service = new VttService(new VttOptions(), () => _metadata);
        var subtitles = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson);

        var srtPath = await service.GetPathAsync(file, subtitles[0], CancellationToken.None);
        var srt = await File.ReadAllTextAsync(srtPath);
        srt.Should().StartWith("WEBVTT\n");
        CueStarts(srt).Should().Equal(2.4, 6.9);                     // cue time + start_time 1.4 = t
        srt.Should().Contain("First <i>cue</i>");

        // The ASS track was extracted in the same pass: no second ffmpeg run is needed.
        File.Exists(service.TargetPath(file, "e2")).Should().BeTrue("all embedded text tracks are extracted in one pass");
        var ass = await File.ReadAllTextAsync(await service.GetPathAsync(file, subtitles[1], CancellationToken.None));
        CueStarts(ass).Should().Equal(2.4, 5.4, 8.4);                 // the drawing-only cue (6.4) is dropped
        ass.Should().Contain("<b>Bold</b> and <i>italic</i>\nsecond line").And.Contain("A sign").And.Contain("Fish &amp; chips");
        ass.Should().NotContain("{").And.NotContain("m 0 0 l");
        Directory.EnumerateFiles(_metadata, "*.partial", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task Sidecars_are_shifted_by_the_container_start_and_windows_1252_is_decoded()
    {
        var file = OffsetFile(out var directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "Offset Title (2020).fr.srt"),
            Encoding.Latin1.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nCafé crème\n"));
        var sidecar = new StoredSubtitleStream { Id = "x0123456789ab", Source = "sidecar", File = "Offset Title (2020).fr.srt", Codec = "srt", Language = "fre" };
        var service = new VttService(new VttOptions(), () => _metadata);

        var text = await File.ReadAllTextAsync(await service.GetPathAsync(file, sidecar, CancellationToken.None));
        CueStarts(text).Should().Equal(2.4);
        text.Should().Contain("Café crème");

        var traversal = sidecar with { Id = "x1", File = "../Offset Title (2020).fr.srt" };
        await FluentActions.Awaiting(() => service.GetPathAsync(file, traversal, CancellationToken.None)).Should().ThrowAsync<SubtitleUnavailableException>();
        var image = sidecar with { Id = "x2", Codec = "pgs", ImageBased = true };
        await FluentActions.Awaiting(() => service.GetPathAsync(file, image, CancellationToken.None)).Should().ThrowAsync<SubtitleUnavailableException>();
    }

    [FfmpegFact]
    public async Task A_track_that_breaks_the_shared_pass_does_not_take_the_others_down()
    {
        var file = OffsetFile(out _);
        var tracks = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson).ToList();
        tracks.Add(new StoredSubtitleStream { Id = "e0", Source = "embedded", Index = 0, Codec = "subrip" });   // stream 0 is video
        file.SubtitleStreamsJson = JsonSerializer.Serialize(tracks, StoredJson.Options);
        var service = new VttService(new VttOptions(), () => _metadata);

        var path = await service.GetPathAsync(file, tracks[0], CancellationToken.None);
        CueStarts(await File.ReadAllTextAsync(path)).Should().Equal(2.4, 6.9);
        await FluentActions.Awaiting(() => service.GetPathAsync(file, tracks[2], CancellationToken.None)).Should().ThrowAsync<SubtitleUnavailableException>();
    }

    [FfmpegFact]
    public async Task A_symlinked_sidecar_is_refused_and_never_listed()
    {
        // A sidecar symlinked to a file outside the library must not be converted and served to every profile.
        if (OperatingSystem.IsWindows()) return;
        var file = OffsetFile(out var directory);
        var outside = Path.Combine(media.NewDirectory("outside"), "secret.srt");
        await File.WriteAllTextAsync(outside, "1\n00:00:01,000 --> 00:00:02,000\nOUTSIDE-THE-LIBRARY\n");
        var name = "Offset Title (2020).eng.srt";
        File.CreateSymbolicLink(Path.Combine(directory, name), outside);
        var sidecar = new StoredSubtitleStream { Id = "x836bd56953f5", Source = "sidecar", File = name, Codec = "srt", Language = "eng" };
        var service = new VttService(new VttOptions(), () => _metadata);
        await FluentActions.Awaiting(() => service.GetPathAsync(file, sidecar, CancellationToken.None))
                           .Should().ThrowAsync<SubtitleUnavailableException>().WithMessage("*link*");
        Directory.EnumerateFiles(_metadata, "*.vtt", SearchOption.AllDirectories).Should().BeEmpty();

        // The scanner never lists it as a sidecar candidate (a linked video would still be listed).
        var listing = Snacks.MediaServer.Library.Scanning.LibraryEnumerator.Enumerate([directory], Snacks.MediaServer.Data.LibraryKind.Video, _ => true, CancellationToken.None);
        listing.Listings[directory].Should().NotContain(name).And.Contain("Offset Title (2020).mkv");
    }

    [FfmpegFact]
    public async Task A_conversion_nobody_waits_for_is_cancelled_and_its_process_killed()
    {
        // Conversions are tracked processes that do not run on after every requester (and the module) has gone. A stand-in
        // ffmpeg that never finishes shows the process goes as soon as its last waiter does.
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(media.NewDirectory("slow-ffmpeg"), "ffmpeg");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexec sleep 30\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = OffsetFile(out _);
        var subtitle = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson)[0];
        var service = new VttService(new VttOptions { MaxPendingExtractions = 1 }, () => _metadata, binaries: new TestPlaybackBinaries { Ffmpeg = script });

        using var abort = new CancellationTokenSource();
        var waiting = service.GetPathAsync(file, subtitle, abort.Token);
        await EngineTestSupport.WaitUntilAsync(() => service.Running == 1, "the conversion runs");
        // Bounded: a conversion of another file is refused while this one is in flight.
        var other = OffsetFile(out _);
        other.Id = 78;
        await FluentActions.Awaiting(() => service.GetPathAsync(other, subtitle, CancellationToken.None)).Should().ThrowAsync<SubtitleBusyException>();

        abort.Cancel();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        await EngineTestSupport.WaitUntilAsync(() => service.Running == 0 && service.InFlight == 0, "the abandoned conversion stopped");
    }

    [Fact]
    public void Partial_outputs_of_an_interrupted_conversion_are_removed()
    {
        var folder = Path.Combine(_metadata, "subtitles", "4d");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".77-e1-0123.partial"), "x");
        File.WriteAllText(Path.Combine(folder, "77-1-1-e1.vtt"), "WEBVTT\n");
        new VttService(new VttOptions(), () => _metadata).RemovePartialFiles().Should().Be(1);
        File.Exists(Path.Combine(folder, "77-1-1-e1.vtt")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task A_new_file_version_never_reuses_old_webvtt()
    {
        var file = OffsetFile(out _);
        var service = new VttService(new VttOptions(), () => _metadata);
        var subtitle = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson)[0];
        var old = await service.GetPathAsync(file, subtitle, CancellationToken.None);
        file.Mtime += 1;                                              // replaced file
        var current = await service.GetPathAsync(file, subtitle, CancellationToken.None);
        current.Should().NotBe(old);
        File.Exists(old).Should().BeFalse("older versions of the file's subtitles are removed");
    }

    private static readonly BurnInSubtitle Embedded = new() { Id = "e2", StreamIndex = 2 };

    private static Func<string> Fixed(string directory) => () => directory;

    /// <summary> A fake ffmpeg: a whole-track <c>.sup</c> read sleeps <paramref name="sleepSeconds"/>, then runs the real ffmpeg. </summary>
    private static string SlowFfmpeg(string folder, int sleepSeconds)
    {
        var script = Path.Combine(folder, "ffmpeg");
        File.WriteAllText(script, $"""
            #!/bin/bash
            case " $* " in
              *" -f sup "*) case " $* " in *" -ss "*) ;; *) sleep {sleepSeconds} ;; esac ;;
            esac
            exec '{PlaybackBinaries.FfmpegPath}' "$@"
            """.Replace("\r", ""));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    // The whole-track extraction's time bound grows with the file size.
    [FfmpegFact]
    public async Task The_whole_track_extraction_bound_grows_with_the_file_size()
    {
        // The bound is max(ExtractionTimeout, size / MinImageExtractionBytesPerSecond). A 2 s read under a
        // 1 s timeout passes because the file's size allows 6 s; without the size term it would time out.
        if (OperatingSystem.IsWindows()) return;
        var input = media.Input("pgs.mkv");
        var ffmpeg = SlowFfmpeg(media.NewDirectory("extraction-bound-bin"), 2);
        var vtt = new VttService(new VttOptions
        {
            ExtractionTimeout = TimeSpan.FromSeconds(1),
            MinImageExtractionBytesPerSecond = Math.Max(1, input.Version.Size / 6),
        }, Fixed(media.NewDirectory("extraction-bound-metadata")), binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
        var clock = Stopwatch.StartNew();
        var track = await vtt.GetImageTrackAsync(input, Embedded, CancellationToken.None);
        clock.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.5), "the slow read really outlasted the 1 s timeout");
        File.Exists(track).Should().BeTrue();
        await using var stream = File.OpenRead(track);
        PgsDisplaySets.Index(stream).Sets.Should().NotBeEmpty();
    }

    /******************************************************************
     *  Whole-track extraction
     ******************************************************************/

    /// <summary> A fake ffmpeg: logs its argv; a whole-track sup extraction sleeps; everything else runs the real ffmpeg. </summary>
    private string FakeFfmpeg(string folder, int sleepSeconds)
    {
        var script = Path.Combine(folder, "ffmpeg");
        var log = Path.Combine(folder, "argv.log");
        File.WriteAllText(script, $"""
            #!/bin/bash
            printf '%s\n' "$*" >> '{log}'
            case " $* " in
              *" -f sup "*) case " $* " in *" -ss "*) ;; *) sleep {sleepSeconds}; exit 0 ;; esac ;;
            esac
            exec '{PlaybackBinaries.FfmpegPath}' "$@"
            """.Replace("\r", ""));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    // Whole-track extraction has its own slot, a size-scaled bound, a remembered timeout, an output cap and a detached chunk waiter.
    [FfmpegFact]
    public async Task Whole_track_extraction_has_its_own_slot_a_remembered_timeout_an_output_cap_and_no_chunk_holding_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = media.NewDirectory("extraction-slot");
        var ffmpeg = FakeFfmpeg(folder, 30);
        var input = media.Input("pgs.mkv");

        // 1. A WebVTT conversion is not queued behind a long whole-track PGS read (the text slots are the text's own).
        var vtt = new VttService(new VttOptions { MaxConcurrentExtractions = 1, MaxConcurrentImageExtractions = 1 }, Fixed(media.NewDirectory("extraction-slot-a")),
                                 binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
        using var hold = new CancellationTokenSource();
        var image = vtt.GetImageTrackAsync(input, Embedded, hold.Token);
        await EngineTestSupport.WaitUntilAsync(() => vtt.Running == 1, "the PGS read runs");
        var h264 = media.Get("h264.mkv");
        var info = new FileInfo(h264);
        var text = new StoredSubtitleStream { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip", Language = "eng" };
        var file = new LibraryFile
        {
            Id = 401, Path = h264, Directory = Path.GetDirectoryName(h264)!, FileName = Path.GetFileName(h264), Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
            SubtitleStreamsJson = JsonSerializer.Serialize(new List<StoredSubtitleStream> { text }, StoredJson.Options),
        };
        var clock = Stopwatch.StartNew();
        File.Exists(await vtt.GetPathAsync(file, text, 0, CancellationToken.None)).Should().BeTrue();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the text conversion did not wait for the PGS read's slot");
        File.ReadLines(Path.Combine(folder, "argv.log")).First(l => l.Contains(" -f sup ") && !l.Contains(" -ss ")).Should()
            .Contain("-fs " + (vtt.Options.MaxImageTrackBytes + 1).ToString(CultureInfo.InvariantCulture), "the whole-track output is capped");
        hold.Cancel();
        await FluentActions.Awaiting(() => image).Should().ThrowAsync<OperationCanceledException>();

        // 2. A read past its bound is remembered: the next chunk does not start the whole-file read again (it uses windows).
        var slow = new VttService(new VttOptions { ExtractionTimeout = TimeSpan.FromSeconds(1), MinImageExtractionBytesPerSecond = long.MaxValue },
                                  Fixed(media.NewDirectory("extraction-slot-b")), binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
        await FluentActions.Awaiting(() => slow.GetImageTrackAsync(input, Embedded, CancellationToken.None)).Should().ThrowAsync<SubtitleTimeoutException>();
        var runs = File.ReadLines(Path.Combine(folder, "argv.log")).Count();
        clock.Restart();
        await FluentActions.Awaiting(() => slow.GetImageTrackAsync(input, Embedded, CancellationToken.None)).Should().ThrowAsync<SubtitleUnavailableException>();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
        File.ReadLines(Path.Combine(folder, "argv.log")).Count().Should().Be(runs, "no new ffmpeg: the timeout is remembered for FailureMemory");
        var chunk = await new BurnInSubtitleSource(slow) { WholeTrackGrace = TimeSpan.Zero }
            .PrepareChunkAsync(input, Embedded, 0.5, 4, media.NewDirectory("extraction-slot-c"), "slow", CancellationToken.None);
        File.Exists(chunk.Path).Should().BeTrue("a chunk still gets its display sets from a window");
        File.ReadLines(Path.Combine(folder, "argv.log")).Last().Should().Contain("-fs " + (slow.Options.MaxImageWindowBytes + 1).ToString(CultureInfo.InvariantCulture), "the window is capped too");

        // 3. A chunk that took a window lets go of the whole-track read: with nobody else waiting (no session prewarm), it stops.
        var detached = new VttService(new VttOptions(), Fixed(media.NewDirectory("extraction-slot-d")), binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
        var burn = new BurnInSubtitleSource(detached) { WholeTrackGrace = TimeSpan.FromMilliseconds(200) };
        await burn.PrepareChunkAsync(input, Embedded, 0.5, 4, media.NewDirectory("extraction-slot-e"), "detach", CancellationToken.None);
        burn.WindowChunks.Should().Be(1);
        await EngineTestSupport.WaitUntilAsync(() => detached.Running == 0 && detached.InFlight == 0, "the abandoned whole-track read is stopped", TimeSpan.FromSeconds(10));
    }

    // The no-follow sidecar open and remembered permanent subtitle failures.
    [Fact]
    public async Task A_sidecar_is_opened_without_following_a_link_and_a_fifo_never_blocks()
    {
        // A sidecar checked, opened, then checked again would read a link present only between the two checks. The open
        // itself refuses a link (O_NOFOLLOW), and a FIFO named like a sidecar cannot hang it.
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var directory = media.NewDirectory("nofollow");
        var outside = Path.Combine(media.NewDirectory("nofollow-outside"), "secret.srt");
        await File.WriteAllTextAsync(outside, "1\n00:00:01,000 --> 00:00:02,000\nOUTSIDE\n");
        var link = Path.Combine(directory, "Linked (2020).eng.srt");
        File.CreateSymbolicLink(link, outside);
        FluentActions.Invoking(() => VttService.OpenSidecar(link)).Should().Throw<SubtitleFailedException>().WithMessage("*link*");

        var regular = Path.Combine(directory, "Regular (2020).eng.srt");
        await File.WriteAllTextAsync(regular, "1\n00:00:01,000 --> 00:00:02,000\nInside\n");
        using (var stream = VttService.OpenSidecar(regular)) stream.Length.Should().Be(new FileInfo(regular).Length);
        FluentActions.Invoking(() => VttService.OpenSidecar(Path.Combine(directory, "Missing (2020).eng.srt"))).Should().Throw<SubtitleFailedException>().WithMessage("*missing*");

        var fifo = Path.Combine(directory, "Pipe (2020).eng.srt");
        PlaybackFfmpegRunner.CreateFifo(fifo);
        var open = Task.Run(() => VttService.OpenSidecar(fifo));
        await FluentActions.Awaiting(() => open.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<SubtitleFailedException>().WithMessage("*regular*");
    }

    [FfmpegFact]
    public async Task A_subtitle_that_cannot_be_converted_is_remembered_and_not_converted_again()
    {
        // A conversion ffmpeg refuses (a cue over 1 MB, a broken track) must not answer 503 + Retry-After and be converted
        // again on every retry. It is remembered per file version (the route answers 404).
        if (OperatingSystem.IsWindows()) return;
        var log = Path.Combine(media.NewDirectory("failing-log"), "runs.log");
        var ffmpeg = media.Tool("failing-ffmpeg", "ffmpeg", $"echo run >> '{log}'\necho 'Buffer too small' >&2\nexit 1");
        var metadata = media.NewDirectory("failing-metadata");
        var service = new VttService(new VttOptions(), () => metadata, binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
        var path = media.Get("h264.mkv");
        var info = new FileInfo(path);
        var file = new LibraryFile { Id = 81, Path = path, Directory = Path.GetDirectoryName(path)!, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
                                     SubtitleStreamsJson = "[{\"id\":\"e3\",\"source\":\"embedded\",\"index\":3,\"codec\":\"subrip\"}]" };
        var track = new StoredSubtitleStream { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip" };
        await FluentActions.Awaiting(() => service.GetPathAsync(file, track, CancellationToken.None)).Should().ThrowAsync<SubtitleFailedException>();
        var runs = File.ReadAllLines(log).Length;
        runs.Should().BeGreaterThan(0);
        await FluentActions.Awaiting(() => service.GetPathAsync(file, track, CancellationToken.None)).Should().ThrowAsync<SubtitleFailedException>();
        File.ReadAllLines(log).Should().HaveCount(runs, "the failure is remembered: ffmpeg is not run again");

        // Another version of the file (replaced: new size/time) is tried afresh.
        var replaced = new LibraryFile { Id = 81, Path = path, Directory = file.Directory, Size = info.Length + 1, Mtime = file.Mtime, SubtitleStreamsJson = file.SubtitleStreamsJson };
        await FluentActions.Awaiting(() => service.GetPathAsync(replaced, track, CancellationToken.None)).Should().ThrowAsync<SubtitleFailedException>();
        File.ReadAllLines(log).Length.Should().BeGreaterThan(runs);
    }
}
