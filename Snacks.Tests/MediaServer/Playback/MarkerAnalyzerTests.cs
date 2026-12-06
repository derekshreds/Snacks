using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Tests.MediaServer.MediaLibrary;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Intro and end-credits markers end to end: episodes made by ffmpeg (noise of their own, the same 30 s theme at another
///     time in each, the same 50 s of credits music to the end), each episode's job writing its fingerprints, the season
///     matched as each becomes ready (as the job service's ready callback does), and what a session reads.
/// </summary>
public sealed class MarkerAnalyzerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snacks-markers-" + Guid.NewGuid().ToString("N")[..12]);

    public MarkerAnalyzerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private sealed class Job(MediaAsset asset, LibraryFile file, string scratch) : IMediaJobContext
    {
        public MediaAsset Asset { get; } = asset;
        public LibraryFile File { get; } = file;
        public string ScratchDirectory { get; } = scratch;
        public string FfmpegPath => PlaybackBinaries.FfmpegPath;
        public string FfprobePath => PlaybackBinaries.FfprobePath;
        public List<int> Steps { get; } = [];
        public void Adopt(Process process) { }

        public Task StepAsync(int unitsDone, long bytes, CancellationToken cancellationToken)
        {
            Steps.Add(unitsDone);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     600 s of mono sound: noise of its own, the theme from <paramref name="themeAt"/>, the credits music from 550 s to the end;
    ///     its container starting at <paramref name="start"/> (a source clock not at 0).
    /// </summary>
    private string Episode(int n, double themeAt, double start = 0)
    {
        var path = Path.Combine(_root, $"episode{n}.mkv");
        static string Noise(int seed, double seconds) =>
            string.Create(CultureInfo.InvariantCulture, $"anoisesrc=d={seconds}:c=pink:r=11025:a=0.3:seed={seed}");
        var filter = $"{Noise(1000 + n, themeAt)}[a];{Noise(42, 30)}[t];{Noise(2000 + n, 600 - themeAt - 30 - 50)}[b];{Noise(77, 50)}[c];" +
                     "[a][t][b][c]concat=n=4:v=0:a=1[out]";
        Run(PlaybackBinaries.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-filter_complex", filter, "-map", "[out]", "-ac", "1", "-c:a", "pcm_s16le",
            "-output_ts_offset", start.ToString(CultureInfo.InvariantCulture), path);
        return path;
    }

    /// <summary> The container start ffprobe reads (what a library scan stores as the file's start time). </summary>
    private static double StartOf(string path)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfprobePath) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", path }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return double.Parse(text, CultureInfo.InvariantCulture);
    }

    /// <summary> Points <paramref name="file"/> at the episode made at <paramref name="path"/>, as a library scan would. </summary>
    private static void Describe(LibraryFile file, string path)
    {
        var info = new FileInfo(path);
        file.Path = path;
        file.Size = info.Length;
        file.Mtime = info.LastWriteTimeUtc.Ticks;
        file.DurationSeconds = 600;
        file.StartTimeSeconds = StartOf(path);
        file.MissingSince = null;
        file.AudioStreamsJson = """[{"index":0,"codec":"pcm_s16le","channels":1,"default":true}]""";
    }

    private static void Run(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error);
    }

    private static string Key(int n) => new string((char)('a' + n), 64);

    [Fact]
    public async Task Each_episode_gets_its_intro_and_credits_from_the_sound_its_season_shares()
    {
        using var database = new TempMediaDatabase();
        SyntheticCatalog catalog;
        await using (var db = database.CreateContext())
            catalog = await SyntheticCatalog.SeedAsync(db, new SyntheticCatalogSpec(Movies: 0, Shows: 1, SeasonsPerShow: 1, EpisodesPerSeason: 3, Albums: 0, TracksPerAlbum: 0));
        var episodes = catalog.Items.Where(i => i.Type == CatalogItemType.Episode).OrderBy(i => i.Id).ToList();
        episodes.Should().HaveCount(3);
        var analyzer = new MarkerAnalyzer(new TestContextFactory(database.Options), new MarkerOptions { MetadataPathOverride = Path.Combine(_root, "metadata") });
        var themeAt = new[] { 20.0, 60.0, 100.0 };
        // The second episode's container starts at 1.5 s: its markers are on the source clock, as its chapters are.
        var starts = new[] { 0.0, 1.5, 0.0 };

        for (var i = 0; i < 3; i++)
        {
            var path = Episode(i, themeAt[i], starts[i]);
            var fileId = catalog.FileOf[episodes[i].Id];
            await using var db = database.CreateContext();
            var file = await db.LibraryFiles.SingleAsync(f => f.Id == fileId);
            Describe(file, path);
            file.StartTimeSeconds.Should().BeApproximately(starts[i], 0.05, "the container start ffprobe reads");
            var asset = new MediaAsset
            {
                Kind = MediaAssetKind.Markers, LibraryFileId = fileId, ContentKey = MarkerAnalyzer.ContentKey(file), FileSize = file.Size, FileMtime = file.Mtime,
                GeneratorVersion = MarkerAnalyzer.Version, State = MediaAssetState.Running, UrlKey = Key(i), ParamsJson = "{}", Units = 2, RequestedAt = DateTime.UtcNow,
            };
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync();

            var job = new Job(asset, file, Path.Combine(_root, "scratch"));
            var result = await analyzer.RunAsync(job, CancellationToken.None);
            result.Kind.Should().Be(MediaJobResultKind.Ready, result.Error);
            job.Steps.Should().Equal(1, 2);
            File.Exists(analyzer.PrintPath(Key(i))).Should().BeTrue();
            asset.State = MediaAssetState.Ready;
            asset.ParamsJson = result.ParamsJson!;
            asset.Bytes = result.Bytes;
            await db.SaveChangesAsync();
            await analyzer.ReadyAsync(asset, CancellationToken.None);
        }

        for (var i = 0; i < 3; i++)
        {
            await using var db = database.CreateContext();
            var file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == catalog.FileOf[episodes[i].Id]);
            var markers = await MarkerAnalyzer.ForFileAsync(db, file, CancellationToken.None);
            markers.Should().NotBeNull();
            markers!.Partners.Should().Be(2, "every other episode of the season");
            markers.IntroStart.Should().BeApproximately(starts[i] + themeAt[i], 0.6, $"episode {i + 1}'s theme, on its source clock");
            markers.IntroEnd.Should().BeApproximately(starts[i] + themeAt[i] + 30 - 1, 0.8, "ended a moment early");
            markers.CreditsStart.Should().BeApproximately(starts[i] + 550 + 3, 0.8, "the credits music, a moment late");
        }

        // A changed file is another analysis: the old one is never read for it.
        await using (var db = database.CreateContext())
        {
            var file = await db.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == catalog.FileOf[episodes[0].Id]);
            file.Mtime += 1;
            (await MarkerAnalyzer.ForFileAsync(db, file, CancellationToken.None)).Should().BeNull();
        }
    }

    [Fact]
    public async Task The_job_service_finds_the_episodes_by_itself_and_their_markers_follow()
    {
        var options = new MediaJobOptions
        {
            IdlePoll = TimeSpan.FromMilliseconds(50), YieldPoll = TimeSpan.FromMilliseconds(20), MaintenanceInterval = TimeSpan.FromHours(1),
            BackfillInterval = TimeSpan.FromMilliseconds(200), RetryBackoff = TimeSpan.Zero, PlaybackPressureOverride = () => false,
        };
        using var context = new MediaServerTestContext(services => services.AddSingleton(options));
        await context.SetEnabledAsync(true);
        var contexts = context.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        SyntheticCatalog catalog;
        await using (var db = await contexts.CreateDbContextAsync())
            catalog = await SyntheticCatalog.SeedAsync(db, new SyntheticCatalogSpec(Movies: 0, Shows: 1, SeasonsPerShow: 1, EpisodesPerSeason: 3, Albums: 0, TracksPerAlbum: 0));
        var episodes = catalog.Items.Where(i => i.Type == CatalogItemType.Episode).OrderBy(i => i.Id).ToList();
        var themeAt = new[] { 40.0, 15.0, 90.0 };
        for (var i = 0; i < 3; i++)
        {
            var path = Episode(i + 10, themeAt[i]);
            await using var db = await contexts.CreateDbContextAsync();
            var file = await db.LibraryFiles.SingleAsync(f => f.Id == catalog.FileOf[episodes[i].Id]);
            Describe(file, path);
            await db.SaveChangesAsync();
        }

        var service = context.Services.GetRequiredService<MediaJobService>();
        using var host = new CancellationTokenSource();
        await service.StartAsync(host.Token);
        try
        {
            await EngineTestSupport.WaitUntilAsync(() =>
            {
                using var db = contexts.CreateDbContext();
                return catalog.FileOf.Where(f => episodes.Any(e => e.Id == f.Key)).All(f =>
                {
                    var file = db.LibraryFiles.AsNoTracking().Single(x => x.Id == f.Value);
                    return MarkerAnalyzer.ForFileAsync(db, file, CancellationToken.None).GetAwaiter().GetResult() is { Partners: 2 };
                });
            }, "every episode analyzed and matched with the other two", TimeSpan.FromSeconds(90));

            await using var check = await contexts.CreateDbContextAsync();
            for (var i = 0; i < 3; i++)
            {
                var file = await check.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == catalog.FileOf[episodes[i].Id]);
                var markers = await MarkerAnalyzer.ForFileAsync(check, file, CancellationToken.None);
                markers!.IntroStart.Should().BeApproximately(themeAt[i], 0.6);
                markers.CreditsStart.Should().BeApproximately(553, 0.8);
            }
            (await check.MediaAssets.CountAsync(a => a.Kind == MediaAssetKind.Markers && a.State == MediaAssetState.Ready)).Should().Be(3);
            (await MediaJobQueueDrained(contexts)).Should().BeTrue("nothing more is asked once every episode is analyzed");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary> Whether no markers job is queued or running. </summary>
    private static async Task<bool> MediaJobQueueDrained(IDbContextFactory<MediaServerDbContext> contexts)
    {
        await using var db = await contexts.CreateDbContextAsync();
        return !await db.MediaAssets.AnyAsync(a => a.Kind == MediaAssetKind.Markers && (a.State == MediaAssetState.Queued || a.State == MediaAssetState.Running));
    }

    [Fact]
    public async Task A_file_too_short_or_without_sound_is_not_analyzed_and_leftover_fingerprints_are_swept()
    {
        using var database = new TempMediaDatabase();
        var analyzer = new MarkerAnalyzer(new TestContextFactory(database.Options), new MarkerOptions { MetadataPathOverride = Path.Combine(_root, "metadata"), SweepGrace = TimeSpan.Zero });
        var asset = new MediaAsset { Kind = MediaAssetKind.Markers, UrlKey = Key(0) };
        var shortFile = new LibraryFile { Path = "x.mkv", DurationSeconds = 120, AudioStreamsJson = """[{"index":1,"codec":"aac","channels":2}]""" };
        (await analyzer.RunAsync(new Job(asset, shortFile, _root), CancellationToken.None)).Kind.Should().Be(MediaJobResultKind.Unavailable);
        var silent = new LibraryFile { Path = "x.mkv", DurationSeconds = 1800 };
        (await analyzer.RunAsync(new Job(asset, silent, _root), CancellationToken.None)).Kind.Should().Be(MediaJobResultKind.Unavailable);

        var kept = analyzer.PrintPath(Key(1));
        var orphan = analyzer.PrintPath(Key(2));
        foreach (var path in new[] { kept, orphan })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "x");
        }
        analyzer.Sweep([new MediaAsset { Kind = MediaAssetKind.Markers, UrlKey = Key(1) }]).Should().Be(1);
        File.Exists(kept).Should().BeTrue();
        File.Exists(orphan).Should().BeFalse();
        analyzer.Delete(new MediaAsset { Kind = MediaAssetKind.Markers, UrlKey = Key(1) }).Should().Be(1);
        File.Exists(kept).Should().BeFalse();
    }
}
