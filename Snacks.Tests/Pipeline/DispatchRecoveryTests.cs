using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Slots;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.Pipeline;

/// <summary>
///     Pins the scheduler's dispatch-failure recovery: a throw between "item left the
///     queue" and "job task spawned" must release the slot reservation and requeue the
///     item (the historical leak held a capacity-1 device slot until app restart), and
///     the orphan-reservation reaper must free any local reservation with no backing
///     active job — without ever touching live encodes or remote reservations.
///
///     In the EnvConfigOverrides collection because the Finalise test mutates the
///     process-wide SNACKS_WORK_DIR — every suite touching that env var must
///     serialize together or it races the auth/config round-trip tests.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class DispatchRecoveryTests : IDisposable
{
    private readonly InMemoryDb _db = new();

    private readonly List<TranscodingService> _services = new();

    /// <summary> The services a test made go before the database, so no scheduler loop outlives it. </summary>
    public void Dispose()
    {
        foreach (var service in _services) service.Dispose();
        _db.Dispose();
    }

    private TranscodingService NewService(out SlotLedger ledger)
    {
        var svc = new TranscodingService(
            new FileService(), new FfprobeService(), new NullHubContext(), _db.CreateRepository());
        _services.Add(svc);
        ledger = new SlotLedger((_, _) => 1, _ => { });
        svc.SetSlotLedger(ledger);
        return svc;
    }

    private static WorkItem Item(WorkItemStatus status = WorkItemStatus.Pending) => new()
    {
        FileName = "a.mkv",
        Path     = "/m/a.mkv",
        Status   = status,
        Kind     = MediaKind.Video,
    };


    /******************************************************************
     *  RecoverFailedLocalDispatch
     ******************************************************************/

    [Fact]
    public void Recovery_releases_the_reservation_and_requeues_a_pending_item()
    {
        var svc  = NewService(out var ledger);
        var item = Item();
        ledger.TryReserve("master-local", "amd", item.Id, item.FileName).Should().BeTrue();

        svc.RecoverFailedLocalDispatch(item, new InvalidOperationException("boom"));

        ledger.Contains(item.Id).Should().BeFalse();
        ledger.UsedDeviceSlots("master-local", "amd").Should().Be(0);
        svc.GetQueueWindowSnapshot().Should().ContainSingle(w => w.Id == item.Id);
    }


    [Fact]
    public void Recovery_before_any_reservation_is_a_safe_noop_release()
    {
        var svc  = NewService(out var ledger);
        var item = Item();

        svc.RecoverFailedLocalDispatch(item, new InvalidOperationException("boom"));

        ledger.Contains(item.Id).Should().BeFalse();
        svc.GetQueueWindowSnapshot().Should().ContainSingle(w => w.Id == item.Id);
    }


    [Fact]
    public void Recovery_does_not_requeue_an_item_that_went_terminal_mid_dispatch()
    {
        var svc  = NewService(out var ledger);
        var item = Item(WorkItemStatus.Cancelled);
        ledger.TryReserve("master-local", "amd", item.Id, item.FileName).Should().BeTrue();

        svc.RecoverFailedLocalDispatch(item, new InvalidOperationException("boom"));

        ledger.Contains(item.Id).Should().BeFalse();
        svc.GetQueueWindowSnapshot().Should().BeEmpty();
    }


    /******************************************************************
     *  ReapOrphanedLocalReservations
     ******************************************************************/

    [Fact]
    public void Reaper_releases_an_unbacked_local_reservation_past_the_grace_window()
    {
        var svc = NewService(out var ledger);
        ledger.TryReserve("master-local", "amd", "leaked-job", "a.mkv").Should().BeTrue();

        // Negative grace = "everything is past the window" without sleeping.
        svc.ReapOrphanedLocalReservations(TimeSpan.FromSeconds(-1)).Should().Be(1);

        ledger.Contains("leaked-job").Should().BeFalse();
        ledger.UsedDeviceSlots("master-local", "amd").Should().Be(0);
    }


    [Fact]
    public void Reaper_keeps_reservations_backed_by_an_active_job()
    {
        var svc  = NewService(out var ledger);
        var item = Item();
        ledger.TryReserve("master-local", "amd", item.Id, item.FileName).Should().BeTrue();
        svc.RegisterActiveLocalJobForTest(item, "amd");

        svc.ReapOrphanedLocalReservations(TimeSpan.FromSeconds(-1)).Should().Be(0);

        ledger.Contains(item.Id).Should().BeTrue();
    }


    [Fact]
    public void Reaper_keeps_reservations_younger_than_the_grace_window()
    {
        // Covers the reserve→register dispatch gap: a fresh reservation whose job
        // task hasn't spawned yet must never be reaped.
        var svc = NewService(out var ledger);
        ledger.TryReserve("master-local", "amd", "in-dispatch", "a.mkv").Should().BeTrue();

        svc.ReapOrphanedLocalReservations(TimeSpan.FromMinutes(2)).Should().Be(0);

        ledger.Contains("in-dispatch").Should().BeTrue();
    }


    [Fact]
    public void Reaper_never_touches_remote_reservations()
    {
        var svc = NewService(out var ledger);
        ledger.TryReserve("worker-1", "nvidia", "remote-job", "b.mkv").Should().BeTrue();

        svc.ReapOrphanedLocalReservations(TimeSpan.FromSeconds(-1)).Should().Be(0);

        ledger.Contains("remote-job").Should().BeTrue();
    }


    /******************************************************************
     *  Streams first — a local library job stopped for a stream
     ******************************************************************/

    [Fact]
    public void Only_an_encoding_video_job_may_be_stopped_for_a_stream()
    {
        var svc = NewService(out _);
        using var sleeper = new Sleeper();
        var ffmpeg = sleeper.Process;
        var encoding = Item(WorkItemStatus.Processing);
        encoding.Progress = 35;
        svc.RegisterActiveLocalJobForTest(encoding, "apple", ffmpeg);
        svc.DescribePreemptableLocalJob(encoding.Id, out var progress).Should().BeTrue();
        progress.Should().Be(35);

        var probing = Item(WorkItemStatus.Processing);
        svc.RegisterActiveLocalJobForTest(probing, "apple");
        svc.DescribePreemptableLocalJob(probing.Id, out _).Should().BeFalse("no ffmpeg yet: probing or extracting");

        var mux = Item(WorkItemStatus.Processing);
        mux.VideoEncoderName = "copy";
        svc.RegisterActiveLocalJobForTest(mux, "apple", ffmpeg);
        svc.DescribePreemptableLocalJob(mux.Id, out _).Should().BeFalse("a mux-only pass is finishing work, not an encode");

        var music = Item(WorkItemStatus.Processing);
        music.Kind = MediaKind.Music;
        svc.RegisterActiveLocalJobForTest(music, "music", ffmpeg);
        svc.DescribePreemptableLocalJob(music.Id, out _).Should().BeFalse();

        svc.DescribePreemptableLocalJob("unknown", out _).Should().BeFalse();

        ffmpeg.Kill();
        ffmpeg.WaitForExit();
        svc.DescribePreemptableLocalJob(encoding.Id, out _).Should().BeFalse("its ffmpeg exited: it is placing its output");
    }

    [Fact]
    public Task A_job_stopped_for_a_stream_is_cancelled_once_and_requeued_as_pending_not_failed() => InWorkDir(async () =>
    {
        var svc = NewService(out _);
        using var sleeper = new Sleeper();
        var item = Item(WorkItemStatus.Processing);
        item.Progress = 20;
        svc.RegisterActiveLocalJobForTest(item, "apple", sleeper.Process);
        var token = svc.ActiveLocalJobTokenForTest(item.Id);

        svc.PreemptLocalJob(item.Id).Should().BeTrue();
        svc.PreemptLocalJob(item.Id).Should().BeFalse("already stopping");
        svc.DescribePreemptableLocalJob(item.Id, out _).Should().BeFalse("never chosen twice");
        await WaitUntil(() => token.IsCancellationRequested);

        await svc.RequeuePreemptedLocalAsync(item);

        item.Status.Should().Be(WorkItemStatus.Pending);
        item.Progress.Should().Be(0);
        item.ErrorMessage.Should().BeNull();
        item.WaitReason.Should().Be(StreamPreemption.Reason);
        item.RemoteFailureCount.Should().Be(0);
        svc.GetQueueWindowSnapshot().Should().ContainSingle(w => w.Id == item.Id);
        svc.GetWorkItemLogs(item.Id).Should().Contain(l => l.Contains(StreamPreemption.Reason));
    });

    [Fact]
    public void A_job_stopped_for_a_stream_keeps_its_reason_while_the_scheduler_plans_it_again()
    {
        var svc = NewService(out _);
        var item = Item();
        item.WaitReason = StreamPreemption.Reason;

        svc.ResolveVideoPolicyForWorkItem(item, new EncoderOptions());
        item.WaitReason.Should().Be(StreamPreemption.Reason, "each dispatch attempt plans the job again; the card keeps saying why it waits");

        item.WaitReason = "Waiting for something else";
        svc.ResolveVideoPolicyForWorkItem(item, new EncoderOptions());
        item.WaitReason.Should().BeNull("any other reason is the plan's to set, as before");
    }

    [Fact]
    public Task A_job_the_user_cancelled_while_stopping_for_a_stream_stays_cancelled() => InWorkDir(async () =>
    {
        var svc = NewService(out _);
        var item = Item(WorkItemStatus.Cancelled);

        await svc.RequeuePreemptedLocalAsync(item);

        item.Status.Should().Be(WorkItemStatus.Cancelled);
        svc.GetQueueWindowSnapshot().Should().BeEmpty();
    });

    [Fact]
    public Task A_remote_job_stopped_for_a_stream_returns_to_the_queue_without_its_node_or_a_failure() => InWorkDir(async () =>
    {
        var svc = NewService(out _);
        var item = Item(WorkItemStatus.Processing);
        item.AssignedNodeId   = "worker-1";
        item.AssignedNodeName = "synthetic-worker";
        item.RemoteJobPhase   = "Encoding";
        item.Progress         = 15;

        await svc.RequeuePreemptedRemoteAsync(item);

        item.Status.Should().Be(WorkItemStatus.Pending);
        item.AssignedNodeId.Should().BeNull();
        item.RemoteJobPhase.Should().BeNull();
        item.RemoteFailureCount.Should().Be(0, "a stop for a stream is not a node failure");
        item.WaitReason.Should().Be(StreamPreemption.Reason);
        svc.GetQueueWindowSnapshot().Should().ContainSingle(w => w.Id == item.Id);
    });

    [Fact]
    public Task A_remote_job_stopped_for_a_stream_is_requeued_once_its_node_confirms_and_that_report_is_no_failure() => InWorkDir(async () =>
    {
        using var shell = new Snacks.Tests.Cluster.ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1" });
        var node = new ClusterNode { NodeId = "node-n", Hostname = "synthetic-node", IpAddress = "127.0.0.1", Port = 9, Role = "node" };
        shell.Nodes["node-n"] = node;
        // Nothing listens on port 9: the node's cleanup DELETEs fail fast and give up (the requeue also waits for them).
        shell.Set("_cleanupRetryDelays", new[] { TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20) });
        var item = Item(WorkItemStatus.Processing);
        item.AssignedNodeId = "node-n";
        item.RemoteJobPhase = "Encoding";
        item.Progress       = 20;
        var remote = (System.Collections.Concurrent.ConcurrentDictionary<string, WorkItem>)shell.Get("_remoteJobs")!;
        remote[item.Id] = item;

        shell.Service.PreemptRemoteJob(item.Id, "node-n").Should().BeTrue();
        shell.Service.PreemptRemoteJob(item.Id, "node-n").Should().BeFalse("already stopping");
        await WaitUntil(() => !remote.ContainsKey(item.Id));
        item.Status.Should().Be(WorkItemStatus.Processing, "not requeued before its node confirms the cancel");

        // The node reports its cancelled encode as failed: the confirmation, not a failure.
        await shell.Service.HandleRemoteFailureAsync(item.Id, "Encoding was cancelled.");
        await WaitUntil(() => item.Status == WorkItemStatus.Pending);
        item.RemoteFailureCount.Should().Be(0);
        node.FailedJobs.Should().Be(0);
        item.AssignedNodeId.Should().BeNull();
        item.WaitReason.Should().Be(StreamPreemption.Reason);
    });

    [Fact]
    public async Task A_cleanup_retry_for_an_earlier_dispatch_never_reaches_the_job_sent_again()
    {
        var calls = 0;
        var factory = new FailingClients(() => Interlocked.Increment(ref calls));
        using var shell = new Snacks.Tests.Cluster.ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" }, factory);
        shell.Set("_cleanupRetryDelays", new[] { TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300) });

        var stale = (Task<bool>)shell.Invoke("DeleteWorkerResourceWithRetryAsync", "http://127.0.0.1:9", "job-1", "jobs")!;
        await WaitUntil(() => Volatile.Read(ref calls) >= 1);
        shell.Invoke("BeginDispatchAttempt", "job-1");                    // the job is sent to a node again under the same id
        (await stale).Should().BeFalse();
        calls.Should().Be(1, "the retry belonged to the earlier dispatch: it never reaches the new run");

        var plain = (Task<bool>)shell.Invoke("DeleteWorkerResourceWithRetryAsync", "http://127.0.0.1:9", "job-2", "jobs")!;
        (await plain).Should().BeFalse();
        calls.Should().Be(5, "without a new dispatch the cleanup retries as before: 4 attempts after the 1 above");
    }

    /// <summary> HTTP clients whose every request fails with 500 (a node that keeps refusing a cleanup DELETE). </summary>
    private sealed class FailingClients(Action onCall) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(onCall));

        private sealed class Handler(Action onCall) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                onCall();
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
            }
        }
    }

    /// <summary> Runs <paramref name="body"/> with SNACKS_WORK_DIR in a private temp folder (the item log is written there). </summary>
    private static async Task InWorkDir(Func<Task> body)
    {
        var prior = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        var dir = Directory.CreateTempSubdirectory("snacks-streams-first-").FullName;
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", dir);
        try { await body(); }
        finally
        {
            Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", prior);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary> A long-running stand-in for a job's ffmpeg, killed on dispose. </summary>
    private sealed class Sleeper : IDisposable
    {
        public Sleeper()
        {
            var info = OperatingSystem.IsWindows()
                ? new System.Diagnostics.ProcessStartInfo("ping", "-n 60 127.0.0.1")
                : new System.Diagnostics.ProcessStartInfo("sleep", "60");
            info.UseShellExecute = false;
            info.RedirectStandardOutput = true;
            Process = System.Diagnostics.Process.Start(info)!;
        }

        public System.Diagnostics.Process Process { get; }

        public void Dispose()
        {
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); } catch { }
            Process.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        condition().Should().BeTrue();
    }


    /******************************************************************
     *  FinaliseForDispatchAsync — the scheduler call-site contract.
     ******************************************************************/

    [Fact]
    public async Task Finalise_with_a_timing_out_integration_does_not_throw()
    {
        // Pins the exact scheduler call shape: KeepOriginalLanguage on, a provider
        // whose HTTP layer times out, and CancellationToken.None. The lookup must
        // degrade to "no original language" instead of unwinding the dispatcher.
        var priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        var workDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"snacks-finalise-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", workDir);
        try
        {
            var integration = new IntegrationService(
                new ConfigFileService(new FileService()), new ThrowingFactory());
            integration.SaveConfig(new IntegrationConfig
            {
                Sonarr = new ArrIntegration { Enabled = true, BaseUrl = "http://sonarr.test:8989", ApiKey = "k" },
            });

            using var svc = new TranscodingService(
                new FileService(), new FfprobeService(), new NullHubContext(), _db.CreateRepository(),
                integrationService: integration);

            var item = new WorkItem
            {
                FileName = "Some Show - S01E01.mkv",
                Path     = "/tv/Some Show (2020)/Season 01/Some Show - S01E01.mkv",
                Status   = WorkItemStatus.Pending,
                Kind     = MediaKind.Video,
            };
            var options = new EncoderOptions { KeepOriginalLanguage = true, OriginalLanguageProvider = "sonarr" };

            var act = () => svc.FinaliseForDispatchAsync(item, options, CancellationToken.None);
            await act.Should().NotThrowAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", priorWorkDir);
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private sealed class ThrowingFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ThrowingHandler(), disposeHandler: false);

        private sealed class ThrowingHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new TaskCanceledException("timed out");
        }
    }


}
