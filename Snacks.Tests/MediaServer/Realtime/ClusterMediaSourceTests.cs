using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary> Captures every log line of a host (no token may ever appear in one). </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => owner.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>
///     The master's media-source capability tokens and <c>GET|HEAD /api/cluster/media-source/{token}</c> over real HTTP —
///     issue checks (library row, roots, the transcoder's allowlist, the version on disk), scope (one file version, one node
///     address), lifetime (deadline + 120 s, revoke, revoke by file or node), single-range reads, HEAD, <c>409 source_changed</c>
///     (which revokes), the playback lease while a response reads, egress accounting, and redaction: no token in any body or log
///     line. Synthetic names; sources live under the work dir's uploads root.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ClusterMediaSourceTests
{
    private const string Node = "node-synthetic";

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(TempWorkDir work, MasterHarness master, CapturingLoggerProvider logs)
        {
            Work   = work;
            Master = master;
            Logs   = logs;
            Root   = Path.Combine(work.Path, "uploads", "media");
        }

        public TempWorkDir Work { get; }
        public MasterHarness Master { get; }
        public CapturingLoggerProvider Logs { get; }
        public string Root { get; }
        public ClusterMediaSourceTokens Tokens => Master.Tokens;
        public HttpClient Client => Master.Host.Client;

        public static async Task<Fixture> StartAsync(bool enable = true, Action<MediaSourceTokenOptions>? tune = null)
        {
            var work = new TempWorkDir();
            var logs = new CapturingLoggerProvider();
            var options = new MediaSourceTokenOptions();
            tune?.Invoke(options);
            var master = await MasterHarness.StartAsync(enable, services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                services.AddSingleton(options);
            });
            return new Fixture(work, master, logs);
        }

        /// <summary> A source file of <paramref name="bytes"/> deterministic bytes in the library root, registered in the catalog. </summary>
        public PlaybackInput Source(int fileId, int bytes = 64 * 1024)
        {
            Directory.CreateDirectory(Root);
            var path = Path.Combine(Root, $"synthetic-{fileId}.mkv");
            File.WriteAllBytes(path, Enumerable.Range(0, bytes).Select(i => (byte)(i * 31 + fileId)).ToArray());
            var info = new FileInfo(path);
            var input = new PlaybackInput(new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks), path);
            Master.Catalog.Add(input, Root);
            return input;
        }

        public async Task<string> IssueAsync(PlaybackInput input, IPAddress? peer = null, DateTime? deadline = null)
        {
            var issued = await Tokens.IssueAsync(input, Node, peer ?? IPAddress.Loopback, deadline ?? DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
            issued.Failure.Should().Be(MediaSourceIssueFailure.None, issued.Detail);
            return issued.Grant!.Token;
        }

        public async Task<HttpResponseMessage> GetAsync(string token, string? range = null, HttpMethod? method = null, string? secret = null)
        {
            var request = new HttpRequestMessage(method ?? HttpMethod.Get, "/api/cluster/media-source/" + token);
            if (range != null) request.Headers.TryAddWithoutValidation("Range", range);
            if (secret != null) request.Headers.Add("X-Snacks-Secret", secret);
            return await Client.SendAsync(request);
        }

        public void AssertNoTokenLogged(string token)
            => Logs.Lines.Should().NotContain(line => line.Contains(token, StringComparison.Ordinal), "tokens are only ever logged redacted");

        public async ValueTask DisposeAsync()
        {
            await Master.DisposeAsync();
            Work.Dispose();
        }
    }

    /******************************************************************
     *  Reads
     ******************************************************************/

    [Fact]
    public async Task A_token_reads_its_file_whole_or_by_one_range_and_heads_without_a_body()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(61);
        var bytes = File.ReadAllBytes(input.Path);
        var token = await f.IssueAsync(input);

        using (var whole = await f.GetAsync(token))
        {
            whole.StatusCode.Should().Be(HttpStatusCode.OK);
            whole.Headers.AcceptRanges.Should().Contain("bytes");
            whole.Content.Headers.ContentLength.Should().Be(bytes.Length);
            whole.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await whole.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);
        }
        using (var head = await f.GetAsync(token, method: HttpMethod.Head))
        {
            head.StatusCode.Should().Be(HttpStatusCode.OK);
            head.Content.Headers.ContentLength.Should().Be(bytes.Length);
            (await head.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        }
        foreach (var (range, from, to) in new[] { ("bytes=0-99", 0, 99), ("bytes=100-", 100, bytes.Length - 1), ("bytes=-50", bytes.Length - 50, bytes.Length - 1),
                                                   ("bytes=60000-99999999", 60000, bytes.Length - 1), ("bytes=5-5", 5, 5) })
        {
            using var part = await f.GetAsync(token, range);
            part.StatusCode.Should().Be(HttpStatusCode.PartialContent, range);
            part.Content.Headers.ContentRange!.ToString().Should().Be($"bytes {from}-{to}/{bytes.Length}");
            (await part.Content.ReadAsByteArrayAsync()).Should().Equal(bytes[from..(to + 1)], range);
        }
        using (var headPart = await f.GetAsync(token, "bytes=10-19", HttpMethod.Head))
        {
            headPart.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            headPart.Content.Headers.ContentLength.Should().Be(10);
        }
        f.Tokens.BytesServed(token).Should().Be(bytes.Length + 100 + (bytes.Length - 100) + 50 + (bytes.Length - 60000) + 1, "HEAD sends nothing");
        f.Tokens.Egress.BytesFor(Node).Should().Be(f.Tokens.BytesServed(token));
        f.Tokens.Egress.BitsPerSecond().Should().BeGreaterThan(0);
        f.AssertNoTokenLogged(token);
    }

    [Theory]
    [InlineData("bytes=0-1,5-6")]
    [InlineData("bytes=65536-")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=5-2")]
    [InlineData("bytes=-0")]
    [InlineData("items=0-1")]
    [InlineData("bytes=-")]
    [InlineData("bytes=+1-2")]
    public async Task Anything_but_one_satisfiable_byte_range_is_416(string range)
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(62);
        var token = await f.IssueAsync(input);
        using var response = await f.GetAsync(token, range);
        response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        response.Content.Headers.ContentRange!.ToString().Should().Be($"bytes */{input.Version.Size}");
        f.Tokens.BytesServed(token).Should().Be(0);
    }

    [Fact]
    public async Task The_token_is_the_only_credential_and_the_cluster_secret_is_neither_needed_nor_accepted_in_its_place()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(63);
        var token = await f.IssueAsync(input);
        using (var ok = await f.GetAsync(token, "bytes=0-0", secret: "anything")) ok.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        using var none = await f.GetAsync((token[0] == 'A' ? "B" : "A") + token[1..], "bytes=0-0", secret: ClusterAuthFilter.EncodeSecretForHeader(NodeHarness.Secret));
        none.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /******************************************************************
     *  Refusals: all the same 404, no echo
     ******************************************************************/

    [Theory]
    [InlineData("short")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE%0A")]
    [InlineData("..%2F..%2Fconfig%2Fcluster.json")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdEF")]
    public async Task Unknown_or_malformed_tokens_are_a_plain_404_that_echoes_nothing(string token)
    {
        await using var f = await Fixture.StartAsync();
        f.Source(64);
        using var response = await f.GetAsync(token);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(token).And.NotContain("synthetic-").And.NotContain(f.Root);
    }

    [Fact]
    public async Task A_token_expires_after_its_deadline_plus_120_s_and_dies_on_revoke()
    {
        var now = DateTime.UtcNow;
        await using var f = await Fixture.StartAsync(tune: o => o.Clock = () => now);
        var input = f.Source(65);
        var issued = await f.Tokens.IssueAsync(input, Node, IPAddress.Loopback, now.AddSeconds(30), CancellationToken.None);
        issued.Grant!.ExpiresAt.Should().Be(now.AddSeconds(150), "deadline + 120 s");
        var token = issued.Grant.Token;
        token.Should().HaveLength(43);
        issued.Grant.ToString().Should().NotContain(token).And.StartWith("tok_…");

        now = now.AddSeconds(149);
        using (var alive = await f.GetAsync(token, "bytes=0-0")) alive.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        now = now.AddSeconds(2);
        using (var expired = await f.GetAsync(token, "bytes=0-0")) expired.StatusCode.Should().Be(HttpStatusCode.NotFound);
        f.Tokens.Count.Should().Be(0, "expired entries are removed");

        // A far deadline is clamped to an hour; a past one gives only the grace.
        var far = await f.Tokens.IssueAsync(input, Node, (IPAddress?)null, now.AddDays(3), CancellationToken.None);
        far.Grant!.ExpiresAt.Should().Be(now + TimeSpan.FromHours(1) + TimeSpan.FromSeconds(120));
        var past = await f.Tokens.IssueAsync(input, Node, (IPAddress?)null, now.AddMinutes(-5), CancellationToken.None);
        past.Grant!.ExpiresAt.Should().Be(now.AddSeconds(120));

        f.Tokens.Revoke(far.Grant.Token).Should().BeTrue();
        f.Tokens.Revoke(far.Grant.Token).Should().BeFalse();
        using (var revoked = await f.GetAsync(far.Grant.Token, "bytes=0-0")) revoked.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var other = f.Source(66);
        await f.IssueAsync(other);
        await f.IssueAsync(other);
        f.Tokens.RevokeFile(66).Should().Be(2);
        f.Tokens.RevokeFile(66).Should().Be(0, "already revoked (they stay as source_changed tombstones)");
        f.Tokens.Count.Should().Be(1, "the two tombstones are not live tokens (the past-deadline token of the other file is)");
        await f.IssueAsync(other);
        f.Tokens.RevokeNode("node-other").Should().Be(0);
        f.Tokens.RevokeNode(Node).Should().Be(4, "the two tombstones, the past-deadline token and the new one");
        f.Tokens.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_token_is_scoped_to_its_nodes_address()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(67);
        var token = await f.IssueAsync(input, IPAddress.Parse("192.0.2.9"));
        using (var foreign = await f.GetAsync(token, "bytes=0-0")) foreign.StatusCode.Should().Be(HttpStatusCode.NotFound, "the request came from loopback, not the node");
        f.Logs.Lines.Should().Contain(l => l.Contains("another address", StringComparison.Ordinal));
        // The warning names both addresses, and the master keeps them for the node card.
        f.Logs.Lines.Should().Contain(l => l.Contains("another address", StringComparison.Ordinal) && l.Contains("from 127.0.0.1", StringComparison.Ordinal)
                                           && l.Contains("registered as 192.0.2.9", StringComparison.Ordinal) && l.Contains(Node, StringComparison.Ordinal));
        var mismatch = f.Tokens.LastMismatch(Node, TimeSpan.FromMinutes(10))!;
        mismatch.Should().NotBeNull();
        (mismatch.Observed, string.Join(",", mismatch.Expected)).Should().Be(("127.0.0.1", "192.0.2.9"));
        mismatch.Describe().Should().Be("media source refused: connected from 127.0.0.1, registered as 192.0.2.9");
        f.Tokens.LastMismatch("another-node", TimeSpan.FromMinutes(10)).Should().BeNull();
        var mapped = await f.IssueAsync(input, IPAddress.Loopback.MapToIPv6());
        using (var same = await f.GetAsync(mapped, "bytes=0-0")) same.StatusCode.Should().Be(HttpStatusCode.PartialContent, "an IPv4-mapped address is the same address");
        var unchecked_ = (await f.Tokens.IssueAsync(input, Node, (IPAddress?)null, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!.Token;
        using (var any = await f.GetAsync(unchecked_, "bytes=0-0")) any.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        f.AssertNoTokenLogged(token);

        // X-Forwarded-For counts only from a proxy listed in SNACKS_TRUSTED_PROXIES (none here) — a process on
        // the master cannot read as the node by naming its address.
        using var forged = new HttpRequestMessage(HttpMethod.Get, "/api/cluster/media-source/" + token);
        forged.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
        forged.Headers.TryAddWithoutValidation("X-Forwarded-For", "192.0.2.9");
        using (var response = await f.Client.SendAsync(forged)) response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_changed_source_answers_409_source_changed_and_revokes_the_files_tokens()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(68);
        var token = await f.IssueAsync(input);
        var sibling = await f.IssueAsync(input);
        await File.AppendAllTextAsync(input.Path, "replaced in place");
        using (var changed = await f.GetAsync(token, "bytes=0-0"))
        {
            changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await changed.Content.ReadAsStringAsync()).Should().Contain(NodeChunkErrors.SourceChanged).And.NotContain(token);
        }
        // Every token of the file is revoked but stays a tombstone that answers 409 — the node's own HEAD after its
        // failed run (the same token, now revoked) hears "source changed", not "unknown token".
        using (var after = await f.GetAsync(sibling, "bytes=0-0")) after.StatusCode.Should().Be(HttpStatusCode.Conflict, "every token of the file was revoked as changed");
        using (var again = await f.GetAsync(token, null, HttpMethod.Head)) again.StatusCode.Should().Be(HttpStatusCode.Conflict, "the revoked token's re-check says source_changed");
        f.Tokens.Count.Should().Be(0, "a revoked token is not live");
        f.Tokens.Revoke(token).Should().BeTrue("its chunk's own revoke removes the tombstone");
        using (var gone = await f.GetAsync(token, null, HttpMethod.Head)) gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await f.Tokens.IssueAsync(input, Node, (IPAddress?)null, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Failure.Should().Be(MediaSourceIssueFailure.SourceChanged);
        f.AssertNoTokenLogged(token);
        f.AssertNoTokenLogged(sibling);

        // An mtime change alone counts too.
        var touched = f.Source(69);
        var t2 = await f.IssueAsync(touched);
        File.SetLastWriteTimeUtc(touched.Path, DateTime.UtcNow.AddMinutes(-10));
        using var stale = await f.GetAsync(t2, "bytes=0-0", HttpMethod.Head);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    /******************************************************************
     *  Issue checks
     ******************************************************************/

    [Fact]
    public async Task Tokens_are_issued_only_for_a_playable_library_file_version_under_its_roots_and_the_allowlist()
    {
        await using var f = await Fixture.StartAsync(tune: o => o.MaxTokens = 3);
        var input = f.Source(70);
        async Task<MediaSourceIssueFailure> Issue(PlaybackInput i) => (await f.Tokens.IssueAsync(i, Node, (IPAddress?)null, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Failure;

        (await Issue(input with { Version = input.Version with { FileId = 999 } })).Should().Be(MediaSourceIssueFailure.NotFound, "unknown file id");
        (await Issue(input with { Path = input.Path + ".other" })).Should().Be(MediaSourceIssueFailure.NotFound, "another path than the row's");
        (await Issue(input with { Path = "relative/" + Path.GetFileName(input.Path) })).Should().Be(MediaSourceIssueFailure.NotFound);
        (await Issue(input with { Version = input.Version with { Size = input.Version.Size + 1 } })).Should().Be(MediaSourceIssueFailure.SourceChanged, "the library row has another version");

        // The library row already has another version (a rescan saw it) while the file on disk still matches the work.
        f.Master.Catalog.Set(70, new MediaSourceCatalogFile(input.Path, input.Version.Size + 5, input.Version.Mtime, false, [f.Root]));
        (await Issue(input)).Should().Be(MediaSourceIssueFailure.SourceChanged, "the library row is the authority on the version");

        f.Master.Catalog.Add(input, Path.Combine(f.Work.Path, "uploads", "other-library"));
        (await Issue(input)).Should().Be(MediaSourceIssueFailure.NotAllowed, "outside every root of its libraries");

        // Inside its library root but outside the transcoder's allowlist (the uploads root).
        var outsideDir = Path.Combine(f.Work.Path, "elsewhere");
        Directory.CreateDirectory(outsideDir);
        var outsidePath = Path.Combine(outsideDir, "synthetic-71.mkv");
        File.WriteAllBytes(outsidePath, new byte[100]);
        var info = new FileInfo(outsidePath);
        var outside = new PlaybackInput(new SourceVersion(71, info.Length, info.LastWriteTimeUtc.Ticks), outsidePath);
        f.Master.Catalog.Add(outside, outsideDir);
        (await Issue(outside)).Should().Be(MediaSourceIssueFailure.NotAllowed, "the transcoder's path allowlist applies");

        f.Master.Catalog.Add(input, f.Root, missing: true);
        (await Issue(input)).Should().Be(MediaSourceIssueFailure.NotFound, "a missing file is not playable");

        f.Master.Catalog.Add(input, f.Root);
        File.SetLastWriteTimeUtc(input.Path, DateTime.UtcNow.AddMinutes(-7));
        (await Issue(input)).Should().Be(MediaSourceIssueFailure.SourceChanged, "the file on disk is not the version");

        var fresh = f.Source(72);
        for (var i = 0; i < 3; i++) (await Issue(fresh)).Should().Be(MediaSourceIssueFailure.None);
        (await Issue(fresh)).Should().Be(MediaSourceIssueFailure.Busy, "the token table is bounded");
    }

    [Fact]
    public async Task Tokens_are_256_random_bits_in_43_base64url_characters()
    {
        var tokens = new HashSet<string>();
        using var work = new TempWorkDir();
        var catalog = new FakeMediaSourceCatalog();
        var root = Path.Combine(work.Path, "uploads", "media");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "synthetic-73.mkv");
        File.WriteAllBytes(path, new byte[10]);
        var info = new FileInfo(path);
        var input = new PlaybackInput(new SourceVersion(73, info.Length, info.LastWriteTimeUtc.Ticks), path);
        catalog.Add(input, root);
        var table = new ClusterMediaSourceTokens(catalog, new FileService(), new MediaSourceTokenOptions { MaxTokens = 10_000 });
        for (var i = 0; i < 1000; i++)
        {
            var token = (await table.IssueAsync(input, Node, (IPAddress?)null, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!.Token;
            NodeChunkWire.IsTokenShape(token).Should().BeTrue();
            Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=").Should().HaveCount(32);
            tokens.Add(token).Should().BeTrue("never repeated");
        }
    }

    /******************************************************************
     *  Gate, lease, redaction
     ******************************************************************/

    [Fact]
    public async Task With_the_media_server_off_the_route_is_404_even_for_a_live_token()
    {
        await using var f = await Fixture.StartAsync(enable: false);
        var input = f.Source(74);
        var token = await f.IssueAsync(input);
        using var response = await f.GetAsync(token, "bytes=0-0");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        f.Tokens.BytesServed(token).Should().Be(0);
    }

    [Fact]
    public async Task The_source_is_leased_while_a_response_reads_it()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(75, bytes: 48 * 1024 * 1024);
        var token = await f.IssueAsync(input);
        var leases = f.Master.Host.Services.GetRequiredService<PlaybackLeaseRegistry>();
        leases.IsLeased(input.Path).Should().BeFalse();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/cluster/media-source/" + token);
        var response = await f.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        leases.IsLeased(input.Path).Should().BeTrue("the master defers replacing a file a node is reading");
        response.Dispose();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (leases.IsLeased(input.Path) && DateTime.UtcNow < deadline) await Task.Delay(50);
        leases.IsLeased(input.Path).Should().BeFalse("the lease ends with the response");
        f.Logs.Lines.Should().NotContain(l => l.Contains("Unhandled", StringComparison.OrdinalIgnoreCase), "an aborted read is no error");
        f.AssertNoTokenLogged(token);
    }

    [Fact]
    public void The_egress_meter_counts_per_node_and_over_its_window()
    {
        var now = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);
        var meter = new MediaSourceEgressMeter(TimeSpan.FromSeconds(10), () => now);
        meter.Add("node-a", 1_000_000);
        meter.Add("node-b", 250_000);
        meter.TotalBytes.Should().Be(1_250_000);
        meter.BytesFor("node-a").Should().Be(1_000_000);
        meter.BitsPerSecond().Should().Be(1_250_000 * 8 / 10.0);
        now = now.AddSeconds(5);
        meter.Add("node-a", 500_000);
        meter.BitsPerSecond().Should().Be(1_750_000 * 8 / 10.0);
        now = now.AddSeconds(6);
        meter.BitsPerSecond().Should().Be(500_000 * 8 / 10.0, "the first second left the window");
        now = now.AddMinutes(5);
        meter.BitsPerSecond().Should().Be(0);
        meter.TotalBytes.Should().Be(1_750_000);
        meter.Add("node-a", 0);
        meter.Add("node-a", -5);
        meter.TotalBytes.Should().Be(1_750_000);
    }

    [Theory]
    [InlineData(null, 0, 99, false)]
    [InlineData("", 0, 99, false)]
    [InlineData("bytes=0-0", 0, 0, true)]
    [InlineData("BYTES=10-19", 10, 19, true)]
    [InlineData("bytes= 10 - 19 ", 10, 19, true)]
    [InlineData("bytes=90-", 90, 99, true)]
    [InlineData("bytes=-10", 90, 99, true)]
    [InlineData("bytes=-1000", 0, 99, true)]
    public void Single_ranges_parse(string? header, long from, long to, bool partial)
    {
        ClusterMediaSourceController.TryRange(header, 100, out var a, out var b, out var p).Should().BeTrue();
        (a, b, p).Should().Be((from, to, partial));
    }
    /******************************************************************
     *  Peer addresses
     ******************************************************************/

    [Fact]
    public async Task A_node_known_by_host_name_is_checked_against_its_addresses_and_mismatches_are_logged_once_per_token()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(71);
        var peers = await ClusterMediaSourceTokens.PeersOfAsync("localhost", CancellationToken.None);
        peers.Should().NotBeNull().And.Contain(IPAddress.Loopback, "a node added on the master by name is resolved when its token is issued");
        var named = (await f.Tokens.IssueAsync(input, Node, peers, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!.Token;
        using (var ok = await f.GetAsync(named, "bytes=0-0")) ok.StatusCode.Should().Be(HttpStatusCode.PartialContent);

        (await ClusterMediaSourceTokens.PeersOfAsync("192.0.2.7", CancellationToken.None)).Should().Equal([IPAddress.Parse("192.0.2.7")]);
        (await ClusterMediaSourceTokens.PeersOfAsync("no-such-node.invalid", CancellationToken.None)).Should().BeNull("a name that does not resolve: no address to tie the token to");
        (await ClusterMediaSourceTokens.PeersOfAsync(null, CancellationToken.None)).Should().BeNull();

        await f.Tokens.IssueAsync(input, "node-by-name", (IReadOnlyList<IPAddress>?)null, DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
        await f.Tokens.IssueAsync(input, "node-by-name", (IReadOnlyList<IPAddress>?)null, DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
        f.Logs.Lines.Count(l => l.Contains("not tied to an address", StringComparison.Ordinal) && l.Contains("node-by-name", StringComparison.Ordinal))
         .Should().Be(1, "said once per node, not per chunk");

        var foreign = await f.IssueAsync(input, IPAddress.Parse("192.0.2.99"));
        for (var i = 0; i < 5; i++)
            using (var refused = await f.GetAsync(foreign, "bytes=0-0")) refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        f.Logs.Lines.Count(l => l.Contains("another address", StringComparison.Ordinal) && l.Contains(foreign[^4..], StringComparison.Ordinal))
         .Should().Be(1, "one warning per token, not one per range request");
        f.AssertNoTokenLogged(foreign);
        f.AssertNoTokenLogged(named);
    }

    [Fact]
    public async Task A_file_replaced_by_a_rename_is_detected_through_the_open_handle()
    {
        await using var f = await Fixture.StartAsync();
        var input = f.Source(72);
        var token = await f.IssueAsync(input);
        // Sonarr/Radarr style: a new file of the same size renamed over the path.
        var replacement = input.Path + ".partial";
        File.WriteAllBytes(replacement, new byte[new FileInfo(input.Path).Length]);
        File.SetLastWriteTimeUtc(replacement, DateTime.UtcNow.AddMinutes(-7));
        File.Move(replacement, input.Path, overwrite: true);
        using (var changed = await f.GetAsync(token, "bytes=0-99")) changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        File.Delete(input.Path);
        var other = await f.IssueAsync(f.Source(73));
        File.Delete(Path.Combine(f.Root, "synthetic-73.mkv"));
        using (var gone = await f.GetAsync(other, "bytes=0-0")) gone.StatusCode.Should().Be(HttpStatusCode.Conflict, "a file that is gone is not the version either");
    }
}
