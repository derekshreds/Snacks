using System.Diagnostics;
using FluentAssertions;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Events;
using Xunit;

namespace Snacks.Tests.MediaServer.Events;

/// <summary>
///     The per-stream writer of <c>GET /api/media/v1/events</c> without HTTP: ping cadence on an injected clock, credential
///     re-checks, back-pressure (posting never blocks; an overflowing mailbox collapses into <c>items.changed {all:true}</c>),
///     terminal frames and the write timeout. Data is synthetic.
/// </summary>
public sealed class PlayerEventConnectionTests
{
    private static readonly TimeSpan Ping = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static PlayerEventConnection Connection(int capacity = 8, int userId = 7)
        => new(1, new PlayerPrincipal
        {
            AuthClass = PlayerAuthClass.Access, UserId = userId, DeviceId = 3, AccessTokenId = 11, Policy = PlayerViewerPolicy.Unrestricted,
        }, PlayerTokenFormat.NewAccessToken(), capacity, DateTime.UtcNow);

    private static string Event(int n) => PlayerEventFrames.Event(PlayerEventNames.ItemsChanged, $"{{\"ids\":[{n}]}}");

    /// <summary> A recheck delegate that counts its calls and answers <see cref="Verdict"/>. </summary>
    private sealed class Recheck
    {
        public int Calls;
        public string? Verdict;

        public Task<string?> Invoke(PlayerEventConnection connection, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Verdict);
        }
    }

    [Fact]
    public async Task Pings_follow_the_injected_clock_and_each_ping_rechecks_the_credential()
    {
        var clock      = new ManualTimeProvider();
        var body       = new CaptureStream();
        var recheck    = new Recheck();
        var connection = Connection();
        using var cts  = new CancellationTokenSource();
        var run = connection.RunAsync(body, Ping, clock, recheck.Invoke, TimeSpan.FromSeconds(30), cts.Token);

        (await body.WaitForAsync(t => t.StartsWith(PlayerEventFrames.Open), Wait)).Should().BeTrue("the stream opens with :ok at once");
        clock.ActiveTimers.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(24.9));
        await Task.Delay(100);
        body.Frames.Count(f => f.IsPing).Should().Be(0, "no ping before 25 s");
        recheck.Calls.Should().Be(0);

        clock.Advance(TimeSpan.FromSeconds(0.1));
        (await body.WaitForAsync(t => SseParser.ParseAll(t).Count(f => f.IsPing) == 1, Wait)).Should().BeTrue("a ping at 25 s");
        recheck.Calls.Should().Be(1, "the credential is re-validated with every ping");

        for (var i = 2; i <= 4; i++)
        {
            clock.Advance(Ping);
            var expected = i;
            (await body.WaitForAsync(t => SseParser.ParseAll(t).Count(f => f.IsPing) == expected, Wait)).Should().BeTrue($"ping {i} at {i * 25} s");
        }
        recheck.Calls.Should().Be(4);

        cts.Cancel();
        (await run).Should().Be(PlayerEventEnd.Aborted);
        clock.ActiveTimers.Should().Be(0, "the ping timer is disposed with the stream");
        connection.IsClosed.Should().BeTrue();
    }

    [Fact]
    public async Task A_credential_change_rechecks_at_once_and_a_failed_check_writes_auth_revoked_before_anything_pending()
    {
        var clock      = new ManualTimeProvider();
        var body       = new CaptureStream();
        var recheck    = new Recheck();
        var connection = Connection();
        var run = connection.RunAsync(body, Ping, clock, recheck.Invoke, TimeSpan.FromSeconds(30), CancellationToken.None);
        (await body.WaitForAsync(t => t.Length > 0, Wait)).Should().BeTrue();

        connection.RequestRecheck();
        (await body.WaitForAsync(_ => recheck.Calls == 1, Wait)).Should().BeTrue("a requested re-check runs without waiting for a ping");
        connection.IsClosed.Should().BeFalse("a valid credential keeps the stream open");

        // A frame rendered for the old policy is pending when the credential turns out to be gone: it is never written.
        body.Block();
        connection.Post(Event(1));
        await Task.Delay(100);
        recheck.Verdict = PlayerEventFrames.Event(PlayerEventNames.AuthRevoked, "{\"reason\":\"device\"}");
        connection.Post(Event(2));
        connection.RequestRecheck();
        body.Release();

        (await run.WaitAsync(Wait)).Should().Be(PlayerEventEnd.Revoked);
        var events = body.Frames.Where(f => f.Event != null).ToList();
        events.Last().Event.Should().Be(PlayerEventNames.AuthRevoked);
        events.Last().Json!["reason"]!.GetValue<string>().Should().Be("device");
        events.Should().NotContain(f => f.Data == "{\"ids\":[2]}", "nothing pending is written once the credential failed");
        connection.Post(Event(3)).Should().BeFalse("a closed stream accepts nothing");
        clock.ActiveTimers.Should().Be(0);
    }

    [Fact]
    public async Task A_silent_close_verdict_ends_the_stream_without_any_frame_and_drops_what_is_pending()
    {
        var clock      = new ManualTimeProvider();
        var body       = new CaptureStream();
        var recheck    = new Recheck();
        var connection = Connection();
        var run = connection.RunAsync(body, Ping, clock, recheck.Invoke, TimeSpan.FromSeconds(30), CancellationToken.None);
        (await body.WaitForAsync(t => t.Length > 0, Wait)).Should().BeTrue();

        // Frame 1 is being written (blocked) while frame 2 waits; then the ping's re-check says "close silently".
        body.Block();
        connection.Post(Event(1));
        await Task.Delay(100);
        connection.Post(Event(2));
        recheck.Verdict = PlayerEventFrames.SilentClose;
        clock.Advance(Ping);
        body.Release();

        (await run.WaitAsync(Wait)).Should().Be(PlayerEventEnd.Closed, "an expiring or replaced token is not a revocation");
        body.Text.Should().Be(PlayerEventFrames.Open + Event(1), "no auth.revoked, no ping, and nothing pending is written after the verdict");
        connection.IsClosed.Should().BeTrue();
        clock.ActiveTimers.Should().Be(0);
    }

    [Fact]
    public async Task Posting_never_blocks_and_an_overflowing_mailbox_collapses_into_one_items_changed_all()
    {
        var connection = Connection(capacity: 4);

        // A writer stuck on a client that stopped reading: posting stays instant.
        var body = new CaptureStream();
        var run  = connection.RunAsync(body, Ping, new ManualTimeProvider(), new Recheck().Invoke, TimeSpan.FromMinutes(5), CancellationToken.None);
        (await body.WaitForAsync(t => t.Length > 0, Wait)).Should().BeTrue();
        body.Block();
        connection.Post(Event(0));
        (await body.WaitForAsync(_ => connection.Pending == 0, Wait)).Should().BeTrue("the writer took the frame and is now blocked writing it");

        var watch = Stopwatch.StartNew();
        for (var i = 1; i <= 100_000; i++) connection.Post(Event(i)).Should().BeTrue();
        watch.Stop();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "publishers never wait for a slow client");
        connection.Pending.Should().Be(0, "the full mailbox was dropped …");
        connection.IsCoalesced.Should().BeTrue("… and replaced by one items.changed {all:true}");

        body.Release();
        (await body.WaitForAsync(t => t.Contains("\"all\":true"), Wait)).Should().BeTrue();
        var events = body.Frames.Where(f => f.Event != null).ToList();
        events.Select(e => e.Data).Should().Equal("{\"ids\":[0]}", "{\"all\":true}");
        connection.IsCoalesced.Should().BeFalse();

        // Below capacity nothing is coalesced and order is kept.
        for (var i = 1; i <= 3; i++) connection.Post(Event(1000 + i));
        (await body.WaitForAsync(t => t.Contains("1003"), Wait)).Should().BeTrue();
        body.Frames.Where(f => f.Event != null).Skip(2).Select(e => e.Data).Should().Equal("{\"ids\":[1001]}", "{\"ids\":[1002]}", "{\"ids\":[1003]}");

        connection.Close(null);
        (await run.WaitAsync(Wait)).Should().Be(PlayerEventEnd.Closed);
    }

    [Fact]
    public async Task Close_discards_pending_frames_writes_the_final_frame_and_ends()
    {
        var connection = Connection(capacity: 16);
        for (var i = 0; i < 5; i++) connection.Post(Event(i));
        connection.Close(PlayerEventFrames.ServerDisabled);
        connection.Close(PlayerEventFrames.Event(PlayerEventNames.AuthRevoked, "{}"));   // the first close wins
        connection.IsClosed.Should().BeTrue();

        var body = new CaptureStream();
        var end  = await connection.RunAsync(body, Ping, new ManualTimeProvider(), new Recheck().Invoke, TimeSpan.FromSeconds(30), CancellationToken.None)
                                   .WaitAsync(Wait);
        end.Should().Be(PlayerEventEnd.Closed);
        body.Frames.Select(f => f.ToString()).Should().Equal(":ok", "server.disabled {}");

        // A silent close writes nothing but the opening comment.
        var silent = Connection();
        silent.Close(null);
        var quiet = new CaptureStream();
        (await silent.RunAsync(quiet, Ping, new ManualTimeProvider(), new Recheck().Invoke, TimeSpan.FromSeconds(30), CancellationToken.None))
            .Should().Be(PlayerEventEnd.Closed);
        quiet.Text.Should().Be(PlayerEventFrames.Open);
    }

    [Fact]
    public async Task A_write_that_never_completes_ends_the_stream_after_the_write_timeout()
    {
        var connection = Connection();
        var body       = new CaptureStream();
        body.Block();
        var watch = Stopwatch.StartNew();
        var end   = await connection.RunAsync(body, Ping, new ManualTimeProvider(), new Recheck().Invoke, TimeSpan.FromMilliseconds(300), CancellationToken.None)
                                    .WaitAsync(Wait);
        end.Should().Be(PlayerEventEnd.WriteFailed);
        watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        connection.Post(Event(1)).Should().BeFalse();
    }

    [Fact]
    public void Frames_are_single_line_json_events()
    {
        PlayerEventFrames.Event("library.changed", "{\"libraryId\":1,\"revision\":2}")
            .Should().Be("event: library.changed\ndata: {\"libraryId\":1,\"revision\":2}\n\n");
        PlayerEventFrames.Ping.Should().Be(":ping\n\n");
        PlayerEventFrames.ItemsChangedAll.Should().Be("event: items.changed\ndata: {\"all\":true}\n\n");
        PlayerEventFrames.ServerDisabled.Should().Be("event: server.disabled\ndata: {}\n\n");
        var parsed = SseParser.ParseAll(PlayerEventFrames.Open + PlayerEventFrames.ItemsChangedAll + PlayerEventFrames.Ping);
        parsed.Select(f => f.ToString()).Should().Equal(":ok", "items.changed {\"all\":true}", ":ping");
    }
}
