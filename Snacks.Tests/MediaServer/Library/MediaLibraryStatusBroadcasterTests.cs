using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     The Libraries page's live feed: status transitions and committed catalog changes become
///     <c>MediaServerLibraryStatus</c> SignalR messages, coalesced per library (a burst of per-batch
///     progress becomes one or two pushes) and carrying the in-memory status with lower-case names.
/// </summary>
public sealed class MediaLibraryStatusBroadcasterTests
{
    [Fact]
    public async Task Bursts_are_coalesced_per_library_and_carry_the_live_status()
    {
        var status   = new LibraryStatusService();
        var notifier = new LibraryChangeNotifier();
        var hub      = new RecordingHubContext();
        var broadcaster = new MediaLibraryStatusBroadcaster(status, notifier, hub);
        await broadcaster.StartAsync(CancellationToken.None);
        try
        {
            var now = DateTime.UtcNow;
            status.ScanStarted(1, now, "/media/movies/Alpha (2001)");
            for (var i = 1; i <= 50; i++)
                status.ScanProgress(1, new LibraryScanCounts { FilesSeen = i });
            notifier.Publish(new Dictionary<int, long> { [2] = 7 }, [11, 12]);

            await Eventually(() => hub.Sent.Count >= 2);
            await Task.Delay(MediaLibraryStatusBroadcaster.Throttle * 3);

            hub.Sent.Should().OnlyContain(s => s.Method == MediaLibraryStatusBroadcaster.EventName);
            hub.Sent.Count(s => Library(s) == 1).Should().BeInRange(1, 2, "51 transitions within the throttle window collapse");
            hub.Sent.Count(s => Library(s) == 2).Should().Be(1);

            var last = JsonSerializer.SerializeToElement(hub.Sent.Last(s => Library(s) == 1).Payload);
            last.GetProperty("state").GetString().Should().Be("scanning");
            last.GetProperty("folder").GetString().Should().Be("/media/movies/Alpha (2001)");
            last.GetProperty("counts").GetProperty("FilesSeen").GetInt32().Should().Be(50);
            last.GetProperty("startedAt").GetDateTime().Kind.Should().Be(DateTimeKind.Utc);
        }
        finally
        {
            await broadcaster.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Nothing_is_sent_after_stop()
    {
        var status = new LibraryStatusService();
        var hub    = new RecordingHubContext();
        var broadcaster = new MediaLibraryStatusBroadcaster(status, new LibraryChangeNotifier(), hub);
        await broadcaster.StartAsync(CancellationToken.None);
        await broadcaster.StopAsync(CancellationToken.None);

        status.ScanStarted(3, DateTime.UtcNow);
        await Task.Delay(MediaLibraryStatusBroadcaster.Throttle * 2);

        hub.Sent.Should().BeEmpty();
    }

    private static int Library(SentMessage message)
        => JsonSerializer.SerializeToElement(message.Payload).GetProperty("libraryId").GetInt32();

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        condition().Should().BeTrue();
    }

    private sealed record SentMessage(string Method, object? Payload);

    private sealed class RecordingHubContext : IHubContext<TranscodingHub>, IHubClients, IClientProxy
    {
        public ConcurrentQueue<SentMessage> Sent { get; } = new();

        IHubClients IHubContext<TranscodingHub>.Clients => this;

        IGroupManager IHubContext<TranscodingHub>.Groups => throw new NotSupportedException();

        public IClientProxy All => this;

        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;

        public IClientProxy Client(string connectionId) => this;

        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;

        public IClientProxy Group(string groupName) => this;

        public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;

        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;

        public IClientProxy User(string userId) => this;

        public IClientProxy Users(IReadOnlyList<string> userIds) => this;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(new SentMessage(method, args.FirstOrDefault()));
            return Task.CompletedTask;
        }
    }
}
