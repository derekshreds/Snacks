using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.Services;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Motion previews and resume frames with the real (bundled) ffmpeg:
///     the window of a source with a black opening, a bright intro chapter, a black stretch, a bright middle, a last third and a
///     scrolling-credits chapter lands in the one allowed stretch; a black run between keyframes (invisible to stage 1) is caught by
///     the encode's analysis branch; the output is H.264 High yuv420p, BT.709, silent, metadata-free, <c>moov</c> before <c>mdat</c>,
///     under 12 MiB, 1920 wide for a 1080p source and never above the source; PQ and HLG sources come out tone-mapped SDR; the
///     poster is the clip's first frame; ffmpeg runs at the lowest priority; resume frames show the keyframe at or before the
///     stored position counted from the container start (MP4 with a 1.4 s lead, MPEG-TS at 600 s — the wrong conventions pick
///     another colour). Synthetic lavfi clips only. With <c>SNACKS_TEST_EVIDENCE</c> set, frames are written there for review.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class PreviewExecutionTests(PlaybackTestMedia media) : IDisposable
{
    /// <summary> Every artwork store a test made, deleted with the test even when an assertion failed first. </summary>
    private readonly List<ArtworkStoreHarness> _artwork = [];

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var artwork in _artwork) artwork.Dispose();
    }

    /// <summary> A job context over a probed file, recording its steps and the nice value of its ffmpeg. </summary>
    private sealed class Job(MediaAsset asset, LibraryFile file, string scratch, string? ffmpeg = null, string? ffprobe = null) : IMediaJobContext
    {
        public MediaAsset Asset { get; } = asset;
        public LibraryFile File { get; } = file;
        public string ScratchDirectory { get; } = scratch;
        public string FfmpegPath => ffmpeg ?? PlaybackBinaries.FfmpegPath;
        public string FfprobePath => ffprobe ?? PlaybackBinaries.FfprobePath;
        public List<int> Steps { get; } = [];
        public List<int?> Nice { get; } = [];

        public void Adopt(Process process)
        {
            BackgroundProcessPriority.Apply(process);
            Nice.Add(BackgroundProcessPriority.NiceOf(process.Id));
        }

        public Task StepAsync(int unitsDone, long bytes, CancellationToken cancellationToken)
        {
            Steps.Add(unitsDone);
            return Task.CompletedTask;
        }
    }

    private static readonly string? Evidence = Environment.GetEnvironmentVariable("SNACKS_TEST_EVIDENCE");

    private static byte[] Run(string program, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        process.ExitCode.Should().Be(0, stderr.Result);
        return output.ToArray();
    }

    private static async Task<LibraryFile> ProbeAsync(string path, int id = 1)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var info = new FileInfo(path);
        var file = new LibraryFile
        {
            Id = id, Path = path, PathKey = path, Directory = Path.GetDirectoryName(path)!, FileName = Path.GetFileName(path),
            Kind = LibraryFileKind.Video, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
        };
        probe.Facts!.ApplyTo(file);
        return file;
    }

    private static string Ffmetadata(string directory, params (double Start, double End, string Title)[] chapters)
    {
        var text = new StringBuilder(";FFMETADATA1\n");
        foreach (var (start, end, title) in chapters)
            text.Append(CultureInfo.InvariantCulture, $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={(long)(start * 1000)}\nEND={(long)(end * 1000)}\ntitle={title}\n");
        var path = Path.Combine(directory, "chapters.txt");
        File.WriteAllText(path, text.ToString());
        return path;
    }

    /// <summary>
    ///     Encodes <paramref name="segments"/> (lavfi sources of <paramref name="size"/> at 24 fps, in order) into one H.264
    ///     Matroska with a keyframe every 2 s and no scene-cut keyframes, plus chapters.
    /// </summary>
    private string Compose(string name, string size, (string Source, double Seconds)[] segments, params (double Start, double End, string Title)[] chapters)
        => Compose(name, size, false, segments, chapters);

    private string Compose(string name, string size, bool audio, (string Source, double Seconds)[] segments, params (double Start, double End, string Title)[] chapters)
    {
        var directory = media.NewDirectory("preview-" + Path.GetFileNameWithoutExtension(name));
        var path = Path.Combine(directory, name);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (var (source, seconds) in segments)
        {
            // The size, rate and length go to the chain's first filter (the source).
            var comma = source.IndexOf(',');
            var (head, tail) = comma < 0 ? (source, "") : (source[..comma], source[comma..]);
            args.AddRange(["-f", "lavfi", "-i", $"{head}{(head.Contains('=') ? ':' : '=')}s={size}:r=24:d={seconds.ToString(CultureInfo.InvariantCulture)}{tail}"]);
        }
        if (chapters.Length > 0) args.AddRange(["-f", "ffmetadata", "-i", Ffmetadata(directory, chapters)]);
        var total = segments.Sum(x => x.Seconds).ToString(CultureInfo.InvariantCulture);
        if (audio) args.AddRange(["-f", "lavfi", "-i", $"sine=f=440:r=48000:d={total}"]);
        var inputs = string.Concat(Enumerable.Range(0, segments.Length).Select(i => $"[{i}:v]format=yuv420p,setsar=1[s{i}];"));
        args.AddRange(["-filter_complex", inputs + string.Concat(Enumerable.Range(0, segments.Length).Select(i => $"[s{i}]")) + $"concat=n={segments.Length}:v=1:a=0[v]",
                       "-map", "[v]"]);
        if (chapters.Length > 0) args.AddRange(["-map_chapters", segments.Length.ToString(CultureInfo.InvariantCulture)]);
        if (audio) args.AddRange(["-map", (segments.Length + (chapters.Length > 0 ? 1 : 0)).ToString(CultureInfo.InvariantCulture) + ":a", "-c:a", "aac", "-ac", "2",
                                  "-metadata", "title=Synthetic Title", "-metadata", "comment=synthetic comment"]);
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-crf", "26", "-pix_fmt", "yuv420p", "-g", "48", "-keyint_min", "48", "-sc_threshold", "0", path]);
        Run(PlaybackBinaries.FfmpegPath, args);
        return path;
    }

    /// <summary> A scrolling-credits stand-in: thin light lines on black moving up, in the middle of the picture. </summary>
    private const string Credits = "color=c=black,geq=lum='if(lt(mod(Y+T*60\\,24)\\,3)*lt(abs(X-W/2)\\,W/5)\\,230\\,16)':cb=128:cr=128";

    private async Task<(MediaJobResult Result, Job Job, PreviewGenerator Generator, ArtworkStoreHarness Artwork, PreviewPlan Plan)> GenerateAsync(
        LibraryFile file, string label, PreviewPlan? plan = null, bool toneMap = true, PreviewOptions? options = null, string? ffmpeg = null, string? ffprobe = null)
    {
        var metadata = media.NewDirectory("preview-meta-" + label);
        var keyframes = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        var artwork = new ArtworkStoreHarness();
        _artwork.Add(artwork);
        options ??= new PreviewOptions();
        options.MetadataPathOverride      = metadata;
        options.ToneMapAvailableOverride = (_, _) => Task.FromResult(toneMap);
        var generator = new PreviewGenerator(keyframes, options, artwork.Store);
        plan ??= PreviewPlan.For(file)!;
        plan.Should().NotBeNull();
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.Preview, LibraryFileId = file.Id, ContentKey = plan.ContentKey(file), FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = PreviewPlan.GeneratorVersion, State = MediaAssetState.Running, ParamsJson = plan.ToJson(), UrlKey = TrickplayLayout.NewUrlKey(),
            Units = PreviewGenerator.Units,
        };
        var job = new Job(asset, file, Directory.CreateDirectory(Path.Combine(metadata, ".scratch")).FullName, ffmpeg, ffprobe);
        MediaJobResult result;
        try
        {
            result = await generator.RunAsync(job, CancellationToken.None);
        }
        catch
        {
            artwork.Dispose();                                            // a deferral or stop: the caller never gets the harness
            throw;
        }
        return (result, job, generator, artwork, plan);
    }

    private static JsonObject Probe(string path)
        => JsonNode.Parse(Encoding.UTF8.GetString(Run(PlaybackBinaries.FfprobePath, ["-v", "error", "-show_streams", "-show_format", "-of", "json", path])))!.AsObject();

    /// <summary> The top-level MP4 box types in file order. </summary>
    private static List<string> TopLevelBoxes(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var boxes = new List<string>();
        long offset = 0;
        while (offset + 8 <= bytes.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan((int)offset));
            var type = Encoding.ASCII.GetString(bytes, (int)offset + 4, 4);
            if (size == 1) size = (long)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan((int)offset + 8));
            if (size < 8) break;
            boxes.Add(type);
            offset += size;
        }
        return boxes;
    }

    /// <summary> Mean full-range luma of the clip's frame at <paramref name="seconds"/> (64×36 grey). </summary>
    private static double FrameLuma(string clip, double seconds)
    {
        var raw = Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-ss", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", clip,
                                                   "-frames:v", "1", "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "pipe:1"]);
        raw.Length.Should().Be(64 * 36);
        return raw.Average(b => (double)b);
    }

    /// <summary> Writes frames of the clip and its poster to the evidence folder (when <c>SNACKS_TEST_EVIDENCE</c> is set). </summary>
    private static void KeepEvidence(string label, string clip, byte[]? poster)
    {
        if (string.IsNullOrEmpty(Evidence)) return;
        Directory.CreateDirectory(Evidence);
        foreach (var at in new[] { 0.0, 10.0, 19.0 })
            Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", clip,
                                             "-frames:v", "1", Path.Combine(Evidence, $"{label}-t{at:00}.png")]);
        if (poster != null) File.WriteAllBytes(Path.Combine(Evidence, label + "-poster.jpg"), poster);
        File.Copy(clip, Path.Combine(Evidence, label + ".mp4"), overwrite: true);
    }

    [FfmpegFact]
    public async Task The_window_skips_the_black_opening_the_intro_the_black_stretch_the_last_third_and_the_credits()
    {
        // 0–12 black · 12–30 bright (the Intro chapter) · 30–40 bright · 40–55 black · 55–100 bright · 100–120 credits.
        // Allowed starts: [max(intro 30, 9.6), min(credits 100, 79.2) − 20] = [30, 59.2]; a window touching 40–55 is black, so the
        // only clean windows start at 56 or 58 (keyframes every 2 s).
        var path = Compose("selection.mkv", "640x360",
                           [("color=c=black", 12), ("testsrc2", 18), ("testsrc2", 10), ("color=c=black", 15), ("testsrc2", 45), (Credits, 20)],
                           (0, 30, "Intro"), (30, 100, "Story"), (100, 120, "End Credits"));
        var file = await ProbeAsync(path);
        var plan = PreviewPlan.For(file)!;
        plan.RangeStart.Should().BeApproximately(30, 0.05, "after the intro chapter");
        plan.RangeEnd.Should().BeApproximately(59.2, 0.05, "ending within two thirds of 120 s");

        var (result, job, generator, artwork, _) = await GenerateAsync(file, "selection", plan);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        var decided = JsonNode.Parse(result.ParamsJson!)!.AsObject();
        var start = decided["start"]!.GetValue<double>();
        start.Should().BeInRange(55, 59.21, "the one stretch of the range that is neither intro, black, last third nor credits");
        job.Nice.Should().NotBeEmpty().And.OnlyContain(n => n == null || n == 19, "every ffmpeg of the job runs at nice 19");
        job.Steps.Should().StartWith(0).And.BeInAscendingOrder("a step boundary before every ffmpeg");

        // Every second of the clip is the bright middle: never black, never the credits' black field.
        var clip = generator.PreviewPath(job.Asset.UrlKey!);
        foreach (var at in new[] { 0.0, 5, 10, 15, 19.5 }) FrameLuma(clip, at).Should().BeGreaterThan(60, $"t = {at}");
        var poster = result.ArtworkKey is { } key ? await File.ReadAllBytesAsync(artwork.OriginalPath(key)) : null;
        KeepEvidence("selection", clip, poster);
        artwork.Dispose();
    }

    [FfmpegFact]
    public async Task A_black_run_between_keyframes_is_caught_by_the_encodes_analysis_and_the_next_window_is_used()
    {
        // 66 s of testsrc2 with one second of black at 30.6–31.6 (keyframes at 30 and 32 are bright: stage 1 cannot see it).
        var path = Compose("flash.mkv", "640x360", [("testsrc2", 30.6), ("color=c=black", 1), ("testsrc2", 34.4)]);
        var file = await ProbeAsync(path);
        var basePlan = PreviewPlan.For(file)!;

        var only = await GenerateAsync(file, "flash-only", basePlan with { RangeStart = 30, RangeEnd = 30 });
        only.Result.Kind.Should().Be(MediaJobResultKind.Unavailable);
        only.Result.Error.Should().Contain("black", "stage 2 rejected the one window: its keyframe samples were bright");

        var two = await GenerateAsync(file, "flash-two", basePlan with { RangeStart = 30, RangeEnd = 32 });
        two.Result.Kind.Should().Be(MediaJobResultKind.Ready, two.Result.Error);
        JsonNode.Parse(two.Result.ParamsJson!)!["start"]!.GetValue<double>().Should().Be(32, "the window after the black run");
        only.Artwork.Dispose();
        two.Artwork.Dispose();
    }

    [FfmpegFact]
    public async Task A_1080p_preview_is_1920_wide_silent_h264_high_yuv420p_bt709_faststart_under_12_mib_with_its_first_frame_as_poster()
    {
        var path = Compose("hd.mkv", "1920x1080", audio: true, [("testsrc2", 66)]);
        Probe(path)["streams"]!.AsArray().Should().HaveCount(2, "the source has a sound track (and a title) the preview must not carry");
        var file = await ProbeAsync(path);
        var (result, job, generator, artwork, plan) = await GenerateAsync(file, "hd");
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        var clip = generator.PreviewPath(job.Asset.UrlKey!);
        var length = new FileInfo(clip).Length;
        result.Bytes.Should().Be(length);
        length.Should().BeLessThanOrEqualTo(PreviewPlan.MaxBytes).And.BeLessThan(12 * 1024 * 1024, "the player shell's cap");

        var probe = Probe(clip);
        var streams = probe["streams"]!.AsArray().Select(s => s!.AsObject()).ToList();
        streams.Should().ContainSingle("no audio, subtitle or data stream");
        var video = streams[0];
        (video["codec_name"]!.GetValue<string>(), video["profile"]!.GetValue<string>(), video["pix_fmt"]!.GetValue<string>()).Should().Be(("h264", "High", "yuv420p"));
        (video["width"]!.GetValue<int>(), video["height"]!.GetValue<int>()).Should().Be((1920, 1080), "≥ 1920×1080 for a 1080p source");
        (video["color_transfer"]?.GetValue<string>(), video["color_primaries"]?.GetValue<string>(), video["color_space"]?.GetValue<string>())
            .Should().Be(("bt709", "bt709", "bt709"));
        double.Parse(probe["format"]!["duration"]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().BeApproximately(PreviewPlan.ClipSeconds, 0.2);
        (probe["format"]!["tags"]?.AsObject().Where(t => t.Key is "title" or "comment" or "chapter").Count() ?? 0).Should().Be(0, "no metadata carried over");
        var boxes = TopLevelBoxes(clip);
        boxes.IndexOf("moov").Should().BeGreaterThan(-1).And.BeLessThan(boxes.IndexOf("mdat"), "faststart: the index first");

        // The poster is the clip's own first frame (a still → motion crossfade without a jump).
        result.ArtworkKey.Should().NotBeNull();
        var poster = await File.ReadAllBytesAsync(artwork.OriginalPath(result.ArtworkKey!));
        using (var bitmap = SKBitmap.Decode(poster)!)
        {
            (bitmap.Width, bitmap.Height).Should().Be((plan.Width, plan.Height));
            // Block means (24×24) of the poster against the clip's first and 10th-second frames decoded the same way.
            byte[] Frame(double at) => Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture),
                                                                        "-i", clip, "-frames:v", "1", "-vf", "scale=in_range=tv:in_color_matrix=bt709,format=rgb24",
                                                                        "-f", "rawvideo", "pipe:1"]);
            double Difference(byte[] frame)
            {
                double total = 0;
                var blocks = 0;
                for (var by = 0; by + 24 <= plan.Height; by += 24)
                    for (var bx = 0; bx + 24 <= plan.Width; bx += 24)
                    {
                        double pr = 0, pg = 0, pb = 0, fr = 0, fg = 0, fb = 0;
                        for (var y = by; y < by + 24; y += 2)
                            for (var x = bx; x < bx + 24; x += 2)
                            {
                                var c = bitmap.GetPixel(x, y);
                                var i = (y * plan.Width + x) * 3;
                                pr += c.Red; pg += c.Green; pb += c.Blue; fr += frame[i]; fg += frame[i + 1]; fb += frame[i + 2];
                            }
                        total += (Math.Abs(pr - fr) + Math.Abs(pg - fg) + Math.Abs(pb - fb)) / (144 * 3);
                        blocks++;
                    }
                return total / blocks;
            }
            Difference(Frame(0)).Should().BeLessThan(3, "the poster is the clip's first frame");
            Difference(Frame(10)).Should().BeGreaterThan(Difference(Frame(0)) * 1.5, "and not another one");
        }
        KeepEvidence("hd", clip, poster);

        // Housekeeping: the sweep keeps the named file; Delete frees it.
        generator.Sweep([job.Asset]).Should().Be(0);
        generator.Delete(job.Asset).Should().Be(length);
        File.Exists(clip).Should().BeFalse();
        artwork.Dispose();
    }

    [FfmpegTheory]
    [InlineData("smpte2084", "1280x720", 1280)]
    [InlineData("arib-std-b67", "640x360", 640)]
    public async Task Pq_and_hlg_sources_come_out_tone_mapped_sdr_and_never_above_their_size(string transfer, string size, int width)
    {
        PlaybackTestMedia.HasFilter("zscale").Should().BeTrue("the bundled ffmpeg has zscale");
        var directory = media.NewDirectory("preview-hdr-" + transfer);
        var path = Path.Combine(directory, "hdr.mkv");
        var hdr10 = transfer == "smpte2084" ? "hdr10=1:" : "";
        Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=s={size}:r=12:d=66",
                                          "-vf", $"format=yuv420p10le,setparams=color_primaries=bt2020:color_trc={transfer}:colorspace=bt2020nc:range=tv",
                                          "-c:v", "libx265", "-preset", "ultrafast", "-profile:v", "main10",
                                          "-x265-params", $"{hdr10}colorprim=bt2020:transfer={transfer}:colormatrix=bt2020nc:keyint=24:min-keyint=24:scenecut=0:log-level=error", path]);
        var file = await ProbeAsync(path);
        var plan = PreviewPlan.For(file)!;
        plan.ToneMap.Should().BeTrue();
        var (result, job, generator, artwork, _) = await GenerateAsync(file, "hdr-" + transfer);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        var clip = generator.PreviewPath(job.Asset.UrlKey!);
        var video = Probe(clip)["streams"]!.AsArray().Single()!.AsObject();
        (video["pix_fmt"]!.GetValue<string>(), video["color_transfer"]!.GetValue<string>(), video["color_primaries"]!.GetValue<string>()).Should()
            .Be(("yuv420p", "bt709", "bt709"), "SDR BT.709 8-bit");
        video["width"]!.GetValue<int>().Should().Be(width, "never above the source");
        video.ContainsKey("side_data_list").Should().BeFalse("no HDR metadata on an SDR stream");
        new FileInfo(clip).Length.Should().BeLessThanOrEqualTo(PreviewPlan.MaxBytes);

        // Tone-mapped, not relabelled: the preview's first frame is the source frame through the mapper, not the source frame
        // relabelled. Read against both renderings of that window, not a fixed luma gap (Linux CI parity) — the gap
        // between them depends on the ffmpeg/zimg build (8.1: > 8; the Docker image's 7.1: 7.7).
        var start = JsonNode.Parse(result.ParamsJson!)!["start"]!.GetValue<double>();
        double Window(string filter) => Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error",
                                                                          "-ss", (start - plan.ContainerStart).ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                                                                          "-frames:v", "1", "-vf", filter + ",format=gray", "-f", "rawvideo", "pipe:1"]).Average(b => (double)b);
        var raw = Window("scale=64:36");
        var mapped = Window(FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Zscale, 64, 36));
        var preview = FrameLuma(clip, 0);
        Math.Abs(mapped - raw).Should().BeGreaterThan(2, "precondition: the mapper visibly changes this window");
        Math.Abs(preview - mapped).Should().BeLessThan(Math.Abs(preview - raw), $"the mapper's picture ({mapped:F1}), not the relabelled one ({raw:F1}): the preview has {preview:F1}");
        KeepEvidence("hdr-" + transfer, clip, result.ArtworkKey is { } key ? await File.ReadAllBytesAsync(artwork.OriginalPath(key)) : null);

        // Without a validated CPU tone mapper: no preview at all (never a washed-out picture).
        var none = await GenerateAsync(file, "hdr-none-" + transfer, toneMap: false);
        none.Artwork.Dispose();
        none.Result.Kind.Should().Be(MediaJobResultKind.Unavailable);
        artwork.Dispose();
    }

    /******************************************************************
     *  Resume frames
     ******************************************************************/

    /// <summary>
    ///     A clip whose colour changes every second at x.5 s (index ⌊t + 0.5⌋ + 1) with a keyframe on every whole second of its own
    ///     time, remuxed to start <paramref name="offset"/> seconds in.
    /// </summary>
    private string ColourClip(string name, double offset, string format)
    {
        var directory = media.NewDirectory("resume-" + Path.GetFileNameWithoutExtension(name));
        var plain = Path.Combine(directory, "plain.mkv");
        var source = "color=c=black:s=320x180:r=24:d=20,format=gbrp," +
                     "geq=r='mod((floor(T+0.5)+1)*53\\,256)':g='mod((floor(T+0.5)+1)*101\\,256)':b='mod((floor(T+0.5)+1)*197\\,256)',format=yuv420p";
        Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source, "-c:v", "libx264", "-preset", "ultrafast",
                                          "-bf", "2", "-g", "24", "-keyint_min", "24", "-sc_threshold", "0", "-pix_fmt", "yuv420p", plain]);
        var path = Path.Combine(directory, name);
        Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-i", plain, "-c", "copy",
                                          "-output_ts_offset", offset.ToString(CultureInfo.InvariantCulture), "-f", format, path]);
        return path;
    }

    private static (double R, double G, double B) Colour(int index) => (index * 53 % 256, index * 101 % 256, index * 197 % 256);

    [FfmpegTheory]
    [InlineData("lead.mp4", 1.4, "mp4", 7.8)]           // stored 7.8 → PTS 9.2 → keyframe 8.4 (clip time 7): colour 8
    [InlineData("late.ts", 600.0, "mpegts", 7.8)]        // stored 7.8 → PTS start + 7.8 → keyframe start + 7 (clip time 7): colour 8
    public async Task A_resume_frame_shows_the_keyframe_at_or_before_the_stored_position_from_the_container_start(string name, double offset, string format, double stored)
    {
        var file = await ProbeAsync(ColourClip(name, offset, format));
        file.StartTimeSeconds.Should().BeGreaterThanOrEqualTo(offset - 0.01, "the clip starts {0} s in (MPEG-TS adds its mux delay)", offset);
        offset = file.StartTimeSeconds!.Value;
        var metadata = media.NewDirectory("resume-meta-" + Path.GetFileNameWithoutExtension(name));
        var keyframes = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        using var artwork = new ArtworkStoreHarness();
        var contexts = new NullContexts();
        var generator = new ResumeFrameGenerator(contexts, keyframes, new ResumeFrameOptions(), artwork.Store);
        var plan = ResumeFramePlan.For(file, stored)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.ResumeFrame, LibraryFileId = file.Id, ContentKey = plan.ContentKey(1, 2, file), State = MediaAssetState.Running,
            ParamsJson = plan.ToJson(), UrlKey = TrickplayLayout.NewUrlKey(), Units = 2, PlayerUserId = 1, CatalogItemId = 2, PositionSeconds = stored,
        };
        var job = new Job(asset, file, Directory.CreateDirectory(Path.Combine(metadata, ".scratch")).FullName);
        var result = await generator.RunAsync(job, CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        job.Nice.Should().OnlyContain(n => n == null || n == 19);
        var keyframe = JsonNode.Parse(result.ParamsJson!)!["keyframe"]!.GetValue<double>();
        keyframe.Should().BeApproximately(offset + Math.Floor(stored), 0.05, "the keyframe at or before start + stored (never the nearer one after it)");

        using var bitmap = SKBitmap.Decode(await File.ReadAllBytesAsync(artwork.OriginalPath(result.ArtworkKey!)))!;
        (bitmap.Width, bitmap.Height).Should().Be((320, 180), "never above the source");
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var y = 20; y < 160; y += 7)
            for (var x = 20; x < 300; x += 7) { var c = bitmap.GetPixel(x, y); r += c.Red; g += c.Green; b += c.Blue; n++; }
        var mean = (R: r / n, G: g / n, B: b / n);
        double Distance((double R, double G, double B) a, (double R, double G, double B) c) => (Math.Abs(a.R - c.R) + Math.Abs(a.G - c.G) + Math.Abs(a.B - c.B)) / 3;
        var right = (int)Math.Floor(stored) + 1;
        Distance(mean, Colour(right)).Should().BeLessThan(12, "colour {0} is the keyframe at clip time {1}", right, Math.Floor(stored));
        // The wrong conventions would show other colours: the stored position as PTS (no container start), or the nearest keyframe.
        var asPts = offset > stored ? 1 : (int)Math.Floor(stored - offset) + 1;
        Distance(mean, Colour(asPts)).Should().BeGreaterThan(20, "not the keyframe of the stored position read as source PTS");
        Distance(mean, Colour(right + 1)).Should().BeGreaterThan(20, "not the nearer keyframe after the position");
        if (!string.IsNullOrEmpty(Evidence))
        {
            Directory.CreateDirectory(Evidence);
            await File.WriteAllBytesAsync(Path.Combine(Evidence, "resume-" + Path.GetFileNameWithoutExtension(name) + ".jpg"), await File.ReadAllBytesAsync(artwork.OriginalPath(result.ArtworkKey!)));
        }
    }

    /// <summary> A context factory that is never used (the generator's run needs none; its hooks are tested over a real database). </summary>
    private sealed class NullContexts : Microsoft.EntityFrameworkCore.IDbContextFactory<MediaServerDbContext>
    {
        public MediaServerDbContext CreateDbContext() => throw new InvalidOperationException("no database in this test");
    }

    /******************************************************************
     *  Encode limits by CPU time (stand-in ffmpegs: bash scripts around the real one, POSIX only)
     ******************************************************************/

    /// <summary> An ffmpeg stand-in that runs <paramref name="encode"/> before the preview's x264 encodes (other ffmpegs run at once). </summary>
    private string EncodeScript(string name, string encode)
    {
        var path = Path.Combine(media.NewDirectory("preview-scripts-" + name), name + ".sh");
        File.WriteAllText(path, "#!/bin/bash\nFFMPEG='" + PlaybackBinaries.FfmpegPath.Replace("'", "'\\''", StringComparison.Ordinal) + "'\n"
                                + "case \" $* \" in *\" libx264 \"*) " + encode + " ;; esac\nexec \"$FFMPEG\" \"$@\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary> A one-window plan of a plain 66 s clip of <paramref name="size"/> (one encode). </summary>
    private async Task<(LibraryFile File, PreviewPlan Plan)> PlainAsync(string name, string size = "640x360")
    {
        var file = await ProbeAsync(Compose(name, size, [("testsrc2", 66)]));
        return (file, PreviewPlan.For(file)! with { RangeStart = 30, RangeEnd = 30 });
    }

    [FfmpegFact]
    public async Task The_encoded_clip_is_measured_with_the_jobs_own_ffprobe()
    {
        // The length of an encoded clip is read with the job's ffprobe (not PlaybackBinaries.FfprobePath, past the job's binaries),
        // so a stand-in can take its place: one that reports 1 s makes the clip one that ended early, and the real one finds the
        // whole clip.
        if (OperatingSystem.IsWindows()) return;
        var (file, plan) = await PlainAsync("clip-ffprobe.mkv");
        var log = Path.Combine(media.NewDirectory("preview-scripts-short-probe"), "runs.log");
        var shortProbe = Path.Combine(Path.GetDirectoryName(log)!, "ffprobe");
        File.WriteAllText(shortProbe, "#!/bin/sh\necho run >> '" + log + "'\necho 1.000000\n");
        File.SetUnixFileMode(shortProbe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var (cut, _, _, cutArtwork, _) = await GenerateAsync(file, "clip-ffprobe-short", plan, ffprobe: shortProbe);
        cut.Kind.Should().Be(MediaJobResultKind.Failed, "the stand-in measured 1 s");
        cut.Error.Should().Contain("ended early (1 s of");
        File.ReadAllLines(log).Should().NotBeEmpty("the job's ffprobe measured the clip");
        cutArtwork.Dispose();

        var (whole, _, _, artwork, _) = await GenerateAsync(file, "clip-ffprobe-real", plan);
        whole.Kind.Should().Be(MediaJobResultKind.Ready, whole.Error);
        artwork.Dispose();
    }

    [FfmpegFact]
    public async Task An_encode_that_gets_no_cpu_for_longer_than_the_stall_limit_still_finishes()
    {
        // A stall clock running from spawn in wall-clock time would make an encode at nice 19 that waits for CPU (first frame
        // after 28–379 s under a measured starvation) a counted failure. The stand-in sleeps 10 s first — longer
        // than the stall limit (8 s of CPU), which is above the CPU x264 needs for its first frame (decode, analysis, lookahead) and
        // below what the whole 1080p encode uses: so a moving frame count must count as progress too.
        var (file, plan) = await PlainAsync("encode-slow-start.mkv", "1920x1080");
        var clock = Stopwatch.StartNew();
        var (result, _, _, artwork, _) = await GenerateAsync(file, "encode-slow-start", plan, options: new PreviewOptions { StallCpu = TimeSpan.FromSeconds(8) },
                                                             ffmpeg: EncodeScript("sleep-first", "sleep 10"));
        clock.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(10));
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        artwork.Dispose();
    }

    [FfmpegFact]
    public async Task An_encode_that_makes_no_progress_for_the_idle_limit_is_deferred_and_one_that_spins_is_a_failure()
    {
        var (file, plan) = await PlainAsync("encode-limits.mkv");
        // Starved (or blocked on its file) for the whole idle limit: deferred, not an attempt, nothing published.
        var clock = Stopwatch.StartNew();
        var starved = () => GenerateAsync(file, "encode-starved", plan, options: new PreviewOptions { IdleTimeout = TimeSpan.FromSeconds(1) },
                                          ffmpeg: EncodeScript("sleep-long", "sleep 120"));
        var deferred = (await starved.Should().ThrowAsync<MediaJobInterruptedException>()).Which;
        deferred.Reason.Should().Be(MediaJobInterruption.Deferred);
        deferred.Advanced.Should().BeFalse("no frame came: it counts toward the in-a-row limit");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));

        // Using CPU without moving its frame count: stuck, a failed attempt.
        var (result, job, generator, artwork, _) = await GenerateAsync(file, "encode-spinning", plan, options: new PreviewOptions { StallCpu = TimeSpan.FromMilliseconds(300) },
                                                                       ffmpeg: EncodeScript("spin", "while :; do :; done"));
        result.Kind.Should().Be(MediaJobResultKind.Failed);
        result.Error.Should().Contain("stalled");
        File.Exists(generator.PreviewPath(job.Asset.UrlKey!)).Should().BeFalse();
        artwork.Dispose();
    }

    /// <summary> <paramref name="text"/> as one single-quoted bash word. </summary>
    private static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static (double R, double G, double B) BitmapMean(SKBitmap bitmap, int x0, int y0, int width, int height)
    {
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var y = y0 + height / 10; y < y0 + height * 9 / 10; y += 4)
            for (var x = x0 + width / 10; x < x0 + width * 9 / 10; x += 4) { var c = bitmap.GetPixel(x, y); r += c.Red; g += c.Green; b += c.Blue; n++; }
        return (r / n, g / n, b / n);
    }

    private static (double R, double G, double B) MeanRgb(byte[] rgb)
    {
        double r = 0, g = 0, b = 0;
        var pixels = rgb.Length / 3;
        for (var i = 0; i + 2 < rgb.Length; i += 3) { r += rgb[i]; g += rgb[i + 1]; b += rgb[i + 2]; }
        return (r / pixels, g / pixels, b / pixels);
    }

    /// <summary> Mean RGB of the frame ffmpeg presents at source PTS <paramref name="pts"/> (decoded from the start with <c>-copyts</c>: no seek). </summary>
    private static (double R, double G, double B) GrabMeanOfFrame(string path, double pts)
    {
        var at = (pts - 0.0005).ToString("0.000000", CultureInfo.InvariantCulture);
        var raw = Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-copyts", "-i", path, "-vf", $"select='gte(t\\,{at})',scale=64:36", "-frames:v", "1",
                                                   "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"]);
        raw.Length.Should().BeGreaterThan(0, $"a frame at {pts}");
        return MeanRgb(raw);
    }

    private static double Distance((double R, double G, double B) a, (double R, double G, double B) b)
        => (Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B)) / 3;

    /// <summary>
    ///     A job context over a probed file. With <see cref="WatchesFile"/> it answers the service's file looks
    ///     (<see cref="IMediaJobContext.FileUnreachableSightings"/>) from the file's existence, as the service's look does.
    /// </summary>
    private sealed class GeneratorJob(MediaAsset asset, LibraryFile file, string scratch, string? ffmpeg, bool lowest) : IMediaJobContext
    {
        private long _sightings;

        public MediaAsset Asset { get; } = asset;
        public LibraryFile File { get; } = file;
        public string ScratchDirectory { get; } = scratch;
        public string FfmpegPath => ffmpeg ?? PlaybackBinaries.FfmpegPath;
        public string FfprobePath => PlaybackBinaries.FfprobePath;
        public bool WatchesFile { get; init; }

        public void Adopt(Process process)
        {
            if (lowest) BackgroundProcessPriority.Apply(process);
        }

        public Task StepAsync(int unitsDone, long bytes, CancellationToken cancellationToken) => Task.CompletedTask;

        public long FileUnreachableSightings(bool lookNow = false)
        {
            if (WatchesFile && lookNow && !System.IO.File.Exists(File.Path)) Interlocked.Increment(ref _sightings);
            return Interlocked.Read(ref _sightings);
        }
    }

    /// <summary> A job of <paramref name="asset"/> with its own scratch folder under <paramref name="metadata"/>. </summary>
    private static GeneratorJob JobOf(MediaAsset asset, LibraryFile file, string metadata, string? ffmpeg = null, bool watchesFile = false, bool lowest = true)
        => new(asset, file, Directory.CreateDirectory(Path.Combine(metadata, ".scratch")).FullName, ffmpeg, lowest) { WatchesFile = watchesFile };

    /// <summary>
    ///     A clip whose colour changes every second at x.5 s (index ⌊t + 0.5⌋ + 1, never black) at <paramref name="fps"/> with a
    ///     keyframe every <paramref name="gop"/> frames and <paramref name="bframes"/> B-frames, optionally with a stereo AAC track
    ///     (as long as the video, or <paramref name="audioSeconds"/>); an MPEG-TS for a <c>.ts</c> name.
    /// </summary>
    private string GopColourClip(string name, string size, double seconds, int fps = 24, int gop = 24, int bframes = 2, bool audio = false, double? audioSeconds = null)
    {
        var path = Path.Combine(media.NewDirectory("generator-" + Path.GetFileNameWithoutExtension(name)), name);
        var length = seconds.ToString(CultureInfo.InvariantCulture);
        var source = $"color=c=black:s={size}:r={fps}:d={length},format=gbrp," +
                     "geq=r='mod((floor(T+0.5)+1)*53\\,256)':g='mod((floor(T+0.5)+1)*101\\,256)':b='mod((floor(T+0.5)+1)*197\\,256)',format=yuv420p";
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source };
        if (audio || audioSeconds != null)
            args.AddRange(["-f", "lavfi", "-i", $"sine=f=300:r=48000:d={(audioSeconds ?? seconds).ToString(CultureInfo.InvariantCulture)}"]);
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-bf", bframes.ToString(CultureInfo.InvariantCulture), "-g", gop.ToString(CultureInfo.InvariantCulture),
                       "-keyint_min", gop.ToString(CultureInfo.InvariantCulture), "-sc_threshold", "0", "-pix_fmt", "yuv420p"]);
        if (audio || audioSeconds != null) args.AddRange(["-c:a", "aac", "-ac", "2"]);
        if (name.EndsWith(".ts", StringComparison.Ordinal)) args.AddRange(["-f", "mpegts"]);
        args.Add(path);
        Run(PlaybackBinaries.FfmpegPath, args);
        return path;
    }

    /// <summary> An ffmpeg stand-in: a bash script around the real ffmpeg (<c>$FFMPEG</c>). </summary>
    private string ScratchScript(string name, string body)
    {
        var path = Path.Combine(media.NewDirectory("generator-scripts-" + name), name + ".sh");
        File.WriteAllText(path, "#!/bin/bash\nFFMPEG=" + Quote(PlaybackBinaries.FfmpegPath) + "\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /******************************************************************
     *  MPEG-TS keyframes read again with a longer tail
     ******************************************************************/

    /// <summary>
    ///     The keyframes of <paramref name="path"/> (a searched-seek container) that one first-pass decode — entries 0.5 s before to
    ///     <see cref="KeyframeDecoder.EntryTail"/> past each keyframe, the decoder's argv — gives no frame of their own.
    /// </summary>
    private List<double> FirstPassMisses(string path, IReadOnlyList<double> keyframes)
    {
        var list = Path.Combine(media.NewDirectory("generator-first-pass"), "first.ffconcat");
        File.WriteAllText(list, KeyframeDecoder.ConcatList(path, keyframes, Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.SearchSeekMargin));
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in KeyframeDecoder.Arguments(list, "scale=64:36,format=gray", "gray")) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = process.StandardError.ReadToEnd();
        stdout.Wait();
        process.WaitForExit();
        var times = stderr.Split('\n').Where(l => l.Contains("pts_time:", StringComparison.Ordinal))
                          .Select(l => double.Parse(l.Split("pts_time:")[1].Split(' ')[0], CultureInfo.InvariantCulture)).ToList();
        return keyframes.Where((k, i) =>
        {
            var own = k - Math.Max(0, k - Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.SearchSeekMargin);
            return !times.Any(t => Math.Abs(t - i * KeyframeDecoder.EntrySpacing - own) < 0.02);
        }).ToList();
    }

    /// <summary> A 12 fps MPEG-TS with a keyframe every 2 s, no B-frames (a keyframe's DTS is its PTS) and an AAC track. </summary>
    private async Task<(string Path, LibraryFile File, double[] Keyframes, List<double> Missed)> LowRateTsAsync(string name)
    {
        var path = GopColourClip(name, "320x180", 60, fps: 12, gop: 24, bframes: 0, audio: true);
        var file = await ProbeAsync(path);
        KeyframeDecoder.MarginOf(file).Should().Be(Snacks.MediaServer.Playback.Timeline.PlaybackTimeline.SearchSeekMargin, "MPEG-TS seeks by timestamp search");
        var keyframes = PlaybackTestMedia.ProbeKeyframes(path);
        keyframes.Length.Should().Be(30);
        // The test is only worth something if the short first pass misses keyframes here (measured: 17 of 30 with this muxing).
        var missed = FirstPassMisses(path, keyframes);
        missed.Should().NotBeEmpty("an entry ending 0.05 s past its keyframe ends before the TS demuxer hands out that keyframe's picture");
        return (path, file, keyframes, missed);
    }

    /// <summary> A resume-frame asset of <paramref name="file"/> at stored position <paramref name="stored"/>, with its generator and artwork store. </summary>
    private (ResumeFrameGenerator Generator, ArtworkStoreHarness Artwork, MediaAsset Asset, string Metadata) ResumeFrame(LibraryFile file, double stored, string label)
    {
        var metadata = media.NewDirectory("generator-resume-" + label);
        var artwork = new ArtworkStoreHarness();
        _artwork.Add(artwork);
        var generator = new ResumeFrameGenerator(new NullContexts(), new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata),
                                                 new ResumeFrameOptions(), artwork.Store);
        var plan = ResumeFramePlan.For(file, stored)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.ResumeFrame, LibraryFileId = file.Id, ContentKey = plan.ContentKey(1, 2, file), State = MediaAssetState.Running,
            ParamsJson = plan.ToJson(), UrlKey = TrickplayLayout.NewUrlKey(), Units = 2, PlayerUserId = 1, CatalogItemId = 2, PositionSeconds = stored,
        };
        return (generator, artwork, asset, metadata);
    }

    /******************************************************************
     *  A preview encode cut short is never published
     ******************************************************************/

    /// <summary>
    ///     A preview job of a 66 s test pattern (detailed and moving, so stage 1 ranks its windows; no stage-2 detectors) with its
    ///     generator.
    /// </summary>
    private async Task<(PreviewGenerator Generator, MediaAsset Asset, LibraryFile File, string Path, string Metadata)> PreviewAsync(string label)
    {
        var path = Path.Combine(media.NewDirectory("generator-preview-source-" + label), "preview-" + label + ".mkv");
        Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=66", "-c:v", "libx264", "-preset", "ultrafast",
                                          "-g", "48", "-pix_fmt", "yuv420p", path]);
        var file = await ProbeAsync(path);
        var metadata = media.NewDirectory("generator-preview-" + label);
        var artwork = new ArtworkStoreHarness();
        _artwork.Add(artwork);
        var options = new PreviewOptions
        {
            MetadataPathOverride = metadata, ToneMapAvailableOverride = (_, _) => Task.FromResult(false), DetectorsOverride = new PreviewPlan.Detectors(false, false, false),
        };
        var generator = new PreviewGenerator(new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata), options, artwork.Store);
        var plan = PreviewPlan.For(file)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.Preview, LibraryFileId = file.Id, ContentKey = plan.ContentKey(file), FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = PreviewPlan.GeneratorVersion, State = MediaAssetState.Running, ParamsJson = plan.ToJson(), UrlKey = TrickplayLayout.NewUrlKey(),
            Units = PreviewGenerator.Units,
        };
        return (generator, asset, file, path, metadata);
    }

    /// <summary> An ffmpeg stand-in whose preview encode (the libx264 run) reads 12 s of its 20 s window and exits 0, then runs <paramref name="after"/>. </summary>
    private string ShortEncodeScript(string name, string after)
        => ScratchScript(name, "args=(\"$@\")\n"
                        + "case \" $* \" in *\" libx264 \"*)\n"
                        + "  for i in \"${!args[@]}\"; do if [ \"${args[$i]}\" = \"-t\" ]; then args[$((i + 1))]=12; break; fi; done\n"
                        + "  \"$FFMPEG\" \"${args[@]}\"\n  code=$?\n" + after + "\n  exit $code ;;\n"
                        + "esac\nexec \"$FFMPEG\" \"$@\"");

    // A resume frame or a preview whose file is gone when its decode starts is deferred, never failed or refused; a preview encode
    // a read error cut short is deferred and publishes nothing. The ffmpeg stand-ins are bash scripts around the real one (POSIX only).
    [FfmpegFact]
    public async Task A_resume_frame_whose_file_is_gone_when_its_decode_starts_is_deferred_and_made_once_it_is_back()
    {
        // The same guard covers the resume frame: its one entry cannot be opened — never a counted "the keyframe could not be
        // decoded" failure.
        var path = GopColourClip("resume-gone.mkv", "320x180", 40, audio: true);
        var file = await ProbeAsync(path);
        var (generator, artwork, asset, metadata) = ResumeFrame(file, 12.3, "gone");
        var gone = ScratchScript("resume-gone", "mv -- " + Quote(path) + " " + Quote(path + ".away") + "\nexec \"$FFMPEG\" \"$@\"");
        try
        {
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, gone), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "a missing file is not an undecodable keyframe");
            deferred.Advanced.Should().BeFalse("nothing came out (counted in a row)");
            artwork.Originals().Should().BeEmpty();
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
        }

        var result = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        JsonNode.Parse(result.ParamsJson!)!["keyframe"]!.GetValue<double>().Should().BeApproximately(12, 0.05);
    }

    [FfmpegFact]
    public async Task A_preview_whose_file_is_gone_when_its_keyframe_samples_start_is_deferred_not_refused()
    {
        // Stage 1 (the luma samples) with the file gone must not rank windows from no samples at all (that would answer "no window
        // passed the picture checks" — Unavailable, never tried again for this version).
        var path = GopColourClip("preview-gone.mkv", "640x360", 66);
        var file = await ProbeAsync(path);
        var metadata = media.NewDirectory("generator-preview-gone");
        var artwork = new ArtworkStoreHarness();
        _artwork.Add(artwork);
        var options = new PreviewOptions { MetadataPathOverride = metadata, ToneMapAvailableOverride = (_, _) => Task.FromResult(false) };
        var generator = new PreviewGenerator(new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata), options, artwork.Store);
        var plan = PreviewPlan.For(file)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.Preview, LibraryFileId = file.Id, ContentKey = plan.ContentKey(file), FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = PreviewPlan.GeneratorVersion, State = MediaAssetState.Running, ParamsJson = plan.ToJson(), UrlKey = TrickplayLayout.NewUrlKey(),
            Units = PreviewGenerator.Units,
        };
        var gone = ScratchScript("preview-gone", "case \" $* \" in *\" concat \"*) mv -- " + Quote(path) + " " + Quote(path + ".away") + " ;; esac\nexec \"$FFMPEG\" \"$@\"");
        try
        {
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, gone), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "windows are never ranked from a pass its file cut short");
            Directory.Exists(generator.PreviewRoot).Should().BeFalse("no encode ran");
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
        }
    }

    [FfmpegFact]
    public async Task A_resume_frame_at_a_keyframe_the_short_entry_misses_is_made_and_shows_that_keyframe()
    {
        // A resume frame at 237.99 s of a 12 fps TS must not fail as a counted attempt ("could not be decoded").
        var (path, file, _, missed) = await LowRateTsAsync("resume-12fps.ts");
        var keyframe = missed[missed.Count / 2];
        var stored = keyframe - file.StartTimeSeconds!.Value + 0.3;                // a stored position counts from the container start
        var (generator, artwork, asset, metadata) = ResumeFrame(file, stored, "12fps");
        var result = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        JsonNode.Parse(result.ParamsJson!)!["keyframe"]!.GetValue<double>().Should().BeApproximately(keyframe, 0.01, "the keyframe at or before the position");
        using var picture = SKBitmap.Decode(await File.ReadAllBytesAsync(artwork.OriginalPath(result.ArtworkKey!)))!;
        Distance(BitmapMean(picture, 0, 0, picture.Width, picture.Height), GrabMeanOfFrame(path, keyframe)).Should().BeLessThan(12, "the frame shows that keyframe");
    }

    [FfmpegFact]
    public async Task A_preview_encode_a_read_error_cut_short_is_deferred_and_publishes_nothing()
    {
        // With its volume gone 5 s into a 20 s window ffmpeg logs "Error during demuxing: Input/output error", exits 0 and leaves a
        // valid 16.3 s clip, which must not be published Ready (with a ResultJson of 20 s). The stand-in makes the same short clip.
        var (generator, asset, file, _, metadata) = await PreviewAsync("read-error");
        var shortEncode = ShortEncodeScript("preview-read-error", "  echo '[in#0/matroska,webm @ 0x6000] Error during demuxing: Input/output error' >&2");
        var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, shortEncode), CancellationToken.None))
                                           .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
        deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "a read error is the file being out of reach, not the window");
        deferred.Advanced.Should().BeFalse();
        Directory.Exists(generator.PreviewRoot).Should().BeFalse("nothing reaches previews/");

        var whole = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
        whole.Kind.Should().Be(MediaJobResultKind.Ready, whole.Error);
        Directory.EnumerateFiles(generator.PreviewRoot, "*.mp4", SearchOption.AllDirectories).Should().ContainSingle("the whole clip is published");
    }

    [FfmpegFact]
    public async Task A_preview_encode_cut_short_while_its_file_was_out_of_reach_is_deferred_and_one_cut_short_otherwise_fails()
    {
        // The job's look: the clip is short and stderr said nothing, but the file was found out of reach when the encode ended.
        var (generator, asset, file, path, metadata) = await PreviewAsync("away");
        var away = ShortEncodeScript("preview-away", "  mv -- " + Quote(path) + " " + Quote(path + ".away"));
        try
        {
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, away, watchesFile: true), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred);
            Directory.Exists(generator.PreviewRoot).Should().BeFalse();
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
        }

        // Neither signal: a clip that ends early is a failure (the window cannot be made), never a short preview.
        var quiet = ShortEncodeScript("preview-quiet", "  :");
        var failed = await generator.RunAsync(JobOf(asset, file, metadata, quiet, watchesFile: true), CancellationToken.None);
        failed.Kind.Should().Be(MediaJobResultKind.Failed);
        failed.Error.Should().Contain("ended early");
        Directory.Exists(generator.PreviewRoot).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task A_preview_whose_re_encode_a_read_error_cut_short_is_deferred_and_publishes_nothing()
    {
        // The one re-encode of a clip over the player's size limit is held to the same rule as the first encode. The stand-in makes
        // the first encode whole and over 12 MiB (a free box after the clip's boxes), and the re-encode 12 s of its 20 s window with
        // ffmpeg's read error, exit 0 — a small, valid clip that would otherwise be published.
        var (generator, asset, file, _, metadata) = await PreviewAsync("re-encode");
        var maxrate = (int rate) => " -maxrate " + rate.ToString(CultureInfo.InvariantCulture) + "k ";
        var script = ScratchScript("preview-re-encode", "args=(\"$@\")\n"
                     + "case \" $* \" in\n"
                     + "  *\"" + maxrate(PreviewPlan.RateKbps) + "\"*)\n"
                     + "    \"$FFMPEG\" \"$@\"\n    code=$?\n    out=\"${args[${#args[@]}-1]}\"\n"
                     + "    printf '\\000\\300\\102\\100free' >> \"$out\"\n    head -c 12599864 /dev/zero >> \"$out\"\n    exit $code ;;\n"
                     + "  *\"" + maxrate(PreviewPlan.FallbackRateKbps) + "\"*)\n"
                     + "    for i in \"${!args[@]}\"; do if [ \"${args[$i]}\" = \"-t\" ]; then args[$((i + 1))]=12; break; fi; done\n"
                     + "    \"$FFMPEG\" \"${args[@]}\"\n    code=$?\n"
                     + "    echo '[in#0/matroska,webm @ 0x6000] Error during demuxing: Input/output error' >&2\n    exit $code ;;\n"
                     + "esac\nexec \"$FFMPEG\" \"$@\"");
        var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, script), CancellationToken.None))
                                           .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
        deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "the re-encode could not read the file to the end of its window");
        deferred.Advanced.Should().BeFalse();
        deferred.Message.Should().Contain("re-encode");
        Directory.Exists(generator.PreviewRoot).Should().BeFalse("nothing reaches previews/");
    }
}
