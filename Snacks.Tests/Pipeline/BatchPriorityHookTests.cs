using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.Pipeline;

/// <summary>
///     The transcoder's batch-priority hook: every batch ffmpeg is handed to
///     <see cref="IBatchProcessPriority.Track"/> right after it starts and its scope is disposed after it exits. With the
///     default no-op the encode's log and output are exactly what they were without the hook; lowered by the media server
///     while playback runs, the output bytes are still identical (priority is scheduling only).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class BatchPriorityHookTests : IDisposable
{
    private readonly InMemoryDb _db = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"snacks-batchprio-{Guid.NewGuid():N}");

    public BatchPriorityHookTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary> Records what a batch encode reports and what the hook saw. </summary>
    private sealed class Spy(IBatchProcessPriority inner) : IBatchProcessPriority
    {
        public List<(int Pid, bool Alive, string? Nice)> Tracked { get; } = [];
        public int Disposed;

        public IDisposable Track(Process process)
        {
            var scope = inner.Track(process);
            Tracked.Add((process.Id, !process.HasExited, OperatingSystem.IsWindows() ? null : Nice(process.Id)));
            return new Scope(this, scope);
        }

        private sealed class Scope(Spy owner, IDisposable inner) : IDisposable
        {
            public void Dispose()
            {
                inner.Dispose();
                Interlocked.Increment(ref owner.Disposed);
            }
        }
    }

    internal static string? Nice(int pid)
    {
        var start = new ProcessStartInfo("ps") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "-o", "nice=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture) }) start.ArgumentList.Add(arg);
        using var ps = Process.Start(start)!;
        var text = ps.StandardOutput.ReadToEnd().Trim();
        ps.WaitForExit();
        return text.Length == 0 ? null : text;
    }

    private sealed class LogHub : IHubContext<TranscodingHub>, IHubClients, IClientProxy
    {
        public List<string> Lines { get; } = [];
        IHubClients IHubContext<TranscodingHub>.Clients => this;
        IGroupManager IHubContext<TranscodingHub>.Groups => new NullHubContext().Groups;
        public IClientProxy All => this;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        public IClientProxy Client(string connectionId) => this;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
        public IClientProxy Group(string groupName) => this;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;
        public IClientProxy User(string userId) => this;
        public IClientProxy Users(IReadOnlyList<string> userIds) => this;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (method == "TranscodingLog" && args.Length >= 2 && args[1] is string line)
                lock (Lines) Lines.Add(line);
            return Task.CompletedTask;
        }
    }

    private async Task<(byte[] Output, List<string> Log)> EncodeAsync(string label, IBatchProcessPriority? priority)
    {
        var hub = new LogHub();
        using var service = new TranscodingService(new FileService(), new FfprobeService(), hub, _db.CreateRepository(), batchPriority: priority);
        var output = Path.Combine(_root, label + ".mp4");
        var args = new FfmpegArgumentList()
            .Add("-hide_banner").Add("-nostdin").Add("-y")
            .Add("-re")                                       // read at its own rate: the process lives ~3 s, long enough to inspect
            .Add("-f", "lavfi").Add("-i", "testsrc2=size=320x180:rate=24:duration=3")
            .Add("-c:v", "libx264").Add("-preset", "veryfast").Add("-threads", "1")
            .Add("-map_metadata", "-1").Add("-fflags", "+bitexact").Add("-flags:v", "+bitexact")
            .Add(output);
        var item = new WorkItem { FileName = "Batch Film (2001).mkv", Path = Path.Combine(_root, "Batch Film (2001).mkv"), Kind = MediaKind.Video, Status = WorkItemStatus.Processing, Length = 3 };
        await service.RunFfmpegAsync(args, item);
        // Lines as logged, with what differs between any two runs masked: the output path, ffmpeg's object addresses, progress.
        return (await File.ReadAllBytesAsync(output),
                hub.Lines.Select(l => System.Text.RegularExpressions.Regex.Replace(l.Replace(output, "<out>"), "@ 0x[0-9a-f]+", "@ <addr>"))
                         .Where(l => !l.Contains("time=", StringComparison.Ordinal)).ToList());
    }

    [FfmpegFact]
    public async Task A_batch_encode_is_tracked_from_start_to_exit_and_neither_the_no_op_nor_a_lowered_priority_changes_its_bytes_or_log()
    {
        var plain = await EncodeAsync("plain", null);

        var noop = new Spy(NullBatchProcessPriority.Instance);
        var tracked = await EncodeAsync("noop", noop);
        noop.Tracked.Should().ContainSingle().Which.Alive.Should().BeTrue("the hook sees the process right after it started");
        noop.Disposed.Should().Be(1, "the scope ends after the process exited");
        // Relative to this test process: a child inherits its nice value (a shell's background job runs at +5).
        var own = OperatingSystem.IsWindows() ? 0 : int.Parse(Nice(Environment.ProcessId)!, System.Globalization.CultureInfo.InvariantCulture);
        if (!OperatingSystem.IsWindows()) noop.Tracked[0].Nice.Should().Be(own.ToString(System.Globalization.CultureInfo.InvariantCulture), "the no-op changes nothing");
        tracked.Output.Should().Equal(plain.Output);
        tracked.Log.Should().Equal(plain.Log, "the no-op hook adds no log line");

        // The media server lowers it while playback is active: same bytes, same log.
        // An applier that may lower (as one that can restore would): the bytes and log of a lowered encode are what matters here.
        var controller = new BatchPriorityController(OperatingSystem.IsWindows() ? new WindowsPriorityApplier() : new UnixPriorityApplier(canRestore: true));
        controller.SetActive(true);
        var lowering = new Spy(controller);
        var lowered = await EncodeAsync("lowered", lowering);
        if (!OperatingSystem.IsWindows())
            lowering.Tracked.Single().Nice.Should().Be(Math.Min(19, own + UnixPriorityApplier.NiceIncrement).ToString(System.Globalization.CultureInfo.InvariantCulture),
                                                         "batch ffmpeg runs at nice +10 while playback is active");
        lowered.Output.Should().Equal(plain.Output, "priority changes scheduling, never the bytes");
        lowered.Log.Should().Equal(plain.Log);
        controller.Lowered.Should().BeEmpty("the process exited and was untracked");
    }
}
