using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Snacks.Controllers;
using Snacks.Data;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Routing;
using Snacks.Services.Slots;
using Snacks.Tests.Fixtures;
using Snacks.Tests.MediaServer;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.Cluster;

[Collection("EnvConfigOverrides")]
public sealed class RemoteRestartTests : IDisposable
{
    private const string Job = "restart-job";
    private const string Worker = "worker";
    private readonly TempWorkDir _work = new();
    private readonly InMemoryDb _database = new();
    private readonly NullHubContext _hub = new();
    private readonly WorkerHttp _http = new();
    private readonly TranscodingService _transcoder;
    private readonly MediaFileRepository _files;
    private readonly ClusterService _cluster;
    private readonly PausedEncoder _encoder = new();

    public RemoteRestartTests()
    {
        var files = new FileService();
        var config = new ConfigFileService(files);
        var probe = new FfprobeService();
        _files = _database.CreateRepository();
        _transcoder = new TranscodingService(files, probe, _hub, _files);
        _cluster = new ClusterService(_transcoder, probe, files, _hub, _http, _files, new StateTransitionService(_files),
            new IntegrationService(config, _http), new NotificationService(config, _http), new EncodeHistoryRepository(_database.Factory),
            new JobKindRouters([_encoder]), new FfmpegCapabilityService());
        _cluster.GetConfig().SharedSecret = "test";
        _cluster.GetConfig().Enabled = true;
        _cluster.GetConfig().Role = "master";
    }

    public void Dispose()
    {
        _encoder.Finish.TrySetResult();
        _cluster.Dispose();
        _transcoder.Dispose();
        _http.Dispose();
        _database.Dispose();
        _work.Dispose();
    }

    // Local handler only. No discovery timers or network calls to real peers.
    private sealed class WorkerHttp : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        public ConcurrentQueue<string> Requests { get; } = new();
        public object Heartbeat { get; set; } = new { nodeId = Worker };
        public Func<int, CancellationToken, Task<object>>? Probe { get; set; }
        public object Ownership { get; set; } = new { tracked = true, recovering = false };
        public HttpStatusCode LookupStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode OutputStatus { get; set; } = HttpStatusCode.OK;
        public TaskCompletionSource<byte[]> Output { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue(path);
            if (path.EndsWith("/heartbeat", StringComparison.Ordinal))
            {
                var report = Probe == null ? Heartbeat : await Probe(request.RequestUri.Port, ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(report) };
            }
            if (path == $"/api/cluster/jobs/{Job}")
                return new HttpResponseMessage(LookupStatus) { Content = JsonContent.Create(Ownership) };
            if (path.EndsWith("/complete", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK);
            if (path.EndsWith("/output", StringComparison.Ordinal))
            {
                DownloadStarted.TrySetResult();
                if (OutputStatus != HttpStatusCode.OK) return new HttpResponseMessage(OutputStatus);
                var bytes = await Output.Task.WaitAsync(ct);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                response.Headers.Add("X-Total-Size", bytes.Length.ToString());
                response.Content.Headers.ContentRange = new(0, bytes.Length - 1, bytes.Length);
                return response;
            }
            if (path.EndsWith("/sidecars", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { sidecars = Array.Empty<string>() }) };
            return new HttpResponseMessage(request.Method == HttpMethod.Delete ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        }
    }

    private sealed class PausedEncoder : IJobKindRouter
    {
        public MediaKind Kind => MediaKind.Video;
        public string? SyntheticDeviceId => null;
        public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void PinRemoteEncoderOptions(EncoderOptions options, string deviceId, Func<string, string?> devicePathResolver) { }
        public int ScoreSlot(ClusterNode node, HardwareDevice device, WorkItem item, EncoderOptions options, ScoreContext ctx) => 1;
        public string ExpectedOutputExtension(EncoderOptions options) => ".mkv";

        public async Task EncodeRemoteAsync(WorkItem item, EncoderOptions options, CancellationToken ct)
        {
            var path = Path.Combine(options.EncodeDirectory!, "Film [snacks].mkv");
            File.WriteAllText(path, "partial");
            item.Progress = 100;
            Written.SetResult();
            await Finish.Task.WaitAsync(ct);
            File.AppendAllText(path, " and finished");
        }
    }

    [Fact]
    public async Task Worker_only_publishes_the_main_file_after_the_encoder_exits_successfully()
    {
        var directory = _cluster.GetNodeTempDirectory(Job);
        var input = Path.Combine(directory, "Film.mp4");
        var output = Path.Combine(directory, "Film [snacks].mkv");
        File.WriteAllText(input, "source");
        File.WriteAllText(Path.Combine(directory, "Film [snacks].eng.srt"), "subtitle");
        File.WriteAllText(output, "orphan from an interrupted encode");
        var endpoint = new ClusterController(_cluster, null!, _hub, null!, null!, null!);
        (await endpoint.DownloadOutput(Job)).Should().BeOfType<NotFoundObjectResult>();
        var metadata = new JobMetadata { JobId = Job, FileName = "Film.mp4", FileSize = new FileInfo(input).Length, Kind = MediaKind.Video };
        (await _cluster.StartAutonomousEncodingAsync(Job, metadata, input)).Started.Should().BeTrue();
        await _encoder.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _cluster.GetActiveJobs().Single().Progress.Should().Be(100);
        _cluster.GetCompletedJobIds().Should().BeEmpty();
        (await endpoint.DownloadOutput(Job)).Should().BeOfType<NotFoundObjectResult>();
        _encoder.Finish.SetResult();
        await WaitForAsync(() => _cluster.GetCompletedJobIds().Contains(Job) && _cluster.GetActiveJobs().Count == 0);
        _cluster.GetOutputFileForJob(Job).Should().Be(output);
        File.ReadAllText(output).Should().Be("partial and finished");

        // Even if discovery has no current master URL, a heartbeat can start a download.
        var restarted = NewWorker();
        await restarted.RestorePendingOutputsAsync();
        restarted.GetOutputFileForJob(Job).Should().Be(output);
    }

    private async Task<string> AssignAsync(string phase, string jobId = Job, string nodeId = Worker, int port = 6901)
    {
        var path = Path.Combine(_work.Path, jobId == Job ? "Film.mkv" : jobId + ".mkv");
        FfmpegTestSupport.Run("-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=4", "-c:v", "libx264", "-preset", "ultrafast", path);
        await _files.UpsertAsync(new MediaFile
        {
            FilePath = path, Directory = _work.Path, FileName = Path.GetFileName(path), BaseName = Path.GetFileNameWithoutExtension(path),
            Kind = MediaKind.Video, FileSize = new FileInfo(path).Length, Status = MediaFileStatus.Processing,
        });
        await _files.AssignToRemoteNodeAsync(path, jobId, nodeId, nodeId, "127.0.0.1", port, phase, "cpu");
        return path;
    }

    private ClusterNodeJobService NewWorker()
    {
        var nodes = new ConcurrentDictionary<string, ClusterNode>();
        var config = new ClusterConfig { NodeId = Worker, Role = "node", SharedSecret = "test" };
        var discovery = new ClusterDiscoveryService(config, _hub, _http, _transcoder, new FfmpegCapabilityService(), nodes);
        return new ClusterNodeJobService(_transcoder, _hub, _http, discovery, nodes,
            new IntegrationService(new ConfigFileService(new FileService()), _http), new JobKindRouters([_encoder])) { Config = config };
    }

    private PendingCompletion[] SavedCompletions() => JsonSerializer.Deserialize<PendingCompletion[]>(
        File.ReadAllText(Path.Combine(_work.ConfigDir, "pending-completions.json")), JsonSerializerOptions.Web)!;

    [Theory]
    [InlineData("Film.mp4")]
    [InlineData("Film [snacks].mkv")]
    public async Task Worker_restart_restores_only_recorded_outputs_by_source_or_output_name(string recordedName)
    {
        var worker = NewWorker();
        string ScratchOutput(string id) => Path.Combine(worker.GetNodeTempDirectory(id), "Film [snacks].mkv");
        File.WriteAllText(ScratchOutput(Job), "finished");
        File.WriteAllText(Path.ChangeExtension(ScratchOutput(Job), "eng.srt"), "subtitle");
        File.WriteAllText(ScratchOutput("unconfirmed"), "partial");
        await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, recordedName, videoCopy: true);
        await worker.RestorePendingOutputsAsync();
        worker.GetOutputFileForJob(Job).Should().Be(ScratchOutput(Job));
        worker.GetOutputFileForJob("unconfirmed").Should().BeNull();
        worker.VideoCopyJobIds().Should().Equal(Job);
        await worker.CleanupJobFilesAsync(Job);
        worker.GetOutputFileForJob(Job).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_restart_after_ack_keeps_the_result_until_delete_or_confirmed_abandonment(bool explicitDelete)
    {
        var worker = NewWorker();
        var dir = worker.GetNodeTempDirectory(Job);
        var path = Path.Combine(dir, "Film [snacks].mkv");
        File.WriteAllText(path, "finished media");
        var receipt = await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, Path.GetFileName(path), videoCopy: true);
        await worker.RestorePendingOutputsAsync();
        await worker.RetryPendingCompletionsAsync();
        _http.Requests.Count(p => p.EndsWith("/complete")).Should().Be(1);

        worker = NewWorker();
        await worker.RestorePendingOutputsAsync();
        await worker.RetryPendingCompletionsAsync();
        _http.Requests.Count(p => p.EndsWith("/complete")).Should().Be(1, "a restart must retain the acknowledgement");
        worker.GetOutputFileForJob(Job).Should().Be(path);
        worker.VideoCopyJobIds().Should().Equal(Job);
        _http.Ownership = new { tracked = false, recovering = true };
        await worker.RetryPendingCompletionsAsync();
        _http.LookupStatus = HttpStatusCode.ServiceUnavailable;
        await worker.RetryPendingCompletionsAsync();
        _http.LookupStatus = HttpStatusCode.NotFound;
        await worker.RetryPendingCompletionsAsync();
        File.Exists(path).Should().BeTrue("only a definitive answer can release the media");

        if (explicitDelete) await worker.CleanupJobFilesAsync(Job);
        else
        {
            _http.LookupStatus = HttpStatusCode.OK;
            _http.Ownership = new { tracked = false, recovering = false };
            await worker.RetryPendingCompletionsAsync();
        }
        worker.IsProcessingRemoteJob().Should().BeFalse();
        Directory.Exists(dir).Should().BeFalse();
        await worker.AcknowledgeCompletionAsync(receipt); // delayed duplicate acknowledgement
        var restarted = NewWorker();
        await restarted.RestorePendingOutputsAsync();
        restarted.GetCompletedJobIds().Should().BeEmpty();
        Directory.Exists(dir).Should().BeFalse("cleanup removed the durable record too");
    }

    [Fact]
    public async Task A_missing_published_output_cannot_be_substituted_with_another_container()
    {
        var worker = NewWorker();
        var directory = worker.GetNodeTempDirectory(Job);
        await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, "Film [snacks].mkv");
        File.WriteAllText(Path.Combine(directory, "Film [snacks].mp4"), "other attempt");
        await worker.RestorePendingOutputsAsync();
        worker.GetOutputFileForJob(Job).Should().BeNull();
        SavedCompletions().Should().BeEmpty();
    }

    [Fact]
    public async Task Restore_prunes_missing_empty_and_ambiguous_outputs_and_preserves_valid_receipts()
    {
        var worker = NewWorker();
        const string name = "Film [snacks].mkv";
        Task<PendingCompletion> Save(string id, string file = name) =>
            worker.PersistCompletedJobAsync(id, "http://127.0.0.1:6901", null, file);
        string Output(string id, string file = name) => Path.Combine(worker.GetNodeTempDirectory(id), file);

        File.WriteAllText(Output("ready"), "finished");
        var ready = await Save("ready");
        await worker.RestorePendingOutputsAsync();
        await worker.AcknowledgeCompletionAsync(ready);

        await Save("gone");
        File.WriteAllText(Output("empty"), "");
        await Save("empty");
        var ambiguous = Output("ambiguous");
        File.WriteAllText(ambiguous, "first");
        File.WriteAllText(Output("ambiguous", "Film [snacks].mp4"), "second");
        await Save("ambiguous", "Film.avi");
        var sentinel = Output("shared", "_shared.json");
        File.WriteAllText(sentinel, """{"inputPath":"source","outputPath":"shared-result"}""");
        await Save("shared");

        var restarted = NewWorker();
        await restarted.RestorePendingOutputsAsync();
        var saved = SavedCompletions();
        saved.Select(c => c.JobId).Should().BeEquivalentTo(["ready", "shared"]);
        saved.Single(c => c.JobId == "ready").Acknowledged.Should().BeTrue();
        restarted.SharedOutputJobIds().Should().Equal("shared");
        File.Exists(ambiguous).Should().BeTrue("restore only prunes records");

        // A later restart cannot adopt a file that appears under a discarded name.
        File.WriteAllText(Output("gone"), "unrelated");
        var next = NewWorker();
        await next.RestorePendingOutputsAsync();
        next.GetCompletedJobIds().Should().BeEquivalentTo(["ready", "shared"]);
        next.CleanupAllRemoteJobs();
        File.Exists(sentinel).Should().BeTrue();
        File.Exists(next.GetOutputFileForJob("ready")).Should().BeTrue();
        Directory.Exists(Path.GetDirectoryName(ambiguous)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_recovers_an_acknowledged_output_when_a_missing_or_empty_scratch_mount_returns(bool emptyMountPoint)
    {
        var mount = Path.Combine(_work.Path, "scratch");
        var offline = Path.Combine(_work.Path, "offline");
        var worker = NewWorker();
        worker.Config.NodeTempDirectory = mount;
        const string name = "Film [snacks].mkv";
        var folder = worker.GetNodeTempDirectory(Job);
        var output = Path.Combine(folder, name);
        File.WriteAllText(output, "finished");
        var receipt = await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, name);
        await worker.RestorePendingOutputsAsync();
        await worker.AcknowledgeCompletionAsync(receipt);

        Directory.Move(mount, offline);
        if (emptyMountPoint) Directory.CreateDirectory(mount);
        var restarted = NewWorker();
        restarted.Config.NodeTempDirectory = mount;
        await restarted.RestorePendingOutputsAsync();
        await restarted.RetryPendingCompletionsAsync();
        SavedCompletions().Should().ContainSingle().Which.Acknowledged.Should().BeTrue();
        (await restarted.IsAwaitingScratchAsync(Job)).Should().BeTrue();
        restarted.GetCompletedJobIds().Should().BeEmpty();
        restarted.GetOutputFileForJob(Job).Should().BeNull();
        Directory.Exists(folder).Should().BeFalse("checking for a mount must not create the missing job folder");
        _http.Requests.Should().ContainSingle("even a held output checks ownership").Which.Should().Be($"/api/cluster/jobs/{Job}");

        if (emptyMountPoint)
        {
            Directory.CreateDirectory(Path.Combine(mount, "other-job"));
            await restarted.RetryPendingCompletionsAsync();
            SavedCompletions().Should().ContainSingle();
            Directory.Move(mount, Path.Combine(_work.Path, "placeholder"));
        }
        Directory.Move(offline, mount);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-2));
        restarted.CleanupOldRemoteJobs(24);
        await restarted.RetryPendingCompletionsAsync();
        (await restarted.IsAwaitingScratchAsync(Job)).Should().BeFalse();
        restarted.GetOutputFileForJob(Job).Should().Be(output);
        File.ReadAllText(output).Should().Be("finished");
        _http.Requests.Should().OnlyContain(p => p == $"/api/cluster/jobs/{Job}");
    }

    [Fact]
    public async Task A_replacement_disk_without_the_saved_job_stops_holding_the_download_after_the_grace_period()
    {
        var worker = NewWorker();
        var clock = new ManualTimeProvider();
        worker.ScratchClock = clock;
        var mount = Directory.CreateDirectory(Path.Combine(_work.Path, "scratch")).FullName;
        worker.Config.NodeTempDirectory = mount;
        await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, "Film [snacks].mkv");
        await worker.RestorePendingOutputsAsync();
        var other = Directory.CreateDirectory(Path.Combine(mount, "unrelated")).FullName;

        clock.Advance(ClusterFileTransferService.WorkerStorageGrace - TimeSpan.FromSeconds(1));
        await worker.RetryPendingCompletionsAsync();
        (await worker.IsAwaitingScratchAsync(Job)).Should().BeTrue();
        SavedCompletions().Should().ContainSingle();
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.RetryPendingCompletionsAsync();

        (await worker.IsAwaitingScratchAsync(Job)).Should().BeFalse();
        worker.GetOutputFileForJob(Job).Should().BeNull();
        SavedCompletions().Should().BeEmpty();
        Directory.Exists(other).Should().BeTrue();
        _http.Requests.Should().OnlyContain(p => p == $"/api/cluster/jobs/{Job}");
    }

    [Fact]
    public async Task An_offline_disk_cannot_extend_the_download_deadline_or_hide_an_abandoned_job()
    {
        var worker = NewWorker();
        var clock = new ManualTimeProvider();
        worker.ScratchClock = clock;
        var mount = Path.Combine(_work.Path, "offline");
        worker.Config.NodeTempDirectory = mount;
        await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, "Film [snacks].mkv");
        await worker.RestorePendingOutputsAsync();
        _http.Ownership = new { tracked = false, recovering = true };
        await worker.RetryPendingCompletionsAsync();
        (await worker.IsAwaitingScratchAsync(Job)).Should().BeTrue();
        _http.LookupStatus = HttpStatusCode.NotFound;
        clock.Advance(ClusterFileTransferService.WorkerStorageGrace);
        await worker.RetryPendingCompletionsAsync();
        (await worker.IsAwaitingScratchAsync(Job)).Should().BeFalse("a downloader must receive 404 after the deadline");
        SavedCompletions().Should().ContainSingle("an offline disk and a legacy lookup cannot confirm a loss");
        _http.LookupStatus = HttpStatusCode.OK;
        _http.Ownership = new { tracked = false, recovering = false };
        await worker.RetryPendingCompletionsAsync();
        SavedCompletions().Should().BeEmpty();
        Directory.Exists(mount).Should().BeFalse();
        _http.Requests.Should().Equal(Enumerable.Repeat($"/api/cluster/jobs/{Job}", 3));
    }

    [Fact]
    public async Task Restore_still_prunes_a_missing_job_on_populated_custom_storage()
    {
        var worker = NewWorker();
        worker.Config.NodeTempDirectory = Path.Combine(_work.Path, "scratch");
        var file = Path.Combine(worker.GetNodeTempDirectory("other-job"), "Film [snacks].mkv");
        File.WriteAllText(file, "finished");
        await worker.PersistCompletedJobAsync(Job, "", null, "Missing [snacks].mkv");
        await worker.PersistCompletedJobAsync("other-job", "", null, Path.GetFileName(file));
        await worker.RestorePendingOutputsAsync();
        SavedCompletions().Should().ContainSingle().Which.JobId.Should().Be("other-job");
        worker.GetOutputFileForJob("other-job").Should().Be(file);
    }

    [Fact]
    public async Task Old_ownership_response_cannot_remove_a_newer_completion_for_the_same_job()
    {
        var worker = NewWorker();
        var path = Path.Combine(worker.GetNodeTempDirectory(Job), "Film [snacks].mkv");
        File.WriteAllText(path, "old output");
        var old = await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, Path.GetFileName(path));
        await worker.RestorePendingOutputsAsync();
        await worker.CleanupJobFilesAsync(Job);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "new output");
        await worker.PersistCompletedJobAsync(Job, "http://127.0.0.1:6901", null, Path.GetFileName(path));
        await worker.RestorePendingOutputsAsync();
        await worker.CleanupJobFilesAsync(Job, old);
        File.ReadAllText(worker.GetOutputFileForJob(Job)!).Should().Be("new output");
    }

    [Fact]
    public void Recovery_counts_existing_work_even_when_the_limit_has_shrunk_but_never_starts_new_work_over_the_cap()
    {
        var ledger = new SlotLedger((_, _) => 1);
        ledger.TryRestoreBatch(Worker, "cpu", Job, "First", SlotPhase.Encoding).Should().BeTrue();
        ledger.TryRestoreBatch(Worker, "cpu", "second", "Second", SlotPhase.Downloading).Should().BeTrue();
        ledger.TryRestoreBatch(Worker, "cpu", Job, "First", SlotPhase.Encoding).Should().BeFalse();
        ledger.TryRestoreBatch(Worker, "cpu", "third", "Third", SlotPhase.Uploading).Should().BeFalse();
        ledger.UsedDeviceSlots(Worker, "cpu").Should().Be(2);
        ledger.TryReserve(Worker, "cpu", "third", "Third").Should().BeFalse();
    }

    [Theory]
    [InlineData("Receiving", true, false, false, true, false)]
    [InlineData("Encoding", true, true, true, false, false)]
    [InlineData("Downloading", false, false, true, false, false)]
    [InlineData("Downloading", false, true, false, false, true)]
    public void Only_confirmed_completion_may_start_a_download(string phase, bool receiving, bool completed,
                                                               bool expectEncoding, bool expectReceiving, bool expectCompleted)
    {
        var heartbeat = JsonSerializer.SerializeToElement(new
        {
            activeJobs = new[] { new { jobId = Job, phase, progress = 100 } },
            receivingJobIds = receiving ? new[] { Job } : [],
            completedJobIds = completed ? new[] { Job } : [],
        });
        var state = ClusterService.ReadWorkerJob(heartbeat, Job);
        (state.Encoding, state.Receiving, state.Completed).Should().Be((expectEncoding, expectReceiving, expectCompleted));
    }

    private async Task RunOrphanCheckAsync()
    {
        using var scan = new AutoScanService(new FileService(), new FfprobeService(), _transcoder, _files, _hub, _cluster, null!);
        await scan.ResumeRemoteQueueItemsAsync();
    }

    [FfmpegFact]
    public async Task Restart_reattaches_to_a_live_encode_even_with_a_stale_download_phase_and_receiving_flag()
    {
        var path = await AssignAsync("Downloading");
        _http.Heartbeat = new
        {
            nodeId = Worker, activeJobs = new[] { new { jobId = Job, phase = "Encoding", progress = 64, deviceId = "cpu" } },
            receivingJobIds = new[] { Job }, completedJobIds = new[] { "other" },
            capabilities = new { devices = new[] { new { deviceId = "cpu", defaultConcurrency = 1 } } },
        };
        await _cluster.RecoverRemoteJobsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await RunOrphanCheckAsync();
        _http.Requests.Should().Equal("/api/cluster/heartbeat");
        var item = _transcoder.GetWorkItem(Job)!;
        (item.Status, item.Progress, item.TransferProgress).Should().Be((WorkItemStatus.Processing, 64, 0));
        _cluster.GetRemoteJobPhase(Job).Should().Be("Encoding");
        (await _files.GetByPathAsync(path))!.RemoteJobPhase.Should().Be("Encoding");
        _cluster.GetNodes().Single().Capabilities!.Devices.Single().DeviceId.Should().Be("cpu");
        (await _files.GetByPathAsync(path))!.AssignedNodeId.Should().Be(Worker);
        (await _files.CountQueuedLocalAsync()).Should().Be(0);
        _cluster.SlotLedger.GetReservation(Job)!.Phase.Should().Be(SlotPhase.Encoding);
        _cluster.SlotLedger.TryReserve(Worker, "cpu", "new-job", "new.mkv").Should().BeFalse();
        await _cluster.HandleRemoteProgressAsync(Job, new JobProgress { Progress = 76, Phase = "Encoding" });
        item.Progress.Should().Be(76);
    }

    [FfmpegFact]
    public async Task Completed_worker_download_runs_outside_startup_and_finalizes_exactly_once()
    {
        var path = await AssignAsync("Encoding");
        var output = Path.Combine(_work.Path, "Film [snacks].mkv");
        var smaller = Path.Combine(_work.Path, "worker.mkv");
        FfmpegTestSupport.Run("-v", "error", "-i", path, "-c:v", "libx264", "-crf", "38", smaller);
        _http.Heartbeat = new { nodeId = Worker, completedJobIds = new[] { Job } };
        await _cluster.RecoverRemoteJobsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await _http.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _cluster.RecoveryCompleteTask.IsCompleted.Should().BeTrue();
        var snapshot = (await _files.GetByPathAsync(path))!;
        await RunOrphanCheckAsync();
        (await _files.GetByPathAsync(path))!.AssignedNodeId.Should().Be(Worker);
        var item = _transcoder.GetWorkItem(Job)!;
        item.Status.Should().Be(WorkItemStatus.Downloading);
        await _cluster.HandleRemoteProgressAsync(Job, new JobProgress { Progress = 99, Phase = "Encoding" });
        _cluster.GetRemoteJobPhase(Job).Should().Be("Downloading");
        await _cluster.HandleRemoteCompletionAsync(Job, "http://127.0.0.1:6901");
        _http.Output.SetResult(File.ReadAllBytes(smaller));
        await WaitForAsync(() => !_cluster.SlotLedger.Contains(Job));
        item.Status.Should().Be(WorkItemStatus.Completed, item.ErrorMessage);
        _http.Requests.Count(p => p.EndsWith("/output", StringComparison.Ordinal)).Should().Be(1);
        (await _files.ReleaseRemoteOrphanAsync(snapshot, true)).Should().BeFalse("a late cleanup cannot undo finalization");
        (await _files.GetByPathAsync(path))!.AssignedNodeId.Should().BeNull();
        File.ReadAllBytes(output).Should().Equal(File.ReadAllBytes(smaller));
    }

    [FfmpegFact]
    public async Task A_blocked_worker_does_not_hold_other_workers_and_one_heartbeat_covers_every_slot()
    {
        await AssignAsync("Encoding", "slow-a", "slow", 6902);
        await AssignAsync("Encoding", "slow-b", "slow", 6902);
        await AssignAsync("Encoding", "fast-a");
        await AssignAsync("Encoding", "fast-b");
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new ConcurrentQueue<int>();
        _http.Probe = async (port, token) =>
        {
            probes.Enqueue(port);
            var nodeId = port == 6902 ? "slow" : Worker;
            var prefix = port == 6902 ? "slow" : "fast";
            if (port == 6902) await slow.Task.WaitAsync(token);
            return new { nodeId, activeJobs = new[] { new { jobId = prefix + "-a", progress = 25 }, new { jobId = prefix + "-b", progress = 75 } } };
        };
        var recovery = _cluster.RecoverRemoteJobsAsync();
        try
        {
            await WaitForAsync(() => _cluster.GetRemoteJobPhase("fast-b") == "Encoding");
            _cluster.RecoveryCompleteTask.IsCompleted.Should().BeFalse();
            _cluster.SlotLedger.UsedDeviceSlots(Worker, "cpu").Should().Be(2);
            probes.Should().BeEquivalentTo([6901, 6902]);

            var healthy = _cluster.GetNodes().Single(n => n.NodeId == Worker);
            var blocked = _cluster.GetNodes().Single(n => n.NodeId == "slow");
            healthy.RegisteredAt = blocked.RegisteredAt = DateTime.UtcNow.AddMinutes(-6);
            blocked.LastHeartbeat = blocked.RegisteredAt;
            await WaitForAsync(() => _cluster.IsNodeWarmedUp(healthy));
            _cluster.IsNodeWarmedUp(blocked).Should().BeFalse();
            var last = healthy.LastHeartbeat;
            await _cluster.RunHeartbeatAsync();
            await WaitForAsync(() => healthy.LastHeartbeat > last);
            _cluster.GetNodes().Should().Contain(blocked, "a worker being recovered is exempt from stale-node removal");
        }
        finally
        {
            slow.TrySetResult();
            await recovery;
        }
        probes.Should().BeEquivalentTo([6901, 6901, 6902], "only the healthy worker gets a regular heartbeat during recovery");
        _cluster.SlotLedger.UsedDeviceSlots("slow", "cpu").Should().Be(2);
        _cluster.GetNodes().Should().OnlyContain(n => n.LastHeartbeat > DateTime.UtcNow.AddSeconds(-30));
    }

    [FfmpegFact]
    public async Task A_different_worker_at_the_saved_address_is_not_retried_or_used_for_downloads()
    {
        var path = await AssignAsync("Encoding");
        _http.Heartbeat = new { nodeId = "replacement", completedJobIds = new[] { Job } };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _cluster.RecoverRemoteJobsAsync(timeout.Token);
        timeout.IsCancellationRequested.Should().BeFalse();
        _http.Requests.Should().Equal("/api/cluster/heartbeat");
        _cluster.GetNodes().Should().BeEmpty();
        (await _files.GetByPathAsync(path))!.Status.Should().Be(MediaFileStatus.Queued);
    }

    [FfmpegFact]
    public async Task A_missing_worker_job_never_probes_for_or_imports_a_scratch_file()
    {
        var path = await AssignAsync("Encoding");
        _http.Heartbeat = new { nodeId = Worker, activeJobs = new[] { new { jobId = "another", progress = 100 } } };
        await _cluster.RecoverRemoteJobsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        _http.Requests.Should().Equal("/api/cluster/heartbeat");
        var row = (await _files.GetByPathAsync(path))!;
        row.AssignedNodeId.Should().BeNull();
        row.Status.Should().Be(MediaFileStatus.Queued);
        _cluster.SlotLedger.Contains(Job).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task A_shared_output_is_placed_locally_after_restart_without_requesting_a_download()
    {
        var path = await AssignAsync("Encoding");
        var shared = Path.Combine(_work.Path, "Film [snacks].mkv");
        FfmpegTestSupport.Run("-v", "error", "-i", path, "-c:v", "libx264", "-crf", "38", shared);
        _http.Heartbeat = new { nodeId = Worker, completedJobIds = new[] { Job }, sharedOutputJobIds = new[] { Job } };
        await _cluster.RecoverRemoteJobsAsync();
        await WaitForAsync(() => !_cluster.SlotLedger.Contains(Job));
        _transcoder.GetWorkItem(Job)!.Status.Should().Be(WorkItemStatus.Completed);
        _http.Requests.Should().NotContain(p => p.EndsWith("/output"));
        File.Exists(shared).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task A_shared_file_that_appears_late_is_still_accepted()
    {
        var clock = new ManualTimeProvider();
        _cluster.OutputClock = clock;
        var source = await AssignAsync("Encoding");
        var staged = Path.Combine(_work.Path, "staged.mkv");
        var shared = Path.Combine(_work.Path, "Film [snacks].mkv");
        FfmpegTestSupport.Run("-v", "error", "-i", source, "-c:v", "libx264", "-crf", "38", staged);
        _http.Heartbeat = new { nodeId = Worker, completedJobIds = new[] { Job }, sharedOutputJobIds = new[] { Job } };
        await _cluster.RecoverRemoteJobsAsync();
        var item = _transcoder.GetWorkItem(Job)!;
        // Let the worker's completion survive multiple polls with no visible file.
        await WaitForAsync(() => clock.ActiveTimers == 1);
        clock.Advance(TimeSpan.FromSeconds(2));
        await WaitForAsync(() => clock.ActiveTimers == 1);
        clock.Advance(TimeSpan.FromSeconds(30));
        await WaitForAsync(() => clock.ActiveTimers == 1);
        item.WaitReason.Should().NotBeNull();
        item.Status.Should().Be(WorkItemStatus.Downloading);
        _cluster.SlotLedger.Contains(Job).Should().BeTrue();
        File.Move(staged, shared);
        clock.Advance(TimeSpan.FromSeconds(2));
        await WaitForAsync(() => !_cluster.SlotLedger.Contains(Job));
        item.Status.Should().Be(WorkItemStatus.Completed);
        item.WaitReason.Should().BeNull();
        _http.Requests.Should().NotContain(p => p.EndsWith("/output"));
    }

    [FfmpegFact]
    public async Task A_shared_file_that_never_appears_has_a_deadline_and_requeues_cleanly()
    {
        var path = await AssignAsync("Encoding");
        var clock = new ManualTimeProvider();
        _cluster.OutputClock = clock;
        _http.Heartbeat = new { nodeId = Worker, completedJobIds = new[] { Job }, sharedOutputJobIds = new[] { Job }, videoCopyJobIds = new[] { Job } };
        await _cluster.RecoverRemoteJobsAsync();
        var item = _transcoder.GetWorkItem(Job)!;
        await WaitForAsync(() => clock.ActiveTimers == 1);
        clock.Advance(_cluster.SharedOutputVisibilityTimeout);
        await WaitForAsync(() => item.Status == WorkItemStatus.Pending);
        _cluster.SlotLedger.Contains(Job).Should().BeFalse();
        item.WaitReason.Should().BeNull();
        item.OutputUsedVideoCopy.Should().BeNull();
        File.Exists(path).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task Persistent_worker_storage_errors_release_the_slot_within_one_grace_period()
    {
        var path = await AssignAsync("Encoding");
        var source = File.ReadAllBytes(path);
        var clock = new ManualTimeProvider();
        _cluster.OutputClock = clock;
        _http.Heartbeat = new { nodeId = Worker, activeJobs = new[] { new { jobId = Job, phase = "Encoding" } } };
        await _cluster.RecoverRemoteJobsAsync();
        _http.OutputStatus = HttpStatusCode.ServiceUnavailable;
        var download = _cluster.HandleRemoteCompletionAsync(Job, "http://127.0.0.1:6901", videoCopy: true);
        await WaitForAsync(() => clock.ActiveTimers == 1);
        var item = _transcoder.GetWorkItem(Job)!;
        item.WaitReason.Should().Contain("worker storage");
        _cluster.SlotLedger.Contains(Job).Should().BeTrue();
        clock.Advance(ClusterFileTransferService.WorkerStorageGrace);
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        item.Status.Should().Be(WorkItemStatus.Pending);
        item.WaitReason.Should().BeNull();
        item.OutputUsedVideoCopy.Should().BeNull();
        _cluster.SlotLedger.Contains(Job).Should().BeFalse();
        _cluster.OwnsRemoteJob(Job).Should().BeFalse();
        (await _files.GetByPathAsync(path))!.Status.Should().Be(MediaFileStatus.Queued);
        File.ReadAllBytes(path).Should().Equal(source);
        clock.ActiveTimers.Should().Be(0);
    }

    [FfmpegFact]
    public async Task A_temporarily_unavailable_worker_can_complete_the_original_download()
    {
        var path = await AssignAsync("Encoding");
        var encoded = Path.Combine(_work.Path, "encoded.mkv");
        FfmpegTestSupport.Run("-v", "error", "-i", path, "-c:v", "libx264", "-crf", "38", encoded);
        var clock = new ManualTimeProvider();
        _cluster.OutputClock = clock;
        _http.Heartbeat = new { nodeId = Worker, completedJobIds = new[] { Job } };
        _http.OutputStatus = HttpStatusCode.ServiceUnavailable;
        await _cluster.RecoverRemoteJobsAsync();
        await WaitForAsync(() => clock.ActiveTimers == 1);
        _http.Output.SetResult(File.ReadAllBytes(encoded));
        _http.OutputStatus = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => !_cluster.SlotLedger.Contains(Job));
        var item = _transcoder.GetWorkItem(Job)!;
        item.Status.Should().Be(WorkItemStatus.Completed, item.ErrorMessage);
        item.WaitReason.Should().BeNull();
        _http.Requests.Count(p => p.EndsWith("/output")).Should().Be(2);
    }

    [FfmpegFact]
    public async Task Exhausted_transfer_retries_clear_copy_permission_before_a_new_attempt()
    {
        await AssignAsync("Encoding");
        _http.Heartbeat = new { nodeId = Worker, activeJobs = new[] { new { jobId = Job, phase = "Encoding", progress = 76 } } };
        await _cluster.RecoverRemoteJobsAsync();
        var item = _transcoder.GetWorkItem(Job)!;
        _http.Output.SetCanceled();
        for (var i = 0; i < 10; i++)
        {
            await _cluster.HandleRemoteCompletionAsync(Job, "http://127.0.0.1:6901", videoCopy: i == 0);
            if (i < 9) item.OutputUsedVideoCopy.Should().BeTrue();
        }
        item.Status.Should().Be(WorkItemStatus.Pending);
        item.OutputUsedVideoCopy.Should().BeNull();
        _cluster.SlotLedger.Contains(Job).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task An_invalid_download_resets_progress_and_releases_the_slot_after_bounded_retries()
    {
        var path = await AssignAsync("Encoding");
        var source = File.ReadAllBytes(path);
        _http.Heartbeat = new { nodeId = Worker, activeJobs = new[] { new { jobId = Job, phase = "Encoding", progress = 98 } } };
        await _cluster.RecoverRemoteJobsAsync();
        var item = _transcoder.GetWorkItem(Job)!;
        _http.Output.SetResult([1, 2, 3, 4]);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await _cluster.HandleRemoteCompletionAsync(Job, "http://127.0.0.1:6901", videoCopy: attempt == 1);
            item.TransferProgress.Should().Be(0);
            if (attempt < 3)
            {
                item.ErrorMessage.Should().Contain("retrying");
                item.OutputUsedVideoCopy.Should().BeTrue("the file is still from the same encode");
            }
        }
        item.Status.Should().Be(WorkItemStatus.Pending);
        item.OutputUsedVideoCopy.Should().BeNull("a new encode must earn its own copy exemption");
        TranscodingService.ShouldKeepEncodedOutput(new EncoderOptions { EncodingMode = EncodingMode.Transcode },
            item, 100, 101, item.OutputUsedVideoCopy).Keep.Should().BeFalse();
        _cluster.SlotLedger.Contains(Job).Should().BeFalse();
        (await _files.GetByPathAsync(path))!.AssignedNodeId.Should().BeNull();
        File.ReadAllBytes(path).Should().Equal(source);
    }

    [Fact]
    public async Task A_storage_retry_cannot_truncate_the_partial_download_before_receiving_replacement_bytes()
    {
        var path = Path.Combine(_work.Path, "partial.mkv");
        const long length = 2L * ClusterFileTransferService.ChunkSize + 12;
        using (var file = File.Create(path)) file.SetLength(length);
        _http.OutputStatus = HttpStatusCode.ServiceUnavailable;
        using var client = _http.CreateClient("");
        var item = new WorkItem { Id = Job, Status = WorkItemStatus.Downloading };
        var transfer = new ClusterFileTransferService(_hub, _http);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
                transfer.DownloadFileFromNodeAsync(client, "http://127.0.0.1:6901", Job, path, item).WaitAsync(TimeSpan.FromSeconds(2)));
            failure.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            new FileInfo(path).Length.Should().Be(length);
        }
    }

    [Fact]
    public async Task A_resumed_download_never_appends_a_repeated_first_chunk_to_the_previous_file()
    {
        var path = Path.Combine(_work.Path, "partial.mkv");
        using (var stale = File.Create(path)) stale.SetLength(ClusterFileTransferService.ChunkSize + 12);
        byte[] complete = [1, 2, 3, 4];
        _http.Output.SetResult(complete);
        using var client = _http.CreateClient("");
        var item = new WorkItem { Id = Job, Status = WorkItemStatus.Downloading };
        await new ClusterFileTransferService(_hub, _http).DownloadFileFromNodeAsync(client, "http://127.0.0.1:6901", Job, path, item);
        File.ReadAllBytes(path).Should().Equal(complete);
        item.TransferProgress.Should().Be(100);
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(20, timeout.Token);
    }
}
