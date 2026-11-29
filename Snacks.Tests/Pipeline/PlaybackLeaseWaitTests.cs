using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.Pipeline;

/// <summary>
///     The transcoder's playback-lease hook with the default no-op registry: a replace never waits and its
///     operation log is exactly what it was before the hook existed (no new line, no new file), whether the registry is
///     omitted or the <see cref="NullPlaybackLeaseRegistry"/> is passed explicitly.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlaybackLeaseWaitTests : IDisposable
{
    private readonly InMemoryDb _db = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"snacks-lease-{Guid.NewGuid():N}");
    private readonly string _libraryDir;
    private readonly string _stagingDir;
    private readonly string? _priorWorkDir;

    public PlaybackLeaseWaitTests()
    {
        _libraryDir = Path.Combine(_root, "work", "uploads", "Movies", "Lease Film (2003)");
        _stagingDir = Path.Combine(_root, "encode");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_stagingDir);
        _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", Path.Combine(_root, "work"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private (WorkItem Item, string Output) Stage(string name)
    {
        var source = Path.Combine(_libraryDir, name + ".mkv");
        File.WriteAllBytes(source, new byte[4096]);
        var output = Path.Combine(_stagingDir, name + " [snacks].mp4");
        File.WriteAllText(output, "encoded");
        return (new WorkItem { FileName = name + ".mkv", Path = source, Size = 4096, Kind = MediaKind.Video, Status = WorkItemStatus.Processing }, output);
    }

    /// <summary> The replace's log lines with this test's paths replaced by placeholders. </summary>
    private async Task<(List<string> Log, TimeSpan Elapsed, string[] Files)> ReplaceAsync(string name, IPlaybackLeaseRegistry? leases)
    {
        var hub = new RecordingHub();
        var (item, output) = Stage(name);
        using var service = new TranscodingService(new FileService(), new FfprobeService(), hub, _db.CreateRepository(), playbackLeases: leases);
        var watch = Stopwatch.StartNew();
        await service.HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true }.WithStandInOutput());
        watch.Stop();
        item.Status.Should().Be(WorkItemStatus.Completed);
        var log = hub.Lines.Select(l => l.Replace(_libraryDir, "<lib>").Replace(_stagingDir, "<stage>").Replace(name, "<name>")).ToList();
        var files = Directory.GetFiles(_libraryDir).Select(f => Path.GetFileName(f)).Where(f => f.Contains(name, StringComparison.Ordinal)).ToArray();
        return (log, watch.Elapsed, files);
    }

    [Fact]
    public async Task With_the_no_op_registry_a_replace_never_waits_and_logs_exactly_as_before()
    {
        string[] golden =
        [
            "Replacing original with transcoded version",
            "Parking original: <lib>/<name>.mkv -> <lib>/<name>.mkv.snacks.bak",
            "Moving encoded output: <stage>/<name> [snacks].mp4 -> <lib>/<name>.mp4",
            "Deleting original: <lib>/<name>.mkv.snacks.bak",
            "Final output: <lib>/<name>.mp4",
        ];

        var omitted  = await ReplaceAsync("Omitted Lease", null);
        var explicit_ = await ReplaceAsync("Explicit Lease", new NullPlaybackLeaseRegistry());

        omitted.Log.Should().Equal(golden);
        explicit_.Log.Should().Equal(golden, "the hook adds no line while nothing is leased");
        omitted.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        explicit_.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        omitted.Files.Should().Equal("Omitted Lease.mp4");
        explicit_.Files.Should().Equal("Explicit Lease.mp4");
    }

    [Fact]
    public async Task A_registry_that_reports_no_lease_is_never_asked_to_wait()
    {
        var leases = new CountingRegistry(leased: false);
        var result = await ReplaceAsync("Unleased", leases);
        leases.Checks.Should().Be(1, "the path is checked once, before the original is parked");
        leases.Waits.Should().Be(0);
        result.Log.Should().NotContain(l => l.Contains("playback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_leased_path_is_waited_for_before_the_original_is_parked_then_replaced()
    {
        var leases = new CountingRegistry(leased: true);
        var result = await ReplaceAsync("Leased", leases);
        leases.Waits.Should().Be(1);
        leases.Timeout.Should().Be(PlaybackLeaseWait.Ceiling);
        result.Log.Should().ContainInOrder("Waiting for playback of <lib>/<name>.mkv to stop before replacing it", "Playback released the original",
                                           "Parking original: <lib>/<name>.mkv -> <lib>/<name>.mkv.snacks.bak");
        result.Files.Should().Equal("Leased.mp4");
    }

    /// <summary> Collects the operation log the transcoder broadcasts. </summary>
    private sealed class RecordingHub : IHubContext<TranscodingHub>
    {
        private readonly NullHubContext _inner = new();
        private readonly Proxy _proxy = new();

        public List<string> Lines => _proxy.Lines;

        public IHubClients Clients => new RecordingClients(_inner.Clients, _proxy);

        public IGroupManager Groups => _inner.Groups;

        private sealed class Proxy : IClientProxy
        {
            public List<string> Lines { get; } = new();

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                if (method == "TranscodingLog" && args.Length >= 2 && args[1] is string line)
                    lock (Lines) Lines.Add(line);
                return Task.CompletedTask;
            }
        }

        private sealed class RecordingClients(IHubClients inner, IClientProxy all) : IHubClients
        {
            public IClientProxy All => all;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => inner.AllExcept(excludedConnectionIds);
            public IClientProxy Client(string connectionId) => inner.Client(connectionId);
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => inner.Clients(connectionIds);
            public IClientProxy Group(string groupName) => inner.Group(groupName);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => inner.Groups(groupNames);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => inner.GroupExcept(groupName, excludedConnectionIds);
            public IClientProxy User(string userId) => inner.User(userId);
            public IClientProxy Users(IReadOnlyList<string> userIds) => inner.Users(userIds);
        }
    }

    /// <summary> A registry stub: always (or never) leased; a wait returns at once as released. </summary>
    private sealed class CountingRegistry(bool leased) : IPlaybackLeaseRegistry
    {
        public int Checks { get; private set; }

        public int Waits { get; private set; }

        public TimeSpan? Timeout { get; private set; }

        public bool IsLeased(string path)
        {
            Checks++;
            return leased;
        }

        public Task<bool> WaitForReleaseAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Waits++;
            Timeout = timeout;
            return Task.FromResult(true);
        }

        public IDisposable Acquire(string path, long size, long mtime) => new NullPlaybackLeaseRegistry().Acquire(path, size, mtime);
    }
}
