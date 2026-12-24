using System.Text.Json;
using FluentAssertions;
using Snacks.Data;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Routing;
using Snacks.Tests.Fixtures;
using Snacks.Tests.MediaServer;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.Pipeline;

/// <summary>
///     Library scans over files Snacks has already replaced: its own output is known and stays done, whatever its size,
///     bitrate or container, while a file somebody else put there is picked up. Runs the real scan on real media; the
///     queue is paused, so a file the scan takes for new work stays <see cref="MediaFileStatus.Queued"/>.
///     In the EnvConfigOverrides collection because it mutates SNACKS_WORK_DIR.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class AutoScanTests : IDisposable
{
    private const string SourceVideo = "-c:v libx264 -preset ultrafast -b:v 6M";
    private const string OutputVideo = "-c:v libx265 -preset ultrafast -b:v 1500k -x265-params log-level=none";

    private readonly TempWorkDir         _work = new();
    private readonly InMemoryDb          _db   = new();
    private readonly OfflineHttp         _http = new();
    private readonly string              _library;
    private readonly MediaFileRepository _files;
    private readonly TranscodingService  _transcoder;
    private readonly ClusterService      _cluster;
    private readonly AutoScanService     _scanner;

    /// <summary> Far below what the test encodes reach, so a scan that looked at an output afresh would queue it. </summary>
    private readonly EncoderOptions _options = new()
    {
        Format = "mkv", Encoder = "libx265", Codec = "h265", HardwareAcceleration = "none", EncodingMode = EncodingMode.Transcode,
        TargetBitrate = 100, DeleteOriginalFile = true,
    };

    public AutoScanTests()
    {
        _library = Path.Combine(_work.Path, "library");
        Directory.CreateDirectory(_library);
        Directory.CreateDirectory(_work.ConfigDir);
        _options.Music.DeleteOriginalFile = true;
        _options.Music.BitrateKbps        = 320;
        File.WriteAllText(Path.Combine(_work.ConfigDir, "settings.json"), JsonSerializer.Serialize(_options));

        var files  = new FileService();
        var config = new ConfigFileService(files);
        var probe  = new FfprobeService();
        var hub    = new NullHubContext();
        _files      = _db.CreateRepository();
        _transcoder = new TranscodingService(files, probe, hub, _files);
        _transcoder.SetPaused(true);
        var notifications = new NotificationService(config, _http);
        _cluster = new ClusterService(_transcoder, probe, files, hub, _http, _files, new StateTransitionService(_files),
            new IntegrationService(config, _http), notifications, new EncodeHistoryRepository(_db.Factory),
            new JobKindRouters([]), new FfmpegCapabilityService());
        _scanner = new AutoScanService(files, probe, _transcoder, _files, hub, _cluster, notifications);
        _scanner.GetConfig().Enabled = true;
        _scanner.AddDirectory(_library);
    }

    public void Dispose()
    {
        _scanner.Dispose();
        _cluster.Dispose();
        _transcoder.Dispose();
        _http.Dispose();
        _db.Dispose();
        _work.Dispose();
    }

    [FfmpegTheory]
    [InlineData("Film.mkv")]
    [InlineData("Film.mp4")]                                       // a new container is a new path
    public async Task A_replaced_video_stays_completed_on_later_scans(string sourceName)
    {
        var source = await QueueByScanAsync(sourceName, SourceVideo);
        var placed = await ReplaceAsync(source, MediaKind.Video, ".mkv", OutputVideo);

        await ScanAsync(times: 3);

        var row = (await _files.GetByPathAsync(placed))!;
        row.Status.Should().Be(MediaFileStatus.Completed);
        (await _files.CountAllAsync()).Should().Be(1, "the original's record became the output's");
        row.FileSize.Should().Be(new FileInfo(placed).Length);
        row.FileMtime.Should().Be(File.GetLastWriteTimeUtc(placed).Ticks);
        row.Codec.Should().Be("hevc", "the record describes the file on disk, not the one it replaced");
        row.IsHevc.Should().BeTrue();
        row.Bitrate.Should().BeInRange(800, 3000);
        row.CompletedAt.Should().NotBeNull();
        row.LastEncodedAt.Should().NotBeNull();
    }

    [FfmpegFact]
    public async Task A_replaced_track_stays_completed_on_later_scans()
    {
        var source = await QueueByScanAsync("01 - Song.wav", "-c:a pcm_s16le");
        var placed = await ReplaceAsync(source, MediaKind.Music, ".m4a", "-vn -c:a aac -b:a 96k");

        await ScanAsync(times: 3);

        var row = (await _files.GetByPathAsync(placed))!;
        row.Status.Should().Be(MediaFileStatus.Completed);
        row.Kind.Should().Be(MediaKind.Music);
        row.Codec.Should().Be("aac");
        (await _files.CountAllAsync()).Should().Be(1);
    }

    [FfmpegFact]
    public async Task A_different_file_put_in_place_of_an_output_is_queued_again()
    {
        var source = await QueueByScanAsync("Film.mkv", SourceVideo);
        var placed = await ReplaceAsync(source, MediaKind.Video, ".mkv", OutputVideo);
        await ScanAsync();

        Encode(placed, "-c:v libx264 -preset ultrafast -b:v 8M");
        await ScanAsync();

        (await _files.GetByPathAsync(placed))!.Status.Should().Be(MediaFileStatus.Queued);
    }

    [FfmpegFact]
    public async Task A_replaced_cluster_job_leaves_no_assignment_on_the_output()
    {
        var source = await QueueByScanAsync("Film.mp4", SourceVideo);
        await _files.AssignToRemoteNodeAsync(source, "job", "node", "Node", "127.0.0.1", 6767, "Downloading");

        var placed = await ReplaceAsync(source, MediaKind.Video, ".mkv", OutputVideo);

        (await _files.GetByPathAsync(placed))!.RemoteWorkItemId.Should().BeNull();
        (await _files.GetActiveRemoteJobsAsync()).Should().BeEmpty("a restart would otherwise try to recover a finished job");
    }

    [FfmpegFact]
    public async Task An_output_takes_over_the_record_of_a_file_it_overwrote()
    {
        var source   = await QueueByScanAsync("Film.mp4", SourceVideo);
        var existing = Path.Combine(_library, "Film.mkv");
        await _files.UpsertAsync(new MediaFile
        {
            FilePath = existing, Directory = _library, FileName = "Film.mkv", BaseName = "Film", FileSize = 1, Status = MediaFileStatus.Skipped,
        });

        var placed = await ReplaceAsync(source, MediaKind.Video, ".mkv", OutputVideo);
        await ScanAsync(times: 2);

        placed.Should().Be(existing);
        (await _files.CountAllAsync()).Should().Be(1);
        (await _files.GetByPathAsync(placed))!.Status.Should().Be(MediaFileStatus.Completed);
    }

    [FfmpegFact]
    public async Task An_output_whose_original_lost_its_record_during_the_swap_is_still_recorded()
    {
        var source = await QueueByScanAsync("Film.mp4", SourceVideo);
        await _files.RemoveByPathAsync(source);

        var placed = await ReplaceAsync(source, MediaKind.Video, ".mkv", OutputVideo);
        await ScanAsync(times: 2);

        var row = (await _files.GetByPathAsync(placed))!;
        row.Status.Should().Be(MediaFileStatus.Completed);
        row.Codec.Should().Be("hevc");
    }

    private async Task ScanAsync(int times = 1)
    {
        for (var i = 0; i < times; i++) await _scanner.TriggerScanNowAsync();
    }

    /// <summary> Writes a source file and scans it in, as the library's first scan would. </summary>
    private async Task<string> QueueByScanAsync(string name, string codecArguments)
    {
        var path = Path.Combine(_library, name);
        Encode(path, codecArguments);
        await ScanAsync();
        (await _files.GetByPathAsync(path))!.Status.Should().Be(MediaFileStatus.Queued);
        return path;
    }

    /// <summary> Finishes the source's job with a smaller output; returns the path the output was placed at. </summary>
    private async Task<string> ReplaceAsync(string source, MediaKind kind, string extension, string codecArguments)
    {
        var staged = Path.Combine(_library, $"{Path.GetFileNameWithoutExtension(source)} [snacks]{extension}");
        Encode(staged, codecArguments);
        var item = new WorkItem
        {
            FileName = Path.GetFileName(source), Path = source, Size = new FileInfo(source).Length, Length = 12, Kind = kind,
            Status = WorkItemStatus.Processing,
        };
        new FileInfo(staged).Length.Should().BeLessThan((long)(item.Size * 0.9), "the scan only looks again at a file whose size moved by more than 10%");

        await _transcoder.HandleRemoteCompletion(item, staged, _options);

        var placed = Path.ChangeExtension(source, extension);
        File.Exists(placed).Should().BeTrue();
        return placed;
    }

    /// <summary> Writes twelve seconds of noisy video and tone, dated past the scan's "may still be transferring" window. </summary>
    private static void Encode(string path, string codecArguments)
    {
        var inputs = Path.GetExtension(path) is ".wav" or ".m4a"
            ? "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=12"
            : "-f lavfi -i testsrc2=size=320x240:rate=24:duration=12 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=12 -vf noise=alls=60:allf=t -c:a aac";
        FfmpegTestSupport.Run([.. $"-y -v error {inputs} {codecArguments}".Split(' '), path]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
    }

    private sealed class OfflineHttp : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
