using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     What the session layer logs, over the real player API: a report whose body stalls is answered 408 and logged below Warning;
///     removing a profile whose sessions play logs no error and ends them; history writes begun while a removal is open wait for its
///     commit, then skip and clear. These tests read the process-wide Serilog sink, so the class runs in the
///     <see cref="GlobalLogSinkCollection"/>. Synthetic names only.
/// </summary>
[Collection(GlobalLogSinkCollection.Name)]
public sealed class PlaybackSessionLoggingTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static string Base(string sessionId) => "/api/media/v1/playback/sessions/" + sessionId + "/";

    private async Task<(SessionHarness H, int Movie)> StartMovieAsync()
    {
        var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        return (h, movie);
    }

    private static async Task<string> SessionAsync(SessionHarness h, BrowseHarness.Profile profile, int movie)
        => (await h.CreateAsync(profile, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron }))["sessionId"]!.GetValue<string>();

    private static Task<HttpResponseMessage> ProgressAsync(SessionHarness h, BrowseHarness.Profile profile, string sessionId, double position, string state = "playing")
        => h.SendAsync(profile, HttpMethod.Post, Base(sessionId) + "progress", new { positionSeconds = position, state });

    private static async Task<double?> StoredAsync(SessionHarness h, int userId, int movie)
    {
        await using var db = h.Browse.Db();
        return (await db.UserItemStates.AsNoTracking().SingleOrDefaultAsync(s => s.PlayerUserId == userId && s.CatalogItemId == movie))?.PositionSeconds;
    }

    private static async Task<int?> VersionAsync(SessionHarness h, int userId)
    {
        await using var db = h.Browse.Db();
        return await db.PlayerUsers.AsNoTracking().Where(u => u.Id == userId).Select(u => (int?)u.Version).SingleOrDefaultAsync();
    }

    private static PlaybackSession Live(SessionHarness h, BrowseHarness.Profile profile, string session) => h.Sessions.Find(session, profile.UserId).Live!;

    /// <summary> A JSON body whose first bytes go at once and whose rest waits for <paramref name="release"/> (a slow uplink). </summary>
    private sealed class HeldBody(string head, string tail, Task release) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(head));
            await stream.FlushAsync();
            await release;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(tail));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Encoding.UTF8.GetByteCount(head) + Encoding.UTF8.GetByteCount(tail);
            return true;
        }
    }

    /// <summary>
    ///     A progress report sent and stamped by the server (its request began: <see cref="ProgressStartAttribute"/>) whose body is held after
    ///     its first bytes until <see cref="ReleaseAsync"/>.
    /// </summary>
    private sealed class LateReport : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private HttpClient _client = null!;
        private Task<HttpResponseMessage> _response = null!;

        public static async Task<LateReport> SendAsync(SessionHarness h, BrowseHarness.Profile profile, string session, double position, string state)
        {
            var late = new LateReport();
            var service = h.Services.GetRequiredService<PlaybackSessionService>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.ProgressStarted = () =>
            {
                service.ProgressStarted = null;
                started.TrySetResult();
            };
            late._client = new HttpClient { BaseAddress = h.Browse.Accounts.Host.Client.BaseAddress, Timeout = TimeSpan.FromSeconds(60) };
            var request = new HttpRequestMessage(HttpMethod.Post, Base(session) + "progress")
            {
                Content = new HeldBody(FormattableString.Invariant($"{{\"positionSeconds\":{position},"), $"\"state\":\"{state}\"}}", late._release.Task),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
            late._response = late._client.SendAsync(request);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));     // a state wait: the server stamped the request, its body is not whole
            return late;
        }

        /// <summary> Sends the rest of the body; the answer. </summary>
        public async Task<HttpResponseMessage> ReleaseAsync()
        {
            _release.TrySetResult();
            var response = await _response;
            await response.Content.LoadIntoBufferAsync();
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            try { (await _response).Dispose(); }
            catch (Exception) { /* the answer was the test's */ }
            _client.Dispose();
        }
    }

    /******************************************************************
     *  Removing a profile whose sessions play logs no Error
     ******************************************************************/

    /// <summary> A new HOUSEHOLD profile signed in on a device of its own, named <paramref name="device"/>. </summary>
    private static async Task<BrowseHarness.Profile> HouseholdProfileAsync(SessionHarness h, string username, string device)
    {
        var id = (await h.Browse.Accounts.CreatePlayerAsync(username, new JsonObject { ["isHouseholdProfile"] = true }))["id"]!.GetValue<int>();
        var login = await h.Browse.Accounts.LoginAsync(username, deviceName: device);
        var token = login.AccessToken ?? await h.Browse.Accounts.TokenAsync(login.RefreshToken, id);
        return new BrowseHarness.Profile(id, token, login.RefreshToken);
    }

    /******************************************************************
     *  A body stalled past Kestrel's grace is a 408, not a 500 + Error
     ******************************************************************/

    [FfmpegFact]
    public async Task A_report_whose_body_stalls_past_kestrels_grace_is_answered_408_in_the_envelope_and_logged_below_warning()
    {
        // The harness is a real Kestrel host (loopback), so its minimum request-body data rate (240 B/s after a 5 s grace) is enforced, as in
        // production: a report whose body stops after its first bytes is rejected while model binding reads it (BadHttpRequestException,
        // 408) — never a 500 server_error with "unhandled error" logged at Error. Sent over a raw socket so the client keeps the
        // body open for as long as the server lets it.
        var capture = new CapturingLoggerProvider();
        using var serilog = CapturingSerilogSink.Install(out var sink);
        var h = await SessionHarness.StartAsync(services: collection => collection.AddSingleton<ILoggerProvider>(capture));
        await using var _ = h;
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var adult = h.Browse.Adult;
        var session = await SessionAsync(h, adult, movie);
        var melFrom = capture.Entries.Count;
        var serilogFrom = sink.Events.Count;

        var server = h.Browse.Accounts.Host.Client.BaseAddress!;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(server.Host, server.Port);
        var stream = tcp.GetStream();
        const string head = "{\"positionSeconds\":12,";            // 22 of the 64 bytes announced; the rest never comes
        var request = $"POST {Base(session)}progress HTTP/1.1\r\nHost: {server.Authority}\r\nAuthorization: Bearer {adult.AccessToken}\r\n"
                      + $"Content-Type: application/json\r\nContent-Length: 64\r\n\r\n{head}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        await stream.FlushAsync();
        var started = DateTime.UtcNow;

        // Read the answer until the server closes the connection (a rejected body ends the connection), bounded at 30 s.
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var received = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, bound.Token)) > 0) received.Write(buffer, 0, read);
        var text = Encoding.UTF8.GetString(received.ToArray());

        text.Should().StartWith("HTTP/1.1 408", "a body that stopped arriving is the client's fault: 408, not 500 ({0:0.0} s after the head)",
                                (DateTime.UtcNow - started).TotalSeconds);
        var json = text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)];
        var envelope = JsonNode.Parse(json)!;
        envelope["error"]!.GetValue<string>().Should().Be("bad_request", "the documented envelope, as the 413 of a body too large");
        envelope["message"]!.GetValue<string>().Should().NotBeNullOrEmpty();

        capture.Entries.Skip(melFrom).Where(e => e.Level >= LogLevel.Warning && e.Level != LogLevel.None)
            .Select(e => $"{e.Category} {e.Level}: {e.Text}").Should().BeEmpty("no logger — Kestrel's and ASP.NET Core's categories included — warns about a slow client");
        sink.Events.Skip(serilogFrom).Where(e => e.Level >= LogEventLevel.Warning).Select(CapturingSerilogSink.Show).Should().BeEmpty("nor does Serilog (an offending event is printed: level, SourceContext, text)");
        sink.Events.Skip(serilogFrom).Should().Contain(e => e.Level < LogEventLevel.Warning && e.Text.Contains("rejected while its body was read", StringComparison.Ordinal),
            "the rejection is still logged, below Warning");
    }

    [FfmpegFact]
    public async Task Removing_a_profile_whose_sessions_play_logs_no_error_ends_them_and_keeps_the_other_profiles_history_row()
    {
        // The removal deletes the profile, its history and its devices, commits, and then ends the sessions it concerns: the profile's own,
        // and another profile's on one of its (household) devices. A history row written against the deleted profile or device would be a
        // foreign-key failure — EF Core's two Errors ("Failed executing DbCommand", "An exception occurred … saving changes"), then the
        // module's Warning. So: no row for the removed profile (its history went with it), the other profile's row with the
        // device cleared (as the removal clears that profile's earlier rows), and nothing at Error from any logger — Serilog's or
        // Microsoft.Extensions.Logging's (EF Core's own categories).
        var capture = new CapturingLoggerProvider();
        using var serilog = CapturingSerilogSink.Install(out var sink);
        var h = await SessionHarness.StartAsync(services: collection => collection.AddSingleton<ILoggerProvider>(capture));
        await using var _ = h;
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var removed = await HouseholdProfileAsync(h, "removal-removed", "Removed's device");
        var other = await HouseholdProfileAsync(h, "removal-other", "Other's device");
        // A second device the removed profile signed in on; O is minted there (a profile switch on that device retires the removed profile's
        // tokens on IT only, so the removed profile's own session plays on its first device).
        var second = await h.Browse.Accounts.LoginAsync("removal-removed", deviceName: "Removed's second device");
        var guest = new BrowseHarness.Profile(other.UserId, await h.Browse.Accounts.TokenAsync(second.RefreshToken, other.UserId), second.RefreshToken);

        var own = await SessionAsync(h, removed, movie);
        var onDevice = await SessionAsync(h, guest, movie);
        (await ProgressAsync(h, removed, own, 12)).StatusCode.Should().Be(HttpStatusCode.OK);     // played: its end writes history
        (await ProgressAsync(h, guest, onDevice, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Clock.Advance(TimeSpan.FromSeconds(4));

        var finished = new ConcurrentDictionary<string, EndedPlaybackSession>();
        void OnFinished(EndedPlaybackSession ended) => finished[ended.SessionId ?? ""] = ended;
        h.Sessions.Finished += OnFinished;
        try
        {
            var melFrom = capture.Entries.Count;
            var serilogFrom = sink.Events.Count;
            (await h.Browse.Accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{removed.UserId}?confirm=removal-removed")).EnsureSuccessStatusCode();
            await EngineTestSupport.WaitUntilAsync(() => finished.ContainsKey(own) && finished.ContainsKey(onDevice),
                "both sessions ended and finished (processes, leases, then the history row)", TimeSpan.FromSeconds(20));

            finished[own].Reason.Should().Be(PlaybackEndReason.Revoked, "a removal is a revocation (PlayerRevocations.UserDeleted)");
            finished[onDevice].Reason.Should().Be(PlaybackEndReason.Revoked, "its device was deleted with the profile");
            (await VersionAsync(h, removed.UserId)).Should().BeNull("the removal is done");

            var melErrors = capture.Entries.Skip(melFrom).Where(e => e.Level >= LogLevel.Error && e.Level != LogLevel.None)
                .Select(e => $"{e.Category} {e.Level}: {e.Text}").ToList();
            melErrors.Should().BeEmpty("no logger — EF Core's Microsoft.EntityFrameworkCore.* categories included — reports an Error for a removal");
            sink.Events.Skip(serilogFrom).Where(e => e.Level >= LogEventLevel.Error).Select(CapturingSerilogSink.Show).Should().BeEmpty("nor does Serilog (an offending event is printed: level, SourceContext, text)");
            capture.Entries.Skip(melFrom).Where(e => e.Text.Contains("Could not write the playback history", StringComparison.Ordinal))
                .Should().BeEmpty("no history write failed");
        }
        finally
        {
            h.Sessions.Finished -= OnFinished;
        }

        await using var db = h.Browse.Db();
        (await db.PlaybackHistory.AsNoTracking().CountAsync(row => row.PlayerUserId == removed.UserId)).Should().Be(0, "the removed profile's history went with it");
        var rows = await db.PlaybackHistory.AsNoTracking().Where(row => row.PlayerUserId == other.UserId && row.CatalogItemId == movie).ToListAsync();
        rows.Should().ContainSingle("the other profile's session on the removed device keeps its history row")
            .Which.DeviceId.Should().BeNull("its device was removed: the row keeps the history with the device cleared");
    }

    /******************************************************************
     *  A history write begun while a removal is open WAITS for its commit
     ******************************************************************/

    [FfmpegFact]
    public async Task History_writes_begun_while_a_removal_is_open_begin_immediate_wait_for_its_commit_then_skip_and_clear()
    {
        // The removal (PlayerAdminService.DeleteAsync, one transaction) is HELD at its commit by an EF interceptor — its deletes done, the
        // database's write lock held. Two sessions end meanwhile, so two history writes begin while it is open: the removed profile's own (on
        // its own device: the profile AND the device removed) and another profile's on the removed profile's second device. SQLite's statement
        // trace on their connections shows each issue its BEGIN while the removal is open (before that BEGIN waits for any lock), and EF's
        // TransactionStarted shows that none BEGAN before the removal committed: each waited. Then the first finds its profile gone and writes
        // no row (SKIPPED), the second keeps its row with the device cleared (CLEARED). A DEFERRED begin would start at once (no wait), read the
        // profile as still there, and fail its insert on the stale snapshot. No product seam: the interceptors ride on the host's DbContext.
        var capture = new CapturingLoggerProvider();
        var probe = new RemovalHoldProbe();
        using var serilog = CapturingSerilogSink.Install(out var sink);
        var h = await SessionHarness.StartAsync(services: collection =>
        {
            collection.AddSingleton<ILoggerProvider>(capture);
            collection.ConfigureDbContext<MediaServerDbContext>(options => options.AddInterceptors(probe, probe.Commands, probe.Connections));
        });
        await using var _ = h;
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var removed = await HouseholdProfileAsync(h, "removal-held", "Held's device");
        var other = await HouseholdProfileAsync(h, "removal-kept", "Kept's device");
        var second = await h.Browse.Accounts.LoginAsync("removal-held", deviceName: "Held's second device");
        var guest = new BrowseHarness.Profile(other.UserId, await h.Browse.Accounts.TokenAsync(second.RefreshToken, other.UserId), second.RefreshToken);
        var own = await SessionAsync(h, removed, movie);
        var onDevice = await SessionAsync(h, guest, movie);
        (await ProgressAsync(h, removed, own, 12)).StatusCode.Should().Be(HttpStatusCode.OK);     // played: its end writes history
        (await ProgressAsync(h, guest, onDevice, 12)).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        var ownSession = h.Sessions.Get(own);
        var onDeviceSession = h.Sessions.Get(onDevice);
        ownSession.Should().NotBeNull();
        onDeviceSession.Should().NotBeNull();
        var melFrom = capture.Entries.Count;
        var serilogFrom = sink.Events.Count;

        probe.Arm(expectedBegins: 2);
        var removal = h.Browse.Accounts.AdminAsync(HttpMethod.Delete, $"/api/media-server/players/{removed.UserId}?confirm=removal-held");
        await probe.Held.WaitAsync(TimeSpan.FromSeconds(30));
        // Each end on its own pool thread: an end runs synchronously up to its first real wait — here the BEGIN that blocks (T33B).
        var ends = Task.WhenAll(Task.Run(() => h.Sessions.EndAsync(ownSession!, PlaybackEndReason.Expired)),
                                Task.Run(() => h.Sessions.EndAsync(onDeviceSession!, PlaybackEndReason.Expired)));
        var first = await Task.WhenAny(probe.BeginsIssued, probe.BeganWhileHeld).WaitAsync(TimeSpan.FromSeconds(30));
        var beganWhileHeld = probe.BeganWhileHeldCount;                    // read BEFORE the release
        probe.Release();
        var removalStatus = (int)(await removal.WaitAsync(TimeSpan.FromSeconds(30))).StatusCode;
        removalStatus.Should().BeInRange(200, 299, "the removal commits once released; first: {0}; probe: {1}; warnings: {2} || {3}",
            first == probe.BeginsIssued ? "the BEGINs were issued" : "a transaction began", probe.Describe(),
            string.Join(" | ", capture.Entries.Skip(melFrom).Where(e => e.Level >= LogLevel.Warning && e.Level != LogLevel.None).Take(8)
                                      .Select(e => $"{e.Category} {e.Level}: {(e.Text.Length > 300 ? e.Text[..300] : e.Text)}")),
            string.Join(" | ", sink.Events.Skip(serilogFrom).Where(e => e.Level >= LogEventLevel.Warning).Take(8).Select(CapturingSerilogSink.Show)));
        await ends.WaitAsync(TimeSpan.FromSeconds(30));

        first.Should().BeSameAs(probe.BeginsIssued, "both history writes issued their BEGIN while the removal was open, before either began; probe: {0}", probe.Describe());
        beganWhileHeld.Should().Be(0, "no history transaction began while the removal's was open — each waited for its commit; probe: {0}", probe.Describe());
        probe.BeginTexts.Should().HaveCount(2, "probe: {0}", probe.Describe())
            .And.OnlyContain(text => text.StartsWith("BEGIN IMMEDIATE", StringComparison.OrdinalIgnoreCase),
                             "EF Core's transaction is opened by Microsoft.Data.Sqlite as BEGIN IMMEDIATE (the claim of #33's fix)");

        capture.Entries.Skip(melFrom).Where(e => e.Level >= LogLevel.Error && e.Level != LogLevel.None)
            .Select(e => $"{e.Category} {e.Level}: {e.Text}").Should().BeEmpty("no logger reports an Error");
        sink.Events.Skip(serilogFrom).Where(e => e.Level >= LogEventLevel.Error).Select(CapturingSerilogSink.Show)
            .Should().BeEmpty("nor does Serilog (an offending event is printed: level, SourceContext, text)");
        capture.Entries.Skip(melFrom).Where(e => e.Text.Contains("Could not write the playback history", StringComparison.Ordinal))
            .Select(e => $"{e.Category} {e.Level}: {e.Text}").Should().BeEmpty("no history write failed");

        await using var db = h.Browse.Db();
        (await db.PlaybackHistory.AsNoTracking().CountAsync(row => row.PlayerUserId == removed.UserId))
            .Should().Be(0, "SKIPPED: the profile AND its device were removed — no row (the removal deleted its history)");
        var rows = await db.PlaybackHistory.AsNoTracking().Where(row => row.PlayerUserId == other.UserId && row.CatalogItemId == movie).ToListAsync();
        rows.Should().ContainSingle("CLEARED: the other profile's session on the removed device keeps its history row")
            .Which.DeviceId.Should().BeNull("written with DeviceId null: its device was removed");
    }
}

/// <summary>
///     EF interceptors that HOLD the removal — the transaction whose commands delete from "PlayerUsers" — at its commit (its deletes done,
///     the database's write lock held) until the test releases it, and
///     watch, while it is held, every connection that opens: SQLite's statement trace on it reports each BEGIN it issues (traced when the
///     statement starts, before it waits for any lock), and EF's TransactionStarted / TransactionUsed report a transaction that BEGAN while
///     the removal was open. Test-only: no product seam.
/// </summary>
internal sealed class RemovalHoldProbe : DbTransactionInterceptor
{
    private readonly object _sync = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _begins = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _began = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _beginTexts = [];
    private readonly HashSet<object> _beginners = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _log = [];
    private readonly SQLitePCL.strdelegate_trace _trace;
    private System.Data.Common.DbTransaction? _removal;
    private volatile bool _armed;
    private volatile bool _holding;
    private int _beganWhileHeld;
    private int _expectedBegins = 1;

    public RemovalHoldProbe()
    {
        Commands = new CommandWatch(this);
        Connections = new ConnectionWatch(this);
        _trace = OnTrace;
    }

    /// <summary> Marks the removal's transaction (its <c>DELETE FROM "PlayerUsers"</c>). </summary>
    public DbCommandInterceptor Commands { get; }

    /// <summary> Traces the statements of every connection opened while the removal is held. </summary>
    public DbConnectionInterceptor Connections { get; }

    /// <summary> The removal is held at its commit. </summary>
    public Task Held => _held.Task;

    /// <summary> The expected number of BEGINs were issued while the removal is held. </summary>
    public Task BeginsIssued => _begins.Task;

    /// <summary> A transaction BEGAN (EF's Started or Used) while the removal is held. </summary>
    public Task BeganWhileHeld => _began.Task;

    public int BeganWhileHeldCount => Volatile.Read(ref _beganWhileHeld);

    public IReadOnlyList<string> BeginTexts
    {
        get { lock (_sync) return [.. _beginTexts]; }
    }

    public void Arm(int expectedBegins)
    {
        _expectedBegins = expectedBegins;
        _armed = true;
    }

    public void Release()
    {
        _holding = false;
        Note("released");
        _release.TrySetResult();
    }

    public string Describe()
    {
        lock (_sync) return string.Join(" | ", _log);
    }

    private void Note(string what)
    {
        lock (_sync) _log.Add(what);
    }

    private void OnTrace(object user, string statement)
    {
        var text = statement.Trim();
        if (!_holding || !text.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)) return;
        lock (_sync)
        {
            _beginTexts.Add(text);
            _log.Add("issued while held: " + text);
            if (user is { } connection) _beginners.Add(connection);
            if (_beginners.Count < _expectedBegins) return;
            _begins.TrySetResult();
            _holding = false;                                                 // release at once, from here: the hold lasts milliseconds
            _log.Add("released by the probe: " + _beginners.Count + " connections issued their BEGIN");
            _release.TrySetResult();
        }
    }

    private void Began(string how)
    {
        if (!_holding) return;
        Interlocked.Increment(ref _beganWhileHeld);
        Note("a transaction BEGAN while the removal was held (" + how + ")");
        _began.TrySetResult();
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction, TransactionEventData eventData,
                                                                                  InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (_armed && ReferenceEquals(transaction, _removal))
        {
            _holding = true;
            Note("the removal is held at its commit");
            _held.TrySetResult();
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
        }
        return result;
    }

    public override System.Data.Common.DbTransaction TransactionStarted(System.Data.Common.DbConnection connection, TransactionEndEventData eventData,
                                                                         System.Data.Common.DbTransaction result)
    {
        Began("started");
        return result;
    }

    public override ValueTask<System.Data.Common.DbTransaction> TransactionStartedAsync(System.Data.Common.DbConnection connection, TransactionEndEventData eventData,
                                                                                          System.Data.Common.DbTransaction result, CancellationToken cancellationToken = default)
    {
        Began("started");
        return ValueTask.FromResult(result);
    }

    public override System.Data.Common.DbTransaction TransactionUsed(System.Data.Common.DbConnection connection, TransactionEventData eventData,
                                                                      System.Data.Common.DbTransaction result)
    {
        Began("used");
        return result;
    }

    public override ValueTask<System.Data.Common.DbTransaction> TransactionUsedAsync(System.Data.Common.DbConnection connection, TransactionEventData eventData,
                                                                                       System.Data.Common.DbTransaction result, CancellationToken cancellationToken = default)
    {
        Began("used");
        return ValueTask.FromResult(result);
    }

    private sealed class CommandWatch(RemovalHoldProbe owner) : DbCommandInterceptor
    {
        private void Seen(System.Data.Common.DbCommand command)
        {
            if (owner._armed && command.Transaction != null && command.CommandText.Contains("DELETE FROM \"PlayerUsers\"", StringComparison.Ordinal))
                owner._removal ??= command.Transaction;
        }

        public override InterceptionResult<int> NonQueryExecuting(System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Seen(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command, CommandEventData eventData,
                                                                                 InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Seen(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ConnectionWatch(RemovalHoldProbe owner) : DbConnectionInterceptor
    {
        private void Opened(System.Data.Common.DbConnection connection)
        {
            if (owner._holding && connection is Microsoft.Data.Sqlite.SqliteConnection { Handle: { } handle })
            {
                SQLitePCL.raw.sqlite3_trace(handle, owner._trace, connection);   // the connection: BEGINs counted per connection
                owner.Note("tracing a connection opened while held");
            }
        }

        private static void Closing(System.Data.Common.DbConnection connection)
        {
            if (connection is Microsoft.Data.Sqlite.SqliteConnection { Handle: { } handle })
                SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null);
        }

        public override void ConnectionOpened(System.Data.Common.DbConnection connection, ConnectionEndEventData eventData) => Opened(connection);

        public override Task ConnectionOpenedAsync(System.Data.Common.DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Opened(connection);
            return Task.CompletedTask;
        }

        public override InterceptionResult ConnectionClosing(System.Data.Common.DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Closing(connection);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionClosingAsync(System.Data.Common.DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Closing(connection);
            return ValueTask.FromResult(result);
        }
    }
}
