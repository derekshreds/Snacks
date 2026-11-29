using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.Services;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Trickplay with the real (bundled) ffmpeg: each tile shows the picture at its
///     session time (compared with an ffmpeg grab at that time) for an MP4 starting at 0, a Matroska starting 3 s in (source PTS
///     timeline) and an MPEG-TS whose clock starts at 3601.4 s (zero-based timeline, searched seeks); HDR tiles are tone-mapped
///     to SDR; anamorphic and scope pictures keep their display aspect and fill their tiles; no tile is missing; ffmpeg runs at
///     the lowest priority; the orphan sweep deletes only files the generator named. Synthetic lavfi clips.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class TrickplayExecutionTests(PlaybackTestMedia media)
{
    /// <summary> A job context over a probed file, recording its steps and the nice value of its ffmpeg. </summary>
    private sealed class Job(MediaAsset asset, LibraryFile file, string scratch, string? ffmpeg = null) : IMediaJobContext
    {
        public MediaAsset Asset { get; } = asset;
        public LibraryFile File { get; } = file;
        public string ScratchDirectory { get; } = scratch;
        public string FfmpegPath => ffmpeg ?? PlaybackBinaries.FfmpegPath;
        public string FfprobePath => PlaybackBinaries.FfprobePath;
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

    /// <summary> The probed library row of a clip (container, start, picture facts). </summary>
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

    /// <summary>
    ///     A clip whose colour changes every second at x.5 s (index ⌊t + 0.5⌋ + 1, never black) with a keyframe on every whole second,
    ///     so a tile one second off shows another colour, while ±21 ms (the AAC-grid origin) does not.
    /// </summary>
    private string ColourClip(string name, string size = "320x180", double seconds = 60, string? sar = null, params string[] tail)
    {
        var path = Path.Combine(media.NewDirectory("trickplay-" + Path.GetFileNameWithoutExtension(name)), name);
        var colour = "mod((floor(T+0.5)+1)*53\\,256)";
        var source = $"color=c=black:s={size}:r=24:d={seconds.ToString(CultureInfo.InvariantCulture)},format=gbrp," +
                     $"geq=r='{colour}':g='mod((floor(T+0.5)+1)*101\\,256)':b='mod((floor(T+0.5)+1)*197\\,256)',format=yuv420p" + (sar == null ? "" : ",setsar=" + sar);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source, "-c:v", "libx264", "-preset", "ultrafast",
                                      "-bf", "2", "-g", "24", "-keyint_min", "24", "-sc_threshold", "0", "-pix_fmt", "yuv420p" };
        args.AddRange(tail);
        args.Add(path);
        Run(PlaybackBinaries.FfmpegPath, args);
        return path;
    }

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

    /// <summary> Runs the generator over <paramref name="file"/> on the timeline shifted by <paramref name="shift"/>. </summary>
    private async Task<(TrickplayLayout Layout, List<SKBitmap> Sheets, Job Job, TrickplayGenerator Generator)> GenerateAsync(LibraryFile file, double shift, string label,
                                                                                                                         bool toneMap = false)
    {
        var metadata = media.NewDirectory("trickplay-meta-" + label);
        var keyframes = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        var generator = new TrickplayGenerator(keyframes, new TrickplayOptions
        {
            MetadataPathOverride = metadata, ToneMapAvailableOverride = (_, _) => Task.FromResult(toneMap),
        });
        var source = TrickplaySource.Of(file);
        var layout = TrickplayLayout.For(source, shift)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.Trickplay, LibraryFileId = file.Id, ContentKey = layout.ContentKey(source), FileSize = file.Size, FileMtime = file.Mtime,
            TimelineShift = shift, GeneratorVersion = TrickplayLayout.GeneratorVersion, State = MediaAssetState.Running, ParamsJson = layout.ToJson(),
            UrlKey = TrickplayLayout.NewUrlKey(), Units = layout.Sheets,
        };
        var job = new Job(asset, file, Directory.CreateDirectory(Path.Combine(metadata, ".scratch")).FullName);
        var result = await generator.RunAsync(job, CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        generator.MissingTiles.Should().Be(0, "every tick's keyframe decoded");
        job.Steps.Should().StartWith(0).And.EndWith(layout.Sheets).And.BeInAscendingOrder("a step boundary before every sheet");
        var sheets = new List<SKBitmap>();
        long bytes = 0;
        foreach (var key in TrickplayGenerator.SheetKeys(asset))
        {
            var data = await File.ReadAllBytesAsync(generator.SheetPath(key));
            data.AsSpan(0, 3).ToArray().Should().Equal(new byte[] { 0xFF, 0xD8, 0xFF }, "a JPEG");
            data.Length.Should().BeLessThan(8 * 1024 * 1024, "the player shell refuses images over 8 MB");
            bytes += data.Length;
            var bitmap = SKBitmap.Decode(data)!;
            (bitmap.Width, bitmap.Height).Should().Be((layout.SheetWidth, layout.SheetHeight), "a full grid, whatever the sheet's fill");
            sheets.Add(bitmap);
        }
        result.Bytes.Should().Be(bytes);
        return (layout, sheets, job, generator);
    }

    /// <summary> Mean RGB of a tile region (sampled), from a sheet. </summary>
    private static (double R, double G, double B) TileMean(TrickplayLayout layout, List<SKBitmap> sheets, int tick, double fromX = 0.1, double toX = 0.9)
    {
        var sheet = sheets[tick / layout.PerSheet];
        var cell = tick % layout.PerSheet;
        var x0 = cell % layout.Columns * layout.TileWidth;
        var y0 = cell / layout.Columns * layout.TileHeight;
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var y = (int)(layout.TileHeight * 0.1); y < layout.TileHeight * 0.9; y += 4)
            for (var x = (int)(layout.TileWidth * fromX); x < layout.TileWidth * toX; x += 4)
            {
                var c = sheet.GetPixel(x0 + x, y0 + y);
                r += c.Red; g += c.Green; b += c.Blue; n++;
            }
        return (r / n, g / n, b / n);
    }

    /// <summary>
    ///     Mean RGB of the frame ffmpeg presents at source PTS <paramref name="pts"/>: the first frame at or after it, decoded from
    ///     the start of the (short) clip with the file's own timestamps (<c>-copyts</c>) — no seek, so neither a timestamp-searched
    ///     container (MPEG-TS) nor the CLI's seek adjustments (a late-starting Matroska) can move the reference.
    /// </summary>
    private static (double R, double G, double B) GrabMean(string path, double pts)
    {
        string Seconds(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
        var raw = Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-copyts", "-i", path,
                                                   "-vf", $"select='gte(t\\,{Seconds(pts - 0.0005)})',scale=64:36", "-frames:v", "1",
                                                   "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"]);
        raw.Length.Should().BeGreaterThan(0, $"a frame at {pts}");
        double r = 0, g = 0, b = 0;
        var pixels = raw.Length / 3;
        for (var i = 0; i < raw.Length; i += 3) { r += raw[i]; g += raw[i + 1]; b += raw[i + 2]; }
        return (r / pixels, g / pixels, b / pixels);
    }

    private static double Distance((double R, double G, double B) a, (double R, double G, double B) b)
        => (Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B)) / 3;

    [FfmpegTheory]
    [InlineData("zero.mp4", new string[0], 0.0)]                                                     // MP4 at 0: t = source PTS
    [InlineData("late3.mkv", new[] { "-output_ts_offset", "3" }, 3.0)]                              // Matroska 3 s in: t = source PTS
    [InlineData("late3600.ts", new[] { "-output_ts_offset", "3600", "-f", "mpegts" }, 3601.4)]     // TS DVR clock: t = PTS − origin
    public async Task Each_tile_shows_the_picture_at_its_session_time(string name, string[] tail, double expectedStart)
    {
        var path = ColourClip(name, tail: tail);
        var file = await ProbeAsync(path);
        file.StartTimeSeconds.Should().BeApproximately(expectedStart, 0.01);
        var source = TrickplaySource.Of(file);
        var shift = source.HlsShift;                                     // what an HLS session's TimelineShift is (Plan.Origin)
        if (!name.EndsWith(".ts", StringComparison.Ordinal)) shift.Should().Be(0, "MP4/Matroska within 10 s keep source PTS (= Direct Play's timeline)");
        else shift.Should().BeApproximately(file.StartTimeSeconds!.Value, 0.022, "TS: the start rounded down to the AAC frame grid");

        var (layout, sheets, job, _) = await GenerateAsync(file, shift, Path.GetFileNameWithoutExtension(name));
        layout.IntervalSeconds.Should().Be(5, "a one-minute clip ticks every 5 s");
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) job.Nice.Should().OnlyContain(n => n == BackgroundProcessPriority.Nice, "ffmpeg runs at nice 19");

        var mismatched = 0;
        var firstFrame = file.StartTimeSeconds ?? 0;
        var lastFrame = PlaybackTestMedia.ProbeFrames(path).Max();     // (a late Matroska's container duration is its end timestamp)
        for (var n = 0; n < layout.Ticks; n++)
        {
            var sessionTime = n * layout.IntervalSeconds;
            if (shift + sessionTime > lastFrame) continue;               // the tile past the content's end repeats its last keyframe
            var tile = TileMean(layout, sheets, n);
            var grab = GrabMean(path, Math.Max(firstFrame, shift + sessionTime));
            Distance(tile, grab).Should().BeLessThan(12, $"tile {n} shows session time {sessionTime} s (source PTS {shift + sessionTime:0.###})");
            // The wrong convention (the other timeline) shows another second wherever the file starts away from its shift.
            var wrongPts = name.EndsWith(".ts", StringComparison.Ordinal) ? sessionTime : (file.StartTimeSeconds ?? 0) + sessionTime;
            if (Math.Abs(wrongPts - (shift + sessionTime)) > 0.5 && wrongPts <= lastFrame && Distance(tile, GrabMean(path, Math.Max(firstFrame, wrongPts))) > 30) mismatched++;
        }
        if (expectedStart > 0) mismatched.Should().BeGreaterThan(layout.Ticks / 2, "the test tells the timelines apart");
        foreach (var sheet in sheets) sheet.Dispose();
    }

    [FfmpegFact]
    public async Task Hdr_tiles_are_tone_mapped_to_sdr()
    {
        PlaybackTestMedia.HasFilter("zscale").Should().BeTrue("the bundled ffmpeg has zscale");
        var file = await ProbeAsync(media.Get("pq-patches.mkv"));
        file.HdrFormat.Should().NotBe(HdrFormat.None);
        var (layout, sheets, _, _) = await GenerateAsync(file, TrickplaySource.Of(file).HlsShift, "pq", toneMap: true);
        layout.ToneMap.Should().BeTrue();
        static double Luma((double R, double G, double B) c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        var dark = Luma(TileMean(layout, sheets, 0, 0.1, 0.4));
        var bright = Luma(TileMean(layout, sheets, 0, 0.6, 0.9));
        dark.Should().BeInRange(PlaybackEncoderRegistry.DarkBand.Low, PlaybackEncoderRegistry.DarkBand.High, "≈ 10 nits stays dark");
        bright.Should().BeInRange(PlaybackEncoderRegistry.BrightBand.Low, PlaybackEncoderRegistry.BrightBand.High,
                                  "203-nit reference white is bright (an untone-mapped PQ picture is ≈ 150)");

        // The same file without a validated CPU tone mapper has no thumbnails at all (never a washed-out picture).
        var metadata = media.NewDirectory("trickplay-meta-pq-none");
        var generator = new TrickplayGenerator(new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata),
                                               new TrickplayOptions { MetadataPathOverride = metadata, ToneMapAvailableOverride = (_, _) => Task.FromResult(false) });
        var asset = new MediaAsset { Id = 2, Kind = MediaAssetKind.Trickplay, ParamsJson = layout.ToJson(), UrlKey = TrickplayLayout.NewUrlKey(), Units = layout.Sheets };
        (await generator.RunAsync(new Job(asset, file, metadata), default)).Kind.Should().Be(MediaJobResultKind.Unavailable);
        foreach (var sheet in sheets) sheet.Dispose();
    }

    [FfmpegTheory]
    [InlineData("720x480", "32/27", 640, 360)]                        // anamorphic 16:9
    [InlineData("480x200", null, 640, 266)]                            // 2.4:1 scope
    [InlineData("240x320", null, 480, 640)]                            // portrait 3:4
    public async Task Tiles_keep_the_display_aspect_and_fill_their_cell(string size, string? sar, int tileWidth, int tileHeight)
    {
        var path = ColourClip("aspect-" + size.Replace('x', '-') + ".mkv", size, seconds: 12, sar: sar);
        var file = await ProbeAsync(path);
        var (layout, sheets, _, _) = await GenerateAsync(file, 0, "aspect-" + size);
        (layout.TileWidth, layout.TileHeight).Should().Be((tileWidth, tileHeight));
        // The picture covers its whole cell: its corners have the clip's colour, not a letterbox.
        var full = TileMean(layout, sheets, 0, 0.0, 1.0);
        var left = TileMean(layout, sheets, 0, 0.0, 0.05);
        var right = TileMean(layout, sheets, 0, 0.95, 1.0);
        Distance(left, full).Should().BeLessThan(10);
        Distance(right, full).Should().BeLessThan(10);
        (full.R + full.G + full.B).Should().BeGreaterThan(100, "colour index 1 is (53, 101, 197)");
        foreach (var sheet in sheets) sheet.Dispose();
    }

    [FfmpegFact]
    public async Task The_sweep_deletes_only_old_sheets_no_asset_names()
    {
        var file = await ProbeAsync(ColourClip("sweep.mkv", seconds: 12));
        var (layout, sheets, job, generator) = await GenerateAsync(file, 0, "sweep");
        foreach (var sheet in sheets) sheet.Dispose();
        var kept = TrickplayGenerator.SheetKeys(job.Asset).Select(generator.SheetPath).ToList();
        kept.Should().HaveCount(layout.Sheets).And.OnlyContain(p => File.Exists(p));

        var orphanKey = TrickplayLayout.SheetKey(TrickplayLayout.NewUrlKey(), 0);
        var orphan = generator.SheetPath(orphanKey);
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        await File.WriteAllBytesAsync(orphan, [1, 2, 3]);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-1));
        var young = generator.SheetPath(TrickplayLayout.SheetKey(TrickplayLayout.NewUrlKey(), 0));
        Directory.CreateDirectory(Path.GetDirectoryName(young)!);
        await File.WriteAllBytesAsync(young, [1, 2, 3]);
        var foreign = Path.Combine(Path.GetDirectoryName(orphan)!, "notes.txt");
        await File.WriteAllTextAsync(foreign, "not ours");
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddHours(-1));
        foreach (var path in kept) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));

        generator.Sweep([job.Asset]).Should().Be(1);
        File.Exists(orphan).Should().BeFalse("an old sheet no asset names");
        File.Exists(young).Should().BeTrue("a young one may belong to an asset being written");
        File.Exists(foreign).Should().BeTrue("never a file the generator did not name");
        kept.Should().OnlyContain(p => File.Exists(p));
        generator.Delete(job.Asset).Should().BeGreaterThan(0);
        kept.Should().OnlyContain(p => !File.Exists(p));
    }

    /******************************************************************
     *  Interlaced sources
     ******************************************************************/

    /// <summary> Mean |row − mean of its neighbours| of a gray picture region: high for an interlaced weave (combing), low otherwise. </summary>
    private static double Comb(Func<int, int, double> luma, int width, int height)
    {
        double sum = 0;
        var n = 0;
        for (var y = 1; y < height - 1; y++)
            for (var x = 0; x < width; x += 2)
            {
                sum += Math.Abs(luma(x, y) - (luma(x, y - 1) + luma(x, y + 1)) / 2);
                n++;
            }
        return sum / n;
    }

    [FfmpegFact]
    public async Task Tiles_of_an_interlaced_source_are_deinterlaced()
    {
        // Arch minor: previews and resume frames deinterlaced, tiles did not (a 1080i DVR recording showed combing / double images).
        var path = media.Get("interlaced.ts");
        var file = await ProbeAsync(path);
        PreviewPlan.IsInterlaced(file.FieldOrder).Should().BeTrue("the fixture is woven top field first");
        var source = TrickplaySource.Of(file);
        var layout = TrickplayLayout.For(source, source.HlsShift)!;
        TrickplayGenerator.Arguments("list.ffconcat", layout, source).Should().Contain(a => a.StartsWith(FfmpegPlaybackArgs.Deinterlacer + ",", StringComparison.Ordinal));
        TrickplayGenerator.Arguments("list.ffconcat", layout, source with { FieldOrder = "progressive" }).Should().NotContain(a => a.Contains("bwdif", StringComparison.Ordinal));

        var (_, sheets, _, _) = await GenerateAsync(file, source.HlsShift, "interlaced");
        const int tick = 1;
        var x0 = tick % layout.Columns * layout.TileWidth;
        var y0 = tick / layout.Columns * layout.TileHeight;
        var tile = Comb((x, y) => { var c = sheets[0].GetPixel(x0 + x, y0 + y); return (c.Red + c.Green + c.Blue) / 3.0; }, layout.TileWidth, layout.TileHeight);
        // The same moment decoded without a deinterlacer, scaled to the tile's size.
        var raw = Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-copyts", "-i", path,
                                                   "-vf", $"select='gte(t\\,{(source.HlsShift + tick * layout.IntervalSeconds).ToString("0.000", CultureInfo.InvariantCulture)})',scale={layout.TileWidth}:{layout.TileHeight}:flags=bicubic",
                                                   "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"]);
        raw.Length.Should().Be(layout.TileWidth * layout.TileHeight);
        var woven = Comb((x, y) => raw[y * layout.TileWidth + x], layout.TileWidth, layout.TileHeight);
        tile.Should().BeLessThan(woven * 0.6, $"deinterlaced tile comb {tile:F2} vs the woven picture's {woven:F2}");
    }

    /******************************************************************
     *  Limits by CPU time (stand-in ffmpegs: bash scripts, POSIX only like every real-ffmpeg suite)
     ******************************************************************/

    /// <summary> An ffmpeg stand-in: a bash script around the real ffmpeg (<c>$FFMPEG</c>). </summary>
    private string Script(string name, string body)
    {
        var path = Path.Combine(media.NewDirectory("trickplay-scripts-" + name), name + ".sh");
        File.WriteAllText(path, "#!/bin/bash\nFFMPEG='" + PlaybackBinaries.FfmpegPath.Replace("'", "'\\''", StringComparison.Ordinal) + "'\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary> One trickplay job over <paramref name="file"/> with <paramref name="options"/> and the ffmpeg at <paramref name="ffmpeg"/>. </summary>
    private (Func<Task<MediaJobResult>> Run, MediaAsset Asset, TrickplayGenerator Generator, TrickplayLayout Layout) NewJob(LibraryFile file, string label,
                                                                                                                            TrickplayOptions options, string? ffmpeg)
    {
        var metadata = media.NewDirectory("trickplay-meta-" + label);
        options.MetadataPathOverride = metadata;
        var keyframes = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        var generator = new TrickplayGenerator(keyframes, options);
        var source = TrickplaySource.Of(file);
        var layout = TrickplayLayout.For(source, source.HlsShift)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.Trickplay, LibraryFileId = file.Id, ContentKey = layout.ContentKey(source), FileSize = file.Size, FileMtime = file.Mtime,
            TimelineShift = source.HlsShift, GeneratorVersion = TrickplayLayout.GeneratorVersion, State = MediaAssetState.Running, ParamsJson = layout.ToJson(),
            UrlKey = TrickplayLayout.NewUrlKey(), Units = layout.Sheets,
        };
        var job = new Job(asset, file, Directory.CreateDirectory(Path.Combine(metadata, ".scratch")).FullName, ffmpeg);
        return (() => generator.RunAsync(job, CancellationToken.None), asset, generator, layout);
    }

    [FfmpegTheory]
    [InlineData("starved.mkv")]                                       // indexed seeks (a margin retry follows a cut-short pass)
    [InlineData("starved.ts")]                                        // searched seeks: no retry — only the first check stands
    public async Task A_sheet_whose_decode_starves_part_way_is_deferred_and_never_published(string name)
    {
        // A decode cut short must not publish its sheet with the missing tiles copied from far neighbours. Here
        // ffmpeg's frames reach the decoder for three tiles, then stop (a starved or blocked process): no frame for the idle limit.
        var path = ColourClip(name, "640x360", seconds: 120, tail: name.EndsWith(".ts", StringComparison.Ordinal) ? ["-f", "mpegts"] : []);
        var file = await ProbeAsync(path);
        var probe = TrickplayLayout.For(TrickplaySource.Of(file), 0)!;
        var bytes = 3L * probe.TileWidth * probe.TileHeight * 4;
        var starving = Script("starve-" + Path.GetExtension(name)[1..], "\"$FFMPEG\" \"$@\" | { head -c " + bytes.ToString(CultureInfo.InvariantCulture) + "; sleep 120; cat; }");
        var (run, asset, generator, layout) = NewJob(file, "starve-" + Path.GetExtension(name)[1..],
                                                             new TrickplayOptions { IdleTimeout = TimeSpan.FromSeconds(1), StallCpu = TimeSpan.FromSeconds(30) }, starving);
        layout.PerSheet.Should().BeGreaterThan(3, "the sheet has tiles the decode never delivered");
        var clock = Stopwatch.StartNew();
        var deferred = (await run.Should().ThrowAsync<MediaJobInterruptedException>()).Which;
        deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "a starved decode is not the file's fault");
        deferred.Advanced.Should().BeTrue("frames came before it starved (not counted in a row)");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "stopped at the idle limit, not after the stand-in's sleep");
        TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)), "no sheet is written from a cut-short decode");
        generator.MissingTiles.Should().Be(0, "nothing was filled from neighbours");
    }

    [FfmpegFact]
    public async Task A_sheet_whose_decode_uses_more_cpu_than_allowed_fails_and_is_never_published()
    {
        // The limit is CPU time, not wall-clock time; reaching it is a failure (it would cost the same again).
        var file = await ProbeAsync(ColourClip("budget.mkv", "640x360", seconds: 120));
        var (run, asset, generator, _) = NewJob(file, "budget", new TrickplayOptions { SheetCpuLimit = TimeSpan.FromMilliseconds(1) }, null);
        var result = await run();
        result.Kind.Should().Be(MediaJobResultKind.Failed);
        result.Error.Should().Contain("more CPU time");
        TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)));
        generator.MissingTiles.Should().Be(0);
    }

    [FfmpegFact]
    public async Task A_stalled_keyframe_decode_is_a_failure_not_a_deferral()
    {
        // A decode that uses CPU without producing a frame is stuck (a failure), never "starved".
        var file = await ProbeAsync(ColourClip("stalled.mkv", seconds: 12));
        var spinning = Script("spin", "while :; do :; done");
        var (run, asset, generator, _) = NewJob(file, "stalled", new TrickplayOptions { StallCpu = TimeSpan.FromMilliseconds(300), IdleTimeout = TimeSpan.FromMinutes(5) },
                                                        spinning);
        var clock = Stopwatch.StartNew();
        var result = await run();
        result.Kind.Should().Be(MediaJobResultKind.Failed, "a stuck ffmpeg is a failed attempt");
        result.Error.Should().Contain("stalled");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(2), "stopped by its CPU time, long before the idle limit");
        TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)));
    }

    [FfmpegFact]
    public async Task A_starved_decode_that_gets_no_cpu_for_longer_than_the_stall_limit_still_finishes()
    {
        // At nice 19 beside busy encoders a decode may wait minutes for its first frame; a wall-clock stall rule would make that a
        // counted failure. Here the stand-in gets no CPU at all for 2 s before the real ffmpeg starts.
        var file = await ProbeAsync(ColourClip("slow-start.mkv", seconds: 12));
        var sleeping = Script("sleep-first", "sleep 2\nexec \"$FFMPEG\" \"$@\"");
        var (run, asset, generator, layout) = NewJob(file, "slow-start",
                                                             new TrickplayOptions { StallCpu = TimeSpan.FromMilliseconds(500), IdleTimeout = TimeSpan.FromMinutes(5) }, sleeping);
        var clock = Stopwatch.StartNew();
        var result = await run();
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        clock.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(2), "it really waited longer than the stall limit");
        TrickplayGenerator.SheetKeys(asset).Should().HaveCount(layout.Sheets).And.OnlyContain(key => File.Exists(generator.SheetPath(key)));
        generator.MissingTiles.Should().Be(0);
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
     *  A packet scan is kept only when it read the whole file
     ******************************************************************/

    /// <summary> An ffprobe stand-in: a bash script around the real one (<c>$FFPROBE</c>). </summary>
    private string ProbeScript(string name, string body)
    {
        var path = Path.Combine(media.NewDirectory("generator-probe-scripts-" + name), name + ".sh");
        File.WriteAllText(path, "#!/bin/bash\nFFPROBE=" + Quote(PlaybackBinaries.FfprobePath) + "\n" + body + "\n");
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

    /// <summary>
    ///     A stand-in for a decode its file cuts short part way, independent of how far ffmpeg reads ahead. A rename after two tiles
    ///     would race ffmpeg's demuxer: it may have opened 16–23 of a sheet's 24 entries by then, and when it has opened all 24 the
    ///     sheet is complete and correctly Ready. Here, on its first call, the stand-in moves <paramref name="path"/> away before
    ///     ffmpeg starts and points the first <paramref name="readable"/> entries of the concat list it is given at a hard link of
    ///     the file: exactly those can be read, every later one cannot. It records the bytes ffmpeg delivered (<c>Bytes</c>). Later
    ///     calls (a retry pass) run ffmpeg as given: the file is away.
    /// </summary>
    private (string Script, string Bytes) OutageScript(string name, string path, int readable, bool quiet = false)
    {
        var folder = media.NewDirectory("generator-scripts-" + name);
        var link = path + ".link";
        var bytes = Path.Combine(folder, "outage-bytes.txt");
        var entry = "file '" + ("file:" + link).Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var body = string.Join('\n',
            "if [ ! -e " + Quote(Path.Combine(folder, "called")) + " ]; then",
            "  : > " + Quote(Path.Combine(folder, "called")),
            "  list=; prev=",
            "  for a in \"$@\"; do [ \"$prev\" = -i ] && list=$a; prev=$a; done",
            "  ln -- " + Quote(path) + " " + Quote(link) + " && mv -- " + Quote(path) + " " + Quote(path + ".away") + " || exit 97",
            "  awk -v line=" + Quote(entry) + " -v keep=" + readable.ToString(CultureInfo.InvariantCulture)
                + " '/^file /{ if (++n <= keep) { print line; next } } { print }' \"$list\" > \"$list.outage\" && mv -- \"$list.outage\" \"$list\" || exit 98",
            "  \"$FFMPEG\" \"$@\"" + (quiet ? " 2> >(grep --line-buffered -v -e 'Impossible to open' -e 'Error during demuxing' >&2)" : "")
                + " | dd bs=65536 2> " + Quote(bytes + ".dd"),
            "  rc=${PIPESTATUS[0]}",
            "  rm -f -- " + Quote(link),
            "  tail -n 1 " + Quote(bytes + ".dd") + " | sed 's/ .*//' > " + Quote(bytes),
            "  exit $rc",
            "fi",
            "exec \"$FFMPEG\" \"$@\"");
        var script = Path.Combine(folder, name + ".sh");
        File.WriteAllText(script, "#!/bin/bash\nFFMPEG=" + Quote(PlaybackBinaries.FfmpegPath) + "\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (script, bytes);
    }

    /// <summary> The bytes the outage pass of an <see cref="OutageScript"/> delivered. </summary>
    private static long OutageBytes(string bytes) => long.Parse(File.ReadAllText(bytes).Trim(), CultureInfo.InvariantCulture);

    /// <summary> A trickplay asset of <paramref name="file"/> on its HLS timeline, with its generator (sheets under a metadata folder of its own). </summary>
    private (TrickplayGenerator Generator, MediaAsset Asset, TrickplayLayout Layout, string Metadata) Trickplay(LibraryFile file, string label, TrickplayOptions? options = null)
    {
        var metadata = media.NewDirectory("generator-meta-" + label);
        options ??= new TrickplayOptions();
        options.MetadataPathOverride = metadata;
        var generator = new TrickplayGenerator(new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata), options);
        var source = TrickplaySource.Of(file);
        var layout = TrickplayLayout.For(source, source.HlsShift)!;
        var asset = new MediaAsset
        {
            Id = 1, Kind = MediaAssetKind.Trickplay, LibraryFileId = file.Id, ContentKey = layout.ContentKey(source), FileSize = file.Size, FileMtime = file.Mtime,
            TimelineShift = source.HlsShift, GeneratorVersion = TrickplayLayout.GeneratorVersion, State = MediaAssetState.Running, ParamsJson = layout.ToJson(),
            UrlKey = TrickplayLayout.NewUrlKey(), Units = layout.Sheets,
        };
        return (generator, asset, layout, metadata);
    }

    /// <summary> SHA-256 of every sheet of <paramref name="asset"/>, in order. </summary>
    private static List<string> SheetHashes(TrickplayGenerator generator, MediaAsset asset)
        => TrickplayGenerator.SheetKeys(asset).Select(key => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(generator.SheetPath(key))))).ToList();

    /******************************************************************
     *  A decode its file cut short is deferred, never published
     ******************************************************************/

    // A keyframe decode its file cut short — renamed away part way, told by ffmpeg's stderr or by the job's look at the file — is
    // deferred and publishes nothing, and once the file is back the sheet equals one made without an outage (MPEG-TS and Matroska);
    // MPEG-TS keyframes whose short entry ended before the TS demuxer handed out their picture are read again with a longer tail, so
    // every tile shows its own picture; a decode whose frames keep coming for longer than the idle limit is never "starved". The ffmpeg
    // stand-ins are bash scripts around the real one (POSIX only).
    [FfmpegTheory]
    [InlineData("outage.mkv")]                                        // indexed seeks
    [InlineData("outage.ts")]                                         // searched seeks
    public async Task A_sheet_whose_file_goes_away_part_way_is_deferred_and_once_it_is_back_equals_a_sheet_made_without_an_outage(string name)
    {
        // The concat demuxer reopens the file for every entry; with the file renamed away ffmpeg logs "Impossible to open" and
        // exits 0 after part of the entries — the sheet must not be published with a neighbour copy and black tiles, the set Ready
        // for good. Here the stand-in renames the file away after two tiles came out.
        var path = GopColourClip(name, "640x360", 120);
        var file = await ProbeAsync(path);
        var label = Path.GetExtension(name)[1..];
        var clean = Trickplay(file, "clean-" + label);
        var made = await clean.Generator.RunAsync(JobOf(clean.Asset, file, clean.Metadata), CancellationToken.None);
        made.Kind.Should().Be(MediaJobResultKind.Ready, made.Error);
        var expected = SheetHashes(clean.Generator, clean.Asset);

        var (generator, asset, layout, metadata) = Trickplay(file, "outage-" + label);
        layout.PerSheet.Should().BeGreaterThan(8, "the sheet has entries well past the outage");
        // The outage does not race ffmpeg's read-ahead — two entries readable, every later one not.
        var (outage, delivered) = OutageScript("outage-" + label, path, readable: 2);
        try
        {
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, outage), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "a file out of reach is not the file's fault");
            // Tiles came before the file went, but nothing of the sheet is kept — counted in a row.
            deferred.Advanced.Should().BeFalse("a decode its file cut short is never progress");
            var tile = (long)layout.TileWidth * layout.TileHeight * 4;
            OutageBytes(delivered).Should().Be(2 * tile, "exactly the two entries left readable came out: the outage left every later one unfilled");
            File.Exists(path).Should().BeFalse("the stand-in moved the file away");
            TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)), "nothing is published from a decode its file cut short");
            generator.MissingTiles.Should().Be(0, "no tile was filled from a neighbour");
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
            File.Delete(path + ".link");
        }

        var again = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
        again.Kind.Should().Be(MediaJobResultKind.Ready, again.Error);
        SheetHashes(generator, asset).Should().Equal(expected, "the sheets made once the file is back are those made without an outage");
    }

    [FfmpegFact]
    public async Task A_decode_cut_short_without_a_word_on_stderr_is_deferred_when_the_job_found_its_file_out_of_reach()
    {
        // The second signal: an ffmpeg that says nothing about it (here its read errors are filtered out of its stderr) — the job's
        // look at its file (the service's file watch, a step boundary, or the look the decoder asks for when it ends) found it gone.
        var path = GopColourClip("quiet.mkv", "640x360", 120);
        var file = await ProbeAsync(path);
        var (generator, asset, layout, metadata) = Trickplay(file, "quiet");
        var (quiet, delivered) = OutageScript("quiet", path, readable: 2, quiet: true);   // a deterministic outage
        try
        {
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, quiet, watchesFile: true), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred);
            deferred.Advanced.Should().BeFalse("a decode its file cut short is never progress");
            var tile = (long)layout.TileWidth * layout.TileHeight * 4;
            OutageBytes(delivered).Should().Be(2 * tile, "exactly the two entries left readable came out: the outage left every later one unfilled");
            TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)));
            generator.MissingTiles.Should().Be(0);
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
            File.Delete(path + ".link");
        }
    }

    [FfmpegFact]
    public async Task Mpeg_ts_keyframes_whose_short_entry_ended_before_their_picture_came_are_read_again_and_each_shows_its_own_picture()
    {
        // An entry ends at the first packet of any stream whose DTS reaches its outpoint (k + 0.05 s), and MPEG-TS hands out a
        // keyframe's PES only when the next video PES starts (k + 83 ms at 12 fps): the audio packets placed before it end the entry
        // first. The decoder reads those entries again with a 1 s tail.
        var (path, file, keyframes, _) = await LowRateTsAsync("decoder-12fps.ts");
        var metadata = media.NewDirectory("generator-meta-decoder");
        var frames = new byte[keyframes.Length][];
        var got = await KeyframeDecoder.DecodeAsync(JobOf(new MediaAsset { Id = 1 }, file, metadata), keyframes, keyframes, KeyframeDecoder.MarginOf(file), "scale=64:36,format=rgb24",
                                                    "rgb24", 64 * 36 * 3, (entry, frame) => frames[entry] = (byte[])frame.Clone(),
                                                    new FfmpegLimits(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)), null, CancellationToken.None);
        got.End.Should().Be(KeyframeDecodeEnd.Finished);
        got.Filled.Should().OnlyContain(f => f, "every keyframe decodes once its entry reads long enough");
        for (var i = 0; i < keyframes.Length; i++)
            Distance(MeanRgb(frames[i]), GrabMeanOfFrame(path, keyframes[i])).Should().BeLessThan(12, "entry {0} shows its own keyframe at {1:0.###} s (never the previous one)", i, keyframes[i]);
    }

    [FfmpegFact]
    public async Task Every_tile_of_a_low_frame_rate_mpeg_ts_shows_its_own_keyframe()
    {
        var (path, file, keyframes, _) = await LowRateTsAsync("tiles-12fps.ts");
        var (generator, asset, layout, metadata) = Trickplay(file, "tiles-12fps");
        var result = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        generator.MissingTiles.Should().Be(0, "no tile repeats a neighbour");
        var shown = layout.KeyframesFor(keyframes);
        var sheets = TrickplayGenerator.SheetKeys(asset).Select(key => SKBitmap.Decode(File.ReadAllBytes(generator.SheetPath(key)))!).ToList();
        try
        {
            for (var n = 0; n < layout.Ticks; n++)
            {
                var cell = n % layout.PerSheet;
                var tile = BitmapMean(sheets[n / layout.PerSheet], cell % layout.Columns * layout.TileWidth, cell / layout.Columns * layout.TileHeight, layout.TileWidth,
                                      layout.TileHeight);
                Distance(tile, GrabMeanOfFrame(path, shown[n])).Should().BeLessThan(12, "tile {0} shows its keyframe at {1:0.###} s", n, shown[n]);
            }
        }
        finally
        {
            foreach (var sheet in sheets) sheet.Dispose();
        }
    }

    /******************************************************************
     *  The idle clock restarts with every progress
     ******************************************************************/

    [FfmpegFact]
    public async Task A_decode_whose_frames_keep_coming_for_longer_than_the_idle_limit_is_never_starved()
    {
        // With the idle clock never restarted by progress (FfmpegWatch's wall mark), every decode or encode longer than the idle
        // limit would be deferred however steadily it produced — a 61-minute HDR encode "starved".
        // The stand-in paces the real decode with the realtime filter: an entry every 0.25 s, so each 25-tile sheet takes ≈ 6 s
        // against an idle limit of 3 s (12 times the gap); it runs at normal priority so the pace is the filter's.
        var file = await ProbeAsync(GopColourClip("paced.mkv", "320x180", 240));
        var (generator, asset, layout, metadata) = Trickplay(file, "paced", new TrickplayOptions { IdleTimeout = TimeSpan.FromSeconds(3) });
        layout.Sheets.Should().Be(2);
        var paced = ScratchScript("paced", "args=()\nfor a in \"$@\"; do args+=(\"${a/,showinfo/,realtime=speed=4000:limit=4000,showinfo}\"); done\nexec \"$FFMPEG\" \"${args[@]}\"");
        var clock = Stopwatch.StartNew();
        var result = await generator.RunAsync(JobOf(asset, file, metadata, paced, lowest: false), CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        clock.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(9), "the paced decodes really ran past the idle limit (the filter holds every entry back)");
        generator.MissingTiles.Should().Be(0);
        TrickplayGenerator.SheetKeys(asset).Should().HaveCount(layout.Sheets).And.OnlyContain(key => File.Exists(generator.SheetPath(key)));
    }

    /******************************************************************
     *  Read errors are told apart by one helper
     ******************************************************************/

    [Theory]
    [InlineData("[concat @ 0x6000] Impossible to open 'file:/library/Movies/Away (2024).mkv'", true)]                    // the concat demuxer, file gone
    [InlineData("[in#0/matroska,webm @ 0x6000] Error during demuxing: Input/output error", true)]                        // a share that drops mid-entry
    [InlineData("[in#0/concat @ 0x6000] Error during demuxing: No such file or directory", true)]
    [InlineData("[in#0/mpegts @ 0x6000] Error during demuxing: Invalid data found when processing input", false)]         // a damaged file, not an outage
    [InlineData("[Parsed_showinfo_1 @ 0x6000] n:   3 pts:  12000 pts_time:12 duration: 1 fmt:rgba", false)]
    [InlineData("[out#0/rawvideo @ 0x6000] video:2304KiB audio:0KiB subtitle:0KiB other streams:0KiB", false)]
    [InlineData("", false)]
    public void An_ffmpeg_line_is_a_read_failure_only_when_it_says_the_file_could_not_be_opened_or_read(string line, bool expected)
        => KeyframeDecoder.IsReadFailure(line).Should().Be(expected);

    /******************************************************************
     *  The MPEG-TS retry pass is guarded too
     ******************************************************************/

    [FfmpegFact]
    public async Task A_sheet_whose_file_goes_away_when_its_retry_pass_starts_is_deferred_and_once_it_is_back_equals_a_sheet_made_without_an_outage()
    {
        // The retry pass's own end counts (`again.End`, not `first.End`): on a 12 fps TS the first pass misses keyframes,
        // and a file that goes away just as the second ffmpeg starts must not leave that one "finished" — the sheet neighbour-filled
        // and published. Here the stand-in renames the file away when the second decode starts.
        var (path, file, keyframes, missed) = await LowRateTsAsync("retry-gone.ts");
        var clean = Trickplay(file, "retry-clean");
        clean.Layout.KeyframesFor(keyframes).Intersect(missed).Should().NotBeEmpty("the sheet's first pass misses keyframes, so its retry pass runs");
        var made = await clean.Generator.RunAsync(JobOf(clean.Asset, file, clean.Metadata), CancellationToken.None);
        made.Kind.Should().Be(MediaJobResultKind.Ready, made.Error);
        var expected = SheetHashes(clean.Generator, clean.Asset);

        var (generator, asset, layout, metadata) = Trickplay(file, "retry-gone");
        layout.Sheets.Should().Be(1, "one sheet: its first pass and its retry pass are the first two decodes");
        var runs = Path.Combine(media.NewDirectory("generator-retry-runs"), "runs");
        var second = ScratchScript("retry-gone", "echo run >> " + Quote(runs) + "\n"
                                          + "if [ \"$(wc -l < " + Quote(runs) + ")\" -eq 2 ]; then mv -- " + Quote(path) + " " + Quote(path + ".away") + "; fi\n"
                                          + "exec \"$FFMPEG\" \"$@\"");
        try
        {
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(asset, file, metadata, second), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "the retry pass its file cut short is an outage, not an undecodable keyframe");
            File.ReadAllLines(runs).Should().HaveCount(2, "the first pass and the retry pass ran");
            File.Exists(path).Should().BeFalse("the stand-in renamed the file away as the retry pass started");
            TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)), "nothing is published from a retry pass its file cut short");
            generator.MissingTiles.Should().Be(0, "no tile was filled from a neighbour");
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
        }

        var again = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
        again.Kind.Should().Be(MediaJobResultKind.Ready, again.Error);
        SheetHashes(generator, asset).Should().Equal(expected, "once the file is back the sheet is the one made without an outage");
    }

    /******************************************************************
     *  An entry takes only its own keyframe's frame
     ******************************************************************/

    [Fact]
    public void An_entrys_frame_must_be_nearer_its_keyframe_than_any_other_keyframe_of_the_index()
    {
        double[] index = [0, 2, 4, 4.5, 10];
        KeyframeDecoder.OwnWindows([0, 2, 4, 4.5, 10], index).Should().Equal(1, 1, 0.25, 0.25, 2.75);
        KeyframeDecoder.OwnWindows([4.0000004], index).Single().Should().BeApproximately(0.25, 1e-6, "a time within a microsecond of an indexed keyframe is that keyframe");
        KeyframeDecoder.OwnWindows([3], index).Should().Equal([0.5], "a time between two indexed keyframes");
        KeyframeDecoder.OwnWindows([7], [7]).Should().Equal([KeyframeDecoder.MaxFrameDistance], "an index with one keyframe");
    }

    [FfmpegFact]
    public async Task An_entry_whose_keyframe_decodes_nothing_is_never_filled_from_a_neighbouring_keyframe_either_pass_reaches()
    {
        // The retry pass (0.5 s before to 1 s past) takes only its keyframe's frame: one taking any frame within 30 s would "fill" a
        // keyframe that stays undecodable with a neighbour — hidden from MissingTiles, and a resume frame could show the keyframe
        // after the stop position.
        // Here the index lists a keyframe at 10.4 s that the file does not have (1 s GOP): both passes reach 10 s and 11 s, and the
        // entry must stay unfilled; its true neighbour at 10 s still decodes as itself.
        var path = GopColourClip("own-keyframe.mkv", "320x180", 30);
        var file = await ProbeAsync(path);
        var real = PlaybackTestMedia.ProbeKeyframes(path);
        real.Should().Contain(k => Math.Abs(k - 10) < 1e-3).And.Contain(k => Math.Abs(k - 11) < 1e-3);
        var index = real.Append(10.4).Order().ToArray();
        var metadata = media.NewDirectory("generator-own-keyframe");
        var limits = new FfmpegLimits(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        byte[]? frame = null;
        var got = await KeyframeDecoder.DecodeAsync(JobOf(new MediaAsset { Id = 1 }, file, metadata), [10.4], index, KeyframeDecoder.MarginOf(file), "scale=64:36,format=rgb24",
                                                    "rgb24", 64 * 36 * 3, (_, f) => frame = (byte[])f.Clone(), limits, null, CancellationToken.None);
        got.End.Should().Be(KeyframeDecodeEnd.Finished);
        got.Filled.Should().Equal([false], "the keyframes at 10 s and 11 s are not the one at 10.4 s");
        frame.Should().BeNull("no neighbour's picture is handed out as the entry's");

        var own = await KeyframeDecoder.DecodeAsync(JobOf(new MediaAsset { Id = 2 }, file, metadata), [10.0], index, KeyframeDecoder.MarginOf(file), "scale=64:36,format=rgb24",
                                                    "rgb24", 64 * 36 * 3, (_, f) => frame = (byte[])f.Clone(), limits, null, CancellationToken.None);
        own.Filled.Should().Equal([true]);
        Distance(MeanRgb(frame!), GrabMeanOfFrame(path, 10)).Should().BeLessThan(12, "the keyframe at 10 s shows itself");
    }

    [FfmpegFact]
    public async Task A_packet_scan_cut_short_without_a_word_is_never_kept_and_its_job_is_deferred_until_a_whole_scan_gives_the_clean_index()
    {
        // ffprobe ends a scan that a read error cut short with exit 0 and nothing on stderr — a probe that listed 6 of 60 keyframes
        // must not be saved as that version's index (every later tile would show the 12 s keyframe). Here the stand-in hands out the
        // first 40 packet lines and exits 0, the file left in place.
        var path = GopColourClip("scan-cut.ts", "320x180", 60, fps: 24, gop: 48, audio: true);
        var file = await ProbeAsync(path);
        var version = new SourceVersion(file.Id, file.Size, file.Mtime);
        var cleanMetadata = media.NewDirectory("generator-scan-clean-index");
        using var cleanService = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = cleanMetadata }, () => cleanMetadata);
        var cleanIndex = await cleanService.ScanAsync(new KeyframeSource(version, path, file.Container, file.VideoCodec), CancellationToken.None);
        cleanIndex.Should().NotBeNull();
        cleanIndex!.Keyframes.Should().HaveCount(30);
        var clean = Trickplay(file, "scan-clean");
        (await clean.Generator.RunAsync(JobOf(clean.Asset, file, clean.Metadata), CancellationToken.None)).Kind.Should().Be(MediaJobResultKind.Ready);
        var expected = SheetHashes(clean.Generator, clean.Asset);

        var metadata = media.NewDirectory("generator-meta-scan-cut");
        var truncating = ProbeScript("scan-cut", "\"$FFPROBE\" \"$@\" | head -n 40");
        using (var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata,
                                                     binaries: new TestPlaybackBinaries { Ffprobe = truncating }))
        {
            var options = new TrickplayOptions { MetadataPathOverride = metadata };
            var generator = new TrickplayGenerator(service, options);
            var deferred = (await FluentActions.Awaiting(() => generator.RunAsync(JobOf(clean.Asset, file, metadata), CancellationToken.None))
                                               .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
            deferred.Reason.Should().Be(MediaJobInterruption.Deferred, "a scan that stopped short of the file is not the file's index");
            deferred.Advanced.Should().BeFalse();
            deferred.Message.Should().Contain("keyframe index");
            (await new KeyframeIndexStore(metadata).LoadAsync(version, CancellationToken.None)).Should().BeNull("nothing of the truncated scan is kept");
            File.Exists(new KeyframeIndexStore(metadata).PathOf(version)).Should().BeFalse();
            TrickplayGenerator.SheetKeys(clean.Asset).Should().OnlyContain(key => !File.Exists(generator.SheetPath(key)));
        }

        // The same metadata folder with the real ffprobe: the whole scan is kept, and the index and the sheets are the clean ones.
        using var whole = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        var later = new TrickplayGenerator(whole, new TrickplayOptions { MetadataPathOverride = metadata });
        var result = await later.RunAsync(JobOf(clean.Asset, file, metadata), CancellationToken.None);
        result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
        (await new KeyframeIndexStore(metadata).LoadAsync(version, CancellationToken.None))!.Keyframes.Should().Equal(cleanIndex.Keyframes);
        SheetHashes(later, clean.Asset).Should().Equal(expected);
    }

    /******************************************************************
     *  "Read to the end" is how far into the file the read got
     ******************************************************************/

    [FfmpegFact]
    public async Task A_whole_mpeg_ts_whose_video_ends_20_s_before_its_audio_is_indexed_and_its_thumbnails_are_made()
    {
        // A healthy TS whose video stops 20 s before its audio is not "cut short" — a rule on the video's span would refuse every
        // scan: nothing kept, its extras jobs deferred until they failed, its sessions without the index. Every stream's packets end
        // at the end of the file; the video's alone end 20 s of audio before it.
        var path = GopColourClip("audio-tail.ts", "320x180", 40, fps: 24, gop: 48, audioSeconds: 60);
        var file = await ProbeAsync(path);
        file.DurationSeconds.Should().BeGreaterThan(59, "the audio sets the probed duration");
        var version = new SourceVersion(file.Id, file.Size, file.Mtime);
        var source = new KeyframeSource(version, path, file.Container, file.VideoCodec);

        // The rule is about the file: the scan's packets reach its end, the video's own packets end outside the slack.
        var scan = await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, path, TimeSpan.FromMinutes(1), null, CancellationToken.None);
        var videoEnd = PlaybackTestMedia.Capture(PlaybackBinaries.FfprobePath, "-v", "error", "-select_streams", "V:0", "-show_entries", "packet=size,pos", "-of", "csv=p=0", path)
                                        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim().TrimEnd(',').Split(','))
                                        .Where(fields => fields.Length == 2 && fields.All(v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                                        .Max(fields => fields.Sum(v => long.Parse(v, CultureInfo.InvariantCulture)));
        var options = new KeyframeIndexOptions();
        KeyframeIndexService.CutShort(source, scan, options).Should().BeNull($"every stream's packets end at {scan.EndPosition} of {file.Size} bytes");
        KeyframeIndexService.CutShort(source, scan with { EndPosition = videoEnd }, options).Should()
                            .NotBeNull($"the video's packets alone end at {videoEnd} of {file.Size} bytes: a check of the video would refuse the file");

        var asset = Trickplay(file, "audio-tail-asset").Asset;
        var metadata = media.NewDirectory("generator-meta-audio-tail");
        using (var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata))
        {
            var generator = new TrickplayGenerator(service, new TrickplayOptions { MetadataPathOverride = metadata });
            var result = await generator.RunAsync(JobOf(asset, file, metadata), CancellationToken.None);
            result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
            TrickplayGenerator.SheetKeys(asset).Should().OnlyContain(key => File.Exists(generator.SheetPath(key)));
        }
        (await new KeyframeIndexStore(metadata).LoadAsync(version, CancellationToken.None))!.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(path));

        // The same file read only part way (the stand-in hands out the first 400 packet lines and exits 0) is still not kept.
        var cutMetadata = media.NewDirectory("generator-meta-audio-tail-cut");
        var truncating = ProbeScript("audio-tail-cut", "\"$FFPROBE\" \"$@\" | head -n 400");
        using var cut = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = cutMetadata }, () => cutMetadata,
                                               binaries: new TestPlaybackBinaries { Ffprobe = truncating });
        var cutGenerator = new TrickplayGenerator(cut, new TrickplayOptions { MetadataPathOverride = cutMetadata });
        var deferred = (await FluentActions.Awaiting(() => cutGenerator.RunAsync(JobOf(asset, file, cutMetadata), CancellationToken.None))
                                           .Should().ThrowAsync<MediaJobInterruptedException>()).Which;
        deferred.Reason.Should().Be(MediaJobInterruption.Deferred);
        deferred.Message.Should().Contain("% of the file");
        (await new KeyframeIndexStore(cutMetadata).LoadAsync(version, CancellationToken.None)).Should().BeNull();
    }

    /******************************************************************
     *  An MP4's thumbnails in one pass
     ******************************************************************/

    [FfmpegFact]
    public async Task An_mp4s_thumbnails_read_in_one_pass_equal_the_per_keyframe_reads_tile_for_tile()
    {
        // The concat demuxer reopens an MP4 and parses its sample tables once per keyframe (a 2 h MP4's first trickplay would take
        // 13–16 s against ≈ 4 s for the same Matroska); a sheet is one ffmpeg over the file's keyframes. The pictures must be
        // the very ones the per-keyframe reads gave (else TrickplayLayout.GeneratorVersion would move): B-frames, an edit list
        // (the file starts 1.5 s in) and keyframes every 5 s, as the thumbnails are.
        var plain = GopColourClip("one-pass-plain.mp4", "320x180", 125, fps: 24, gop: 120, bframes: 2);
        var path = Path.Combine(Path.GetDirectoryName(plain)!, "one-pass.mp4");
        Run(PlaybackBinaries.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-i", plain, "-c", "copy", "-output_ts_offset", "1.5", path]);
        var file = await ProbeAsync(path);
        file.StartTimeSeconds.Should().BeApproximately(1.5, 0.1);
        var log = Path.Combine(media.NewDirectory("generator-one-pass-log"), "argv.txt");
        var logging = ScratchScript("one-pass-argv", "printf '%s\\n' \"$*\" >> " + Quote(log) + "\nexec \"$FFMPEG\" \"$@\"");

        var onePass = Trickplay(file, "one-pass", new TrickplayOptions { SingleOpen = true });
        var perKeyframe = Trickplay(file, "per-keyframe", new TrickplayOptions { SingleOpen = false });
        var index = PlaybackTestMedia.ProbeKeyframes(path);
        KeyframeDecoder.SingleOpenFits(file.Container, onePass.Layout.KeyframesFor([.. index]).Distinct().ToList(), index).Should().BeTrue();
        (await onePass.Generator.RunAsync(JobOf(onePass.Asset, file, onePass.Metadata, logging), CancellationToken.None)).Kind.Should().Be(MediaJobResultKind.Ready);
        var onePassRuns = File.ReadAllLines(log);
        File.Delete(log);
        (await perKeyframe.Generator.RunAsync(JobOf(perKeyframe.Asset, file, perKeyframe.Metadata, logging), CancellationToken.None)).Kind.Should().Be(MediaJobResultKind.Ready);
        var perKeyframeRuns = File.ReadAllLines(log);

        // One ffmpeg per sheet: a one-pass read for every sheet of two keyframes or more (a sheet of one is one concat entry anyway).
        var perSheet = Enumerable.Range(0, onePass.Layout.Sheets)
                                 .Select(sheet => onePass.Layout.KeyframesFor([.. index]).Skip(sheet * onePass.Layout.PerSheet).Take(onePass.Layout.PerSheet).Distinct().Count())
                                 .ToList();
        perSheet.Should().Contain(count => count >= 2);
        onePassRuns.Should().HaveCount(onePass.Layout.Sheets, "one ffmpeg per sheet");
        onePassRuns.Select(argv => argv.Contains("-discard nokey") && !argv.Contains("ffconcat")).Should().Equal(perSheet.Select(count => count >= 2),
                                                                                                                  "each sheet of several keyframes read the file in one pass");
        perKeyframeRuns.Should().OnlyContain(argv => argv.Contains("-f concat"));
        onePass.Generator.MissingTiles.Should().Be(0);

        // Tile for tile: every thumbnail is the same picture (and so every sheet the same bytes).
        var tiles = 0;
        foreach (var (a, b) in TrickplayGenerator.SheetKeys(onePass.Asset).Zip(TrickplayGenerator.SheetKeys(perKeyframe.Asset)))
        {
            using var one = SKBitmap.Decode(onePass.Generator.SheetPath(a));
            using var other = SKBitmap.Decode(perKeyframe.Generator.SheetPath(b));
            for (var row = 0; row < onePass.Layout.Rows; row++)
                for (var column = 0; column < onePass.Layout.Columns; column++)
                {
                    var tile = new SKRectI(column * onePass.Layout.TileWidth, row * onePass.Layout.TileHeight,
                                           (column + 1) * onePass.Layout.TileWidth, (row + 1) * onePass.Layout.TileHeight);
                    using var x = new SKBitmap(); using var y = new SKBitmap();
                    one.ExtractSubset(x, tile).Should().BeTrue();
                    other.ExtractSubset(y, tile).Should().BeTrue();
                    Enumerable.Range(0, tile.Height).All(line => Enumerable.Range(0, tile.Width).All(px => x.GetPixel(px, line) == y.GetPixel(px, line)))
                              .Should().BeTrue($"tile {row}×{column} of a sheet");
                    tiles++;
                }
        }
        tiles.Should().Be(onePass.Layout.Sheets * onePass.Layout.PerSheet);
        SheetHashes(onePass.Generator, onePass.Asset).Should().Equal(SheetHashes(perKeyframe.Generator, perKeyframe.Asset));
    }
}
