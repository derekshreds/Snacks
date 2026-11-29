using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FluentAssertions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Realtime;
using Snacks.Services;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The master's transport for remote chunks (<see cref="RemoteChunkTransport"/> over <see cref="NodeChunkClient"/>)
///     against a scripted node — the happy path into a sink, refusals mapped to outcomes the scheduler understands, retries of a
///     broken or corrupt body (one re-fetch, never a re-encode), stalls, cancellation (the node chunk is deleted), a chunk the
///     node stopped (a failure here, never "stopped"), a start mismatch whose later segments still arrive, an incompatible init,
///     and the secret header on every request (never in a URL). No real node, no ffmpeg; synthetic values.
/// </summary>
public sealed class RemoteChunkTransportTests
{
    /// <summary> A real 64×36 H.264 init (ftyp + moov), made once with ffmpeg for these tests. </summary>
    private static readonly byte[] Init = Convert.FromBase64String(
        "AAAAHGZ0eXBpc281AAACAGlzbzVpc282bXA0MQAAAsFtb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAAAAABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAA" +
        "AAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAB6HRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAQAAAACQAAAAAAYRtZGlhAAAAIG1kaGQAAAAAAAAAAAAA" +
        "AAAAADAAAAAAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAEvbWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAA" +
        "JGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAA73N0YmwAAACjc3RzZAAAAAAAAAABAAAAk2F2YzEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAA" +
        "QAAkAEgAAABIAAAAAAAAAAEMTGF2YyBsaWJ4MjY0AAAAAAAAAAAAAAAAAAAAAAAAAAAY//8AAAAtYXZjQwFCwAr/4QAWZ0LACtoR/nwEQAAAAwBAAAAMA8SJ" +
        "qAEABGjOD8gAAAAQcGFzcAAAAAEAAAABAAAAEHN0dHMAAAAAAAAAAAAAABBzdHNjAAAAAAAAAAAAAAAUc3RzegAAAAAAAAAAAAAAAAAAABBzdGNvAAAAAAAA" +
        "AAAAAAAobXZleAAAACB0cmV4AAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAAAAAPXVkdGEAAAA1bWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAA" +
        "AAAAAAAAAAAIaWxzdA==");

    private const string Secret = "synthetic-transport-secret";

    /// <summary> A scripted node: answers by path; records every request. </summary>
    private sealed class FakeNode : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
        public ConcurrentQueue<string> Secrets { get; } = new();
        public Func<HttpRequestMessage, int, Task<HttpResponseMessage>>? Handler { get; set; }
        private readonly ConcurrentDictionary<string, int> _calls = new();

        public int Calls(string path) => _calls.GetValueOrDefault(path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            if (request.Headers.TryGetValues("X-Snacks-Secret", out var values)) Secrets.Enqueue(values.Single());
            var key = request.Method.Method + " " + request.RequestUri!.AbsolutePath;
            var n = _calls.AddOrUpdate(key, 1, (_, c) => c + 1);
            return await Handler!(request, n);
        }
    }

    private sealed class MemorySink : ISegmentSink
    {
        public byte[]? InitBytes { get; private set; }
        public ConcurrentDictionary<int, byte[]> Segments { get; } = new();
        public InitWriteOutcome InitOutcome { get; set; } = InitWriteOutcome.Written;
        public HashSet<int> Skip { get; } = [];

        public ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
        {
            InitBytes = init;
            return ValueTask.FromResult(InitOutcome);
        }

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            if (Skip.Contains(segment.Index)) return;                                 // the scheduler already has it
            using var buffer = new MemoryStream();
            await segment.WriteToAsync(buffer, cancellationToken);
            Segments[segment.Index] = buffer.ToArray();
        }
    }

    private static NodeChunkWork Work(int k = 2, int m = 3)
    {
        var index = new KeyframeIndex { FileId = 3, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = [0, 4, 8, 12, 16, 20, 24] };
        var plan = SegmentPlanner.Plan(index, 28, SegmentPlanMode.Copy, 24);
        var input = new PlaybackInput(new SourceVersion(3, 1000, 638_000_000_000_000_000), "/library/synthetic.mkv");
        return ChunkWorks.Wire(ChunkWorks.Transcode(input, plan, ChunkWorks.Spec360(), k, m), NodePlaybackFakes.Software, token: new string('T', 43));
    }

    private static byte[] Body(int n) => Enumerable.Range(0, 1000 + n).Select(i => (byte)(i * 7 + n)).ToArray();

    private static HttpResponseMessage File(byte[] bytes, int? segment = null, bool corrupt = false, long? announce = null)
    {
        var sent = corrupt ? bytes.Select((b, i) => i == 10 ? (byte)(b ^ 0xFF) : b).ToArray() : bytes;
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sent) };
        response.Content.Headers.ContentLength = announce ?? bytes.Length;
        response.Headers.Add(NodeChunkHeaders.ContentSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        if (segment is { } n)
            response.Headers.Add(NodeChunkHeaders.SegmentInfo, NodeChunkWire.SegmentInfoHeader(new SplitSegmentInfo(n, announce ?? bytes.Length, 96, 4.0 * n, 4, 4.0 * n, true, 50, 360_000L * n)));
        else
            response.Headers.Add(NodeChunkHeaders.InitHash, PlaybackScheduler.ContentHash(bytes));
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body)
        => new(status) { Content = JsonContent.Create(body, options: NodeChunkWire.Json) };

    private static HttpResponseMessage Ended(HttpStatusCode status, string error, NodeChunkOutcomeDto outcome)
        => Json(status, new NodeChunkErrorBody { Error = error, Outcome = outcome });

    private static HttpResponseMessage Status(string chunkId, NodeChunkOutcomeDto outcome)
        => Json(HttpStatusCode.OK, new NodeChunkStatusDto { ChunkId = chunkId, State = "ended", Outcome = outcome });

    private static NodeChunkOutcomeDto Completed => new() { Kind = "completed", ExitCode = 0, ElapsedMilliseconds = 640 };

    /// <summary> A healthy node: 202, the init after one "not yet", every segment, then a completed status. </summary>
    private static Func<HttpRequestMessage, int, Task<HttpResponseMessage>> Healthy(NodeChunkWork work, Func<int, int, HttpResponseMessage?>? segment = null)
        => (request, call) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) return Task.FromResult(Json(HttpStatusCode.Accepted, new NodeChunkAccepted { ChunkId = work.ChunkId }));
            if (request.Method == HttpMethod.Delete) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (path.EndsWith("/init")) return Task.FromResult(call == 1 ? new HttpResponseMessage(HttpStatusCode.NoContent) : File(Init));
            if (path.Contains("/segments/"))
            {
                var n = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                return Task.FromResult(segment?.Invoke(n, call) ?? File(Body(n), n));
            }
            return Task.FromResult(Status(work.ChunkId, Completed));
        };

    private static (NodeChunkClient Client, FakeNode Node) Client()
    {
        var node = new FakeNode();
        return (new NodeChunkClient(new HttpClient(node), new Uri("http://192.0.2.20:6767/"), () => Secret), node);
    }

    private static RemoteChunkTransportOptions Fast => new() { RetryDelay = TimeSpan.FromMilliseconds(5), StallTimeout = TimeSpan.FromSeconds(2), LongPoll = TimeSpan.FromSeconds(1) };

    private static bool Deleted(FakeNode node, NodeChunkWork work) => node.Calls("DELETE /api/cluster/media-chunks/" + work.ChunkId) == 1;

    /******************************************************************
     *  Happy path
     ******************************************************************/

    [Fact]
    public async Task A_chunk_is_posted_pulled_in_order_into_the_sink_and_deleted()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work);
        var sink = new MemorySink();
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);

        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        result.Refusal.Should().BeNull();
        sink.InitBytes.Should().Equal(Init);
        sink.Segments.Keys.Order().Should().Equal(2, 3, 4);
        foreach (var n in new[] { 2, 3, 4 }) sink.Segments[n].Should().Equal(Body(n));
        result.SegmentsFetched.Should().Be(3);
        result.BytesFetched.Should().Be(Init.Length + Body(2).Length + Body(3).Length + Body(4).Length);
        result.FirstSegmentMilliseconds.Should().NotBeNull();
        result.NodeElapsedMilliseconds.Should().Be(640);
        result.ProducerInitHash.Should().Be(PlaybackScheduler.ContentHash(Init));
        Deleted(node, work).Should().BeTrue("the node's outputs are freed as soon as the master has them");
        node.Requests.Select(r => r.Method.Method + " " + r.RequestUri!.AbsolutePath).Where(p => p.Contains("segments")).Should()
            .Equal($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/2", $"GET /api/cluster/media-chunks/{work.ChunkId}/segments/3",
                   $"GET /api/cluster/media-chunks/{work.ChunkId}/segments/4");
        node.Secrets.Should().HaveCount(node.Requests.Count).And.OnlyContain(s => s == ClusterAuthFilter.EncodeSecretForHeader(Secret));
        node.Requests.Should().OnlyContain(r => !r.RequestUri!.ToString().Contains(Secret) && !r.RequestUri.ToString().Contains(ClusterAuthFilter.EncodeSecretForHeader(Secret)));
    }

    [Fact]
    public async Task A_segment_the_sink_already_has_is_skipped_without_reading_its_body()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work);
        var sink = new MemorySink();
        sink.Skip.Add(3);
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        sink.Segments.Keys.Order().Should().Equal(2, 4);
        result.BytesFetched.Should().Be(Init.Length + Body(2).Length + Body(4).Length, "a skipped segment is not ingested");
    }

    /******************************************************************
     *  Refusals
     ******************************************************************/

    [Theory]
    [InlineData(503, NodeChunkErrors.Busy, NodeChunkBusyReasons.Device, ChunkOutcomeKind.Failed)]
    [InlineData(409, NodeChunkErrors.Incompatible, null, ChunkOutcomeKind.Failed)]
    [InlineData(409, NodeChunkErrors.SignatureMismatch, null, ChunkOutcomeKind.Failed)]
    [InlineData(409, NodeChunkErrors.SourceUnavailable, null, ChunkOutcomeKind.Failed)]
    [InlineData(409, NodeChunkErrors.SourceChanged, null, ChunkOutcomeKind.SourceChanged)]
    [InlineData(422, NodeChunkErrors.Unavailable, null, ChunkOutcomeKind.Unavailable)]
    [InlineData(401, "unauthorized", null, ChunkOutcomeKind.Failed)]
    [InlineData(404, NodeChunkErrors.NotFound, null, ChunkOutcomeKind.Failed)]
    public async Task A_refused_post_maps_to_an_outcome_and_keeps_the_refusal_for_placement(int status, string error, string? reason, ChunkOutcomeKind kind)
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = (_, _) => Task.FromResult(status == 401
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Invalid cluster secret") }
            : Json((HttpStatusCode)status, new NodeChunkErrorBody { Error = error, Detail = "synthetic", Reason = reason }));
        var sink = new MemorySink();
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(kind);
        result.Refusal!.Should().Match<NodeChunkRefusal>(r => r.Status == status && r.Error == error && r.Reason == reason);
        sink.InitBytes.Should().BeNull();
        Deleted(node, work).Should().BeFalse("a refused chunk was never accepted");
    }

    [Fact]
    public async Task An_unanswered_post_is_a_failure_and_still_deletes_the_chunk_it_may_have_started()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = (request, _) => request.Method == HttpMethod.Post
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused")
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.Refusal!.Error.Should().Be("unreachable");
        // To a node that did not answer, the DELETE goes in the background (the outcome does not wait for it).
        await EngineTestSupport.WaitUntilAsync(() => Deleted(node, work), "the chunk it may have started is deleted");
    }

    /******************************************************************
     *  Transfer failures: one re-fetch, never a re-encode
     ******************************************************************/

    [Fact]
    public async Task A_corrupt_or_short_body_is_fetched_again_and_a_dropped_connection_retried()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work, (n, call) => (n, call) switch
        {
            (2, 1) => File(Body(2), 2, corrupt: true),
            (3, 1) => throw new HttpRequestException(HttpRequestError.ConnectionError, "reset"),
            (4, 1) => File(Body(4)[..500], 4, announce: Body(4).Length),
            _      => null,
        });
        var sink = new MemorySink();
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error);
        foreach (var n in new[] { 2, 3, 4 }) sink.Segments[n].Should().Equal(Body(n));
        node.Calls($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/2").Should().Be(2);
        node.Calls($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/3").Should().Be(2);
        node.Calls($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/4").Should().Be(2);
        node.Calls("POST /api/cluster/media-chunks").Should().Be(1, "the node keeps its outputs: nothing is encoded twice");
    }

    [Fact]
    public async Task A_body_that_stays_corrupt_fails_the_chunk_after_the_retries()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work, (n, _) => n == 3 ? File(Body(3), 3, corrupt: true) : null);
        var sink = new MemorySink();
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        sink.Segments.Keys.Should().Equal(2);
        node.Calls($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/3").Should().Be(Fast.Retries);
        Deleted(node, work).Should().BeTrue();
    }

    [Fact]
    public async Task Segments_without_valid_headers_are_malformed_input()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work, (n, _) =>
        {
            var response = File(Body(n), n);
            if (n == 2) response.Headers.Remove(NodeChunkHeaders.SegmentInfo);
            return response;
        });
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.Outcome.Issues.Should().Contain(i => i.Kind == SplitterIssueKind.MalformedInput);
    }

    [Fact]
    public async Task A_node_that_produces_nothing_within_the_stall_bound_is_given_up_and_deleted()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = (request, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Accepted, new NodeChunkAccepted { ChunkId = work.ChunkId })
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var options = Fast;
        options.StallTimeout = TimeSpan.FromMilliseconds(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), options, CancellationToken.None);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the stall bound, not the long-poll, decides when to give up");
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.Outcome.Error.Should().Contain("no init");
        Deleted(node, work).Should().BeTrue();
    }

    [Fact]
    public async Task Cancelling_stops_the_chunk_and_deletes_it_on_the_node()
    {
        var (client, node) = Client();
        var work = Work();
        using var cancel = new CancellationTokenSource();
        node.Handler = async (request, _) =>
        {
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.Accepted, new NodeChunkAccepted { ChunkId = work.ChunkId });
            if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            cancel.Cancel();
            await Task.Delay(100);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, cancel.Token);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Stopped);
        Deleted(node, work).Should().BeTrue();
    }

    /******************************************************************
     *  Node outcomes
     ******************************************************************/

    [Fact]
    public async Task A_chunk_the_node_stopped_is_a_failure_so_its_segments_are_produced_again()
    {
        var (client, node) = Client();
        var work = Work();
        var stopped = new NodeChunkOutcomeDto { Kind = "stopped", ElapsedMilliseconds = 30 };
        node.Handler = Healthy(work, (n, _) => n >= 3 ? Ended(HttpStatusCode.Gone, NodeChunkErrors.Stopped, stopped) : null);
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, "the node's final status says completed here");

        var second = Work();
        node.Handler = (request, call) => request.RequestUri!.AbsolutePath.EndsWith(second.ChunkId) && request.Method == HttpMethod.Get
            ? Task.FromResult(Status(second.ChunkId, stopped))
            : Healthy(second, (n, _) => n >= 3 ? Ended(HttpStatusCode.Gone, NodeChunkErrors.Stopped, stopped) : null)(request, call);
        var again = await RemoteChunkTransport.RunAsync(client, second, new MemorySink(), Fast, CancellationToken.None);
        again.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed, "only the master's own cancellation is Stopped");
    }

    [Fact]
    public async Task A_late_start_on_the_first_segment_still_brings_the_later_ones_and_reports_the_issue()
    {
        var (client, node) = Client();
        var work = Work();
        var late = new NodeChunkOutcomeDto
        {
            Kind = "failed", Error = "StartMismatch: late",
            Issues = [new NodeChunkIssueDto { Kind = "StartMismatch", Message = "run starts late", Segment = 2, Actual = 9.4, Expected = 8.0 }],
        };
        node.Handler = (request, call) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/segments/2")) return Task.FromResult(Ended(HttpStatusCode.Conflict, NodeChunkErrors.Failed, late));
            if (request.Method == HttpMethod.Get && path.EndsWith(work.ChunkId)) return Task.FromResult(Status(work.ChunkId, late));
            return Healthy(work)(request, call);
        };
        var sink = new MemorySink();
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.Outcome.Issues.Should().ContainSingle(i => i.LateStart && i.Segment == 2, "the engine doubles its seek preroll on a late start");
        sink.Segments.Keys.Order().Should().Equal(3, 4);
    }

    [Theory]
    [InlineData(409, NodeChunkErrors.SourceChanged, "sourceChanged", ChunkOutcomeKind.SourceChanged)]
    [InlineData(422, NodeChunkErrors.Unavailable, "unavailable", ChunkOutcomeKind.Unavailable)]
    public async Task A_terminal_segment_answer_ends_the_chunk_at_once(int status, string error, string kind, ChunkOutcomeKind expected)
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work, (n, _) => n == 3 ? Ended((HttpStatusCode)status, error, new NodeChunkOutcomeDto { Kind = kind }) : null);
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(expected);
        node.Calls($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/4").Should().Be(0, "nothing more is asked");
        Deleted(node, work).Should().BeTrue();
    }

    [Fact]
    public async Task An_init_the_rendition_cannot_take_fails_the_chunk_as_init_incompatible()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work);
        var sink = new MemorySink { InitOutcome = InitWriteOutcome.Incompatible };
        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.Outcome.Issues.Should().Contain(i => i.Kind == SplitterIssueKind.InitIncompatible);
        sink.Segments.Should().BeEmpty();
        Deleted(node, work).Should().BeTrue();
    }

    [Fact]
    public async Task A_node_that_lost_the_chunk_mid_way_is_a_failure()
    {
        var (client, node) = Client();
        var work = Work();
        node.Handler = Healthy(work, (n, _) => n == 3 ? Json(HttpStatusCode.NotFound, new NodeChunkErrorBody { Error = NodeChunkErrors.NotFound }) : null);
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
    }
    /******************************************************************
     *  Oversized and missing node answers, body time bounds
     ******************************************************************/

    /// <summary> A JSON body with no length (chunked) of <paramref name="bytes"/> bytes. </summary>
    private sealed class EndlessJson(long bytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync("{\"error\":\""u8.ToArray());
            var filler = new byte[64 * 1024];
            Array.Fill(filler, (byte)'x');
            for (long sent = 0; sent < bytes; sent += filler.Length) await stream.WriteAsync(filler);
            await stream.WriteAsync("\"}"u8.ToArray());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    [Fact]
    public async Task A_node_answer_larger_than_1_MB_is_never_buffered_and_counts_as_no_answer()
    {
        var (client, node) = Client();
        var work = Work();
        var healthy = Healthy(work);
        node.Handler = (request, call) =>
        {
            if (request.Method == HttpMethod.Get && !request.RequestUri!.AbsolutePath.Contains("/init") && !request.RequestUri.AbsolutePath.Contains("/segments/"))
            {
                var huge = new HttpResponseMessage(HttpStatusCode.OK) { Content = new EndlessJson(8L << 20) };
                huge.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                return Task.FromResult(huge);
            }
            return healthy(request, call);
        };
        (await client.GetStatusAsync(work.ChunkId, TimeSpan.Zero, CancellationToken.None)).Should().BeNull("an 8 MB status is not read");

        var bounded = new HttpResponseMessage(HttpStatusCode.OK) { Content = new EndlessJson(8L << 20) };
        var act = () => NodeChunkClient.ReadJsonAsync<NodeChunkStatusDto>(bounded.Content, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>();

        node.Handler = (request, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new EndlessJson(8L << 20) { Headers = { ContentType = new("application/json") } } }
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var refused = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), Fast, CancellationToken.None);
        refused.Refusal!.Error.Should().Be("http_409", "an oversized error body is dropped, not read");
    }

    [Fact]
    public async Task A_long_poll_that_gets_no_answer_ends_the_chunk_at_once_as_an_unreachable_node()
    {
        var (client, node) = Client();
        var work = Work();
        var healthy = Healthy(work);
        var silent = false;
        node.Handler = async (request, call) =>
        {
            // From segment 3 on the node is a black hole: nothing answers — its DELETE neither — and nothing resets.
            if (request.RequestUri!.AbsolutePath.EndsWith("/segments/3", StringComparison.Ordinal)) silent = true;
            if (silent)
            {
                await Task.Delay(TimeSpan.FromSeconds(60));                      // the client's own bound ends it
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request, call);
        };
        var options = new RemoteChunkTransportOptions { RetryDelay = TimeSpan.FromMilliseconds(5), StallTimeout = TimeSpan.FromSeconds(30), LongPoll = TimeSpan.FromSeconds(1) };
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = await RemoteChunkTransport.RunAsync(new NodeChunkClient(new HttpClient(new Abandoning(node)), new Uri("http://192.0.2.20:6767/"), () => Secret),
                                                         work, new MemorySink(), options, CancellationToken.None);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1 + 3 + 1.5),
                                          "one long-poll and its 3 s margin — a timed-out call is not retried, and the DELETE is not awaited");
        result.Failure.Should().Be(RemoteChunkFailure.Unreachable);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.SegmentsFetched.Should().Be(1, "segment 2 arrived");
        node.Calls("GET /api/cluster/media-chunks/" + work.ChunkId + "/segments/3").Should().Be(1, "not retried");
        await EngineTestSupport.WaitUntilAsync(() => Deleted(node, work), "the DELETE still goes, in the background");
    }

    [Fact]
    public void A_segment_body_may_take_seconds_per_its_size_not_a_minute()
    {
        var options = new RemoteChunkTransportOptions();
        options.BodyTimeoutFor(0).Should().Be(TimeSpan.FromSeconds(5));
        options.BodyTimeoutFor(4L << 20).Should().Be(TimeSpan.FromSeconds(13), "4 MiB at 512 KiB/s + 5 s");
        options.BodyTimeoutFor(1L << 30).Should().Be(options.BodyTimeout, "capped");
    }

    /******************************************************************
     *  A node that goes silent after its headers
     ******************************************************************/

    /// <summary>
    ///     A body whose headers arrived and whose bytes never come (a node frozen right after answering) — or only its first
    ///     <paramref name="prefix"/> bytes do (a node frozen mid-body).
    /// </summary>
    private sealed class StalledBody(long length, byte[]? prefix = null) : HttpContent
    {
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context) => Task.Delay(Timeout.Infinite);

        protected override Task<System.IO.Stream> CreateContentReadStreamAsync() => Task.FromResult<System.IO.Stream>(new Hanging(prefix ?? []));

        protected override Task<System.IO.Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Task.FromResult<System.IO.Stream>(new Hanging(prefix ?? []));

        protected override bool TryComputeLength(out long size)
        {
            size = length;
            return true;
        }

        private sealed class Hanging(byte[] prefix) : System.IO.Stream
        {
            private int _sent;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async only");
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_sent < prefix.Length)
                {
                    var count = Math.Min(buffer.Length, prefix.Length - _sent);
                    prefix.AsMemory(_sent, count).CopyTo(buffer);
                    _sent += count;
                    return count;
                }
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }

    /// <summary> A file response whose headers are valid and whose body never arrives (or stops after <paramref name="sent"/> bytes). </summary>
    private static HttpResponseMessage Stalled(byte[] bytes, int? segment = null, int sent = 0)
    {
        var response = File(bytes, segment);
        var headers = response.Content.Headers.ContentLength;
        response.Content = new StalledBody(bytes.Length, bytes[..sent]);
        response.Content.Headers.ContentLength = headers;
        return response;
    }

    [Theory]
    [InlineData("init")]
    [InlineData("segment")]
    public async Task A_body_that_stops_after_some_bytes_is_fetched_again_not_given_up(string what)
    {
        // Bytes arrived, then none for the body's bound: a slow or broken transfer the node keeps the file of — fetched once more
        // (one re-fetch, never a re-encode), the node is not called unreachable. The init row too — its body's progress must be
        // recorded, or a slow but live init counts as a silent node.
        var (client, node) = Client();
        var work = Work();
        var healthy = Healthy(work, (n, call) => what == "segment" && n == 3 && call == 1 ? Stalled(Body(3), 3, sent: 400) : null);
        var initPath = $"/api/cluster/media-chunks/{work.ChunkId}/init";
        var initReady = 0;
        node.Handler = (request, call) =>
        {
            // The init: "not yet" (204), then its first answer stalls after some bytes, then a healthy one.
            if (what == "init" && request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == initPath && call > 1
                && Interlocked.Increment(ref initReady) == 1)
                return Task.FromResult(Stalled(Init, sent: 400));
            return healthy(request, call);
        };
        var sink = new MemorySink();

        var result = await RemoteChunkTransport.RunAsync(client, work, sink, Fast, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error);
        result.Failure.Should().Be(RemoteChunkFailure.None);
        sink.Segments[3].Should().Equal(Body(3));
        if (what == "init")
        {
            sink.InitBytes.Should().Equal(Init);
            initReady.Should().Be(2, "the init that stalled after some bytes is fetched exactly once more");
            node.Calls("GET " + initPath).Should().Be(3, "one 'not yet', the stalled body, the healthy one");
        }
        else
        {
            node.Calls($"GET /api/cluster/media-chunks/{work.ChunkId}/segments/3").Should().Be(2);
        }
    }

    [Theory]
    [InlineData("init")]
    [InlineData("segment")]
    public async Task A_node_that_goes_silent_after_its_headers_is_given_up_within_the_body_bound_as_unreachable(string what)
    {
        var (_, node) = Client();
        var work = Work();
        var healthy = Healthy(work);
        var silent = false;
        node.Handler = async (request, call) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (silent)
            {
                await Task.Delay(TimeSpan.FromSeconds(60));                      // everything after it, the DELETE too: a black hole
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (what == "init" && path.EndsWith("/init", StringComparison.Ordinal))
            {
                silent = true;
                return Stalled(Init);
            }
            if (what == "segment" && path.EndsWith("/segments/3", StringComparison.Ordinal))
            {
                silent = true;
                return Stalled(Body(3), 3);
            }
            return await healthy(request, call);
        };
        var options = new RemoteChunkTransportOptions { RetryDelay = TimeSpan.FromMilliseconds(5), StallTimeout = TimeSpan.FromSeconds(30), LongPoll = TimeSpan.FromSeconds(1) };
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = await RemoteChunkTransport.RunAsync(new NodeChunkClient(new HttpClient(new Abandoning(node)), new Uri("http://192.0.2.20:6767/"), () => Secret),
                                                         work, new MemorySink(), options, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(40));

        options.BodyTimeoutFor(Init.Length).Should().BeLessThan(TimeSpan.FromSeconds(5.1), "a few KB: 5 s + its length at 512 KiB/s");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5 + 1.5),
                                          "the body's own bound (5 s + its length at 512 KiB/s, not the flat 60 s), no re-fetch from a node that went silent");
        result.Failure.Should().Be(RemoteChunkFailure.Unreachable, "the node is gone, not slow: its other chunks are given up too");
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        node.Calls(what == "init" ? $"GET /api/cluster/media-chunks/{work.ChunkId}/init" : $"GET /api/cluster/media-chunks/{work.ChunkId}/segments/3")
            .Should().Be(1, "not fetched again from a node that went silent");
        await EngineTestSupport.WaitUntilAsync(() => Deleted(node, work), "the DELETE still goes, in the background");
    }

    /******************************************************************
     *  A node that keeps producing below its speed past the chunk's old deadline is given up then; a stalled one is still the
     *  segment wait's
     ******************************************************************/

    /// <summary>
    ///     A node whose init is ready at once and whose segment <c>n</c> is ready once <paramref name="readyAt"/>(n) seconds of the test's clock
    ///     have passed (null: never — the node froze); each "not yet" long-poll moves that clock <paramref name="step"/> seconds (the long-poll:
    ///     1 s, or the production 5 s). Bounds as <c>RemoteChunkExecutor</c> sets them at a 250 s node segment wait: a 251 s stall wait, the
    ///     chunk's old deadline <paramref name="deadline"/> (null: none) and an 11 s stall at it (the default wait's bound). Returns
    ///     the result and when it came, on the test's clock.
    /// </summary>
    private static async Task<(RemoteChunkResult Result, double At, FakeNode Node, NodeChunkWork Work)> PacedAsync(Func<int, double?> readyAt, double? deadline,
                                                                                                                  int m = 12, double step = 1, double initAt = 0,
                                                                                                                  long frequency = ManualHoldTime.ProductionTimestampFrequency)
    {
        // The init may come late (ready once initAt seconds have passed, so a test sees the init counted), and the clock's timestamp
        // frequency is the caller's (the production 1e9 by default).
        var (client, node) = Client();
        var work = Work(k: 2, m: m);
        var time = new ManualHoldTime(frequency);
        time.Advance(1000);                                       // the clock does not start at 0: the chunk's own start is what counts
        node.Handler = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) return Task.FromResult(Json(HttpStatusCode.Accepted, new NodeChunkAccepted { ChunkId = work.ChunkId }));
            if (request.Method == HttpMethod.Delete) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (path.EndsWith("/init"))
            {
                if (time.Seconds - 1000 >= initAt - 1e-9) return Task.FromResult(File(Init));
                time.Advance(step);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (path.Contains("/segments/"))
            {
                var n = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                if (readyAt(n) is { } at && time.Seconds - 1000 >= at - 1e-9) return Task.FromResult(File(Body(n), n));
                time.Advance(step);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return Task.FromResult(Status(work.ChunkId, Completed));
        };
        var options = new RemoteChunkTransportOptions
        {
            RetryDelay = TimeSpan.FromMilliseconds(5), LongPoll = TimeSpan.FromSeconds(step), StallTimeout = TimeSpan.FromSeconds(251),
            SlowProducerDeadline = deadline is { } d ? TimeSpan.FromSeconds(d) : null, SlowProducerStall = TimeSpan.FromSeconds(11), Time = time,
        };
        var result = await RemoteChunkTransport.RunAsync(client, work, new MemorySink(), options, CancellationToken.None);
        return (result, time.Seconds - 1000, node, work);
    }

    [Theory]
    [InlineData(20.0)]  // a live cycle: the node's encoder stopped 19.5 s, running 0.5 s (a segment every ~20 s)
    [InlineData(40.0)]  // a node twice as slow
    public async Task A_node_still_producing_below_its_speed_at_the_chunks_old_deadline_is_given_up_then_not_at_the_raised_one(double gap)
    {
        // Growing the node's deadline by the whole raise of the wait (+240 s at 250 s) would let a node that keeps producing — every gap
        // shorter than the wait — keep its chunk, and a viewer behind it, to the chunk's end. Every one of its files waits longer than the
        // default wait's bound (11 s), so it goes at the check after its SECOND late file — 2 × gap: before the deadline at the 20 s
        // cycle (40 s, not 60), and as that file comes at the 40 s cycle (80 s; the stall at the deadline is the wait's, it may come back).
        var (result, at, node, work) = await PacedAsync(n => (n - 1) * gap, deadline: 60);
        result.Failure.Should().Be(RemoteChunkFailure.Overdue);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        result.Outcome.Error.Should().Contain("2 of the node's files each took more than 11 s").And.Contain("too slow");
        at.Should().BeApproximately(2 * gap, 1e-6, "at the check after its second late file");
        result.SegmentsFetched.Should().Be(2, "every segment made before the end is kept");
        Deleted(node, work).Should().BeTrue("the node's chunk is deleted");

        // Positive control (no old deadline): the slow node keeps the chunk to its end, 12 segments later — the rule is inert without it.
        var (late, end, _, _) = await PacedAsync(n => (n - 1) * gap, deadline: null);
        late.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        end.Should().BeApproximately(12 * gap, 1);
    }

    [Fact]
    public async Task A_frozen_node_is_still_ended_by_the_250_s_wait_past_the_old_deadline_and_a_node_on_time_never_meets_it()
    {
        // Frozen from the chunk's start (the transport ends it, at the wait): nothing is cut at the old deadline.
        var (frozen, at, _, _) = await PacedAsync(_ => null, deadline: 60);
        frozen.Failure.Should().Be(RemoteChunkFailure.Transport);
        frozen.Outcome.Error.Should().Contain("produced no segment 2 for 251 s");
        at.Should().BeApproximately(252, 1, "the wait, not the 60 s deadline");

        // Frozen mid-chunk, 20 s before the old deadline, after files that each came within the default wait's bound: still the wait's —
        // 251 s after its last segment. (A producer that makes a segment every 13.3 s, more than the 11 s bound, has two late files and is
        // cut as too slow at 27 s: asserted below.)
        var (stalled, when, _, _) = await PacedAsync(n => n <= 5 ? (n - 1) * 10.0 : null, deadline: 60);
        stalled.Failure.Should().Be(RemoteChunkFailure.Transport);
        stalled.Outcome.Error.Should().Contain("produced no segment 6 for 251 s");
        stalled.SegmentsFetched.Should().Be(4);
        when.Should().BeApproximately(40 + 252, 1);

        var (slowThenFrozen, cut, _, _) = await PacedAsync(n => n <= 4 ? (n - 1) * 13.3 : null, deadline: 60);
        slowThenFrozen.Failure.Should().Be(RemoteChunkFailure.Overdue, "two files 13.3 s apart: late, both");
        slowThenFrozen.SegmentsFetched.Should().Be(2);
        cut.Should().BeApproximately(27, 1e-6, "the check after the second late file (segment 3, seen at 27 s)");

        // A node that produces on time finishes long before its old deadline: untouched.
        var (healthy, done, _, _) = await PacedAsync(n => (n - 1) * 2.0, deadline: 60);
        healthy.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        healthy.Failure.Should().Be(RemoteChunkFailure.None);
        done.Should().BeApproximately(24, 1);
    }

    /******************************************************************
     *  The wait judged AS OF the old deadline, and two late files per
     *  chunk (no reset) — on the production long-poll, 5 s
     ******************************************************************/

    [Fact]
    public async Task A_bursty_slow_producer_is_cut_at_its_second_late_file_though_an_on_time_file_follows_each_late_one()
    {
        // The live slow producer delivers its files in bursts: a late file, then one at once. Counted without reset, the second late file
        // (segment 4 at 30 s) gives the chunk up at the next check — long before the 60 s deadline. A count that an on-time file reset (an
        // "in a row" count) never reaches two here: it would degenerate to the deadline rule (60 s).
        var (result, at, node, work) = await PacedAsync(n => 15.0 * ((n - 2) / 2 + 1), deadline: 60, step: 5);
        result.Failure.Should().Be(RemoteChunkFailure.Overdue);
        result.Outcome.Error.Should().Contain("2 of the node's files").And.Contain("too slow");
        at.Should().BeApproximately(30, 1e-6, "the check after segment 4, its second late file");
        result.SegmentsFetched.Should().Be(3, "segments 2, 3 (the on-time one of the burst) and 4 are kept");
        Deleted(node, work).Should().BeTrue();

        // Positive control: no old deadline (the default wait) — the same producer keeps its chunk to the end.
        var (kept, end, _, _) = await PacedAsync(n => 15.0 * ((n - 2) / 2 + 1), deadline: null, step: 5);
        kept.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        end.Should().BeApproximately(90, 1e-6);
    }

    [Fact]
    public async Task One_stall_then_full_speed_is_not_cut()
    {
        // One late file (a 40 s stall on segment 5), then the rest at once: the raised wait tolerates one such stall per chunk.
        var (result, at, _, _) = await PacedAsync(n => n <= 4 ? 0 : 40, deadline: 60, step: 5);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        result.Failure.Should().Be(RemoteChunkFailure.None);
        result.SegmentsFetched.Should().Be(12);
        at.Should().BeApproximately(40, 1e-6);
    }

    [Fact]
    public async Task A_node_frozen_from_the_start_on_the_5_s_long_poll_is_ended_by_the_250_s_wait()
    {
        // No file ever comes: no late file, and the wait at the deadline is a stall — the wait's, never "too slow".
        var (frozen, at, _, _) = await PacedAsync(_ => null, deadline: 60, step: 5);
        frozen.Failure.Should().Be(RemoteChunkFailure.Transport);
        frozen.Outcome.Error.Should().Contain("produced no segment 2 for 251 s").And.NotContain("too slow");
        at.Should().BeApproximately(255, 1e-6, "the first long-poll past the 251 s wait");
    }

    [Fact]
    public async Task A_file_under_the_bound_at_the_deadline_is_cut_at_the_first_check_after_it_though_the_wait_crossed_the_bound_by_then()
    {
        // On time (a segment every 5 s) to segment 12 at 50 s; segment 13 comes at 100 s. Checks fall 5 s apart (50, 55, 60, 65 …): at the
        // 60.5 s deadline segment 13 had waited 10.5 s — under the 11 s bound: still producing, not a stall. The first check after the
        // deadline (65 s) has seen it wait 15 s; judged as of the deadline it is cut there. Judged at the check (15 s ≥ 11 s: "a stall") it
        // would be cut a whole producer cycle later, as segment 13 came (100 s).
        var (result, at, node, work) = await PacedAsync(n => n <= 12 ? (n - 2) * 5.0 : 100, deadline: 60.5, m: 14, step: 5);
        result.Failure.Should().Be(RemoteChunkFailure.Overdue);
        result.Outcome.Error.Should().Contain("past its").And.Contain("deadline: too slow");
        at.Should().BeApproximately(65, 1e-6, "the first check after the deadline");
        result.SegmentsFetched.Should().Be(11, "segments 2 to 12; segment 13 is made elsewhere");
        Deleted(node, work).Should().BeTrue();

        // A wait that was already a stall AT the deadline stays the wait's: segment 13 (it had waited 10.5 s at a 60.5 s deadline — under the
        // bound; at a 61.5 s deadline it has waited 11.5 s — a stall) is kept, and the chunk ends as it comes (100 s), not at 65 s.
        var (stall, when, _, _) = await PacedAsync(n => n <= 12 ? (n - 2) * 5.0 : 100, deadline: 61.5, m: 14, step: 5);
        stall.Failure.Should().Be(RemoteChunkFailure.Overdue);
        when.Should().BeApproximately(100, 1e-6, "the stall at the deadline is the wait's; the chunk goes once its file comes");
        stall.SegmentsFetched.Should().Be(12);
    }

    /******************************************************************
     *  The as-of-deadline shift in the clock's own units and the late init counted exactly once
     ******************************************************************/

    [Theory]
    [InlineData(1_000_000_000L)]  // the production frequency on macOS and Linux (Stopwatch: nanoseconds)
    [InlineData(3_579_545L)]      // a frequency that is no power of ten (an ACPI PM timer's): the shift is converted, not scaled by luck
    public async Task The_as_of_deadline_shift_is_converted_to_the_clocks_timestamp_units(long frequency)
    {
        // RemoteChunkTransport.ThrowIfOverdue moves the poll's start by the time the check ran past the deadline — a TimeSpan — on a clock
        // that times in its own timestamp units. Converted with TimestampFrequency, a file under the bound at the deadline is cut at the first
        // check after it (65 s here). Unconverted (TimeSpan ticks added to timestamps: 100 times too small at 1e9), the wait is judged at the
        // check instead, taken for a stall, and the chunk is cut a whole producer cycle late, as its file comes (100 s). A test clock at
        // TimeSpan.TicksPerSecond would hide it: there the conversion is a factor of 1.
        var (result, at, _, _) = await PacedAsync(n => n <= 12 ? (n - 2) * 5.0 : 100, deadline: 60.5, m: 14, step: 5, frequency: frequency);
        result.Failure.Should().Be(RemoteChunkFailure.Overdue);
        result.Outcome.Error.Should().Contain("past its").And.Contain("deadline: too slow");
        at.Should().BeApproximately(65, 1e-6, $"judged as of the deadline at {frequency} timestamps per second: the first check after it");
        result.SegmentsFetched.Should().Be(11, "segments 2 to 12; segment 13 is made elsewhere");
    }

    [Fact]
    public async Task A_late_init_followed_by_segments_on_time_is_not_cut()
    {
        // The init came 15 s after the chunk was sent (more than the 11 s bound: one late file), then every segment within it. One late file
        // per chunk is tolerated at a raised wait: the chunk completes. A late init counted as two files would cut it at its first segment.
        var (result, at, _, _) = await PacedAsync(n => 15 + (n - 2) * 2.0, deadline: 60, step: 5, initAt: 15);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, "one late file (the init) is no slow producer");
        result.Failure.Should().Be(RemoteChunkFailure.None);
        result.SegmentsFetched.Should().Be(12);
        at.Should().BeLessThan(60, "it finished before the old deadline");
    }

    [Fact]
    public async Task A_late_init_then_one_late_segment_is_cut_at_the_check_after_that_segment_before_the_deadline()
    {
        // The init came at 15 s (late), segment 2 at once, segment 3 at 35 s (waited 20 s: late) — two late files, the init included: the
        // chunk is given up at the check after segment 3 (35 s), before the 60 s deadline, and segments 2 and 3 are kept. With the init not
        // counted, only one file is late: the chunk would run on to a third late file or the deadline.
        var (result, at, node, work) = await PacedAsync(n => n switch { 2 => 15.0, 3 => 35.0, _ => 35 + (n - 3) * 2.0 }, deadline: 60, step: 5, initAt: 15);
        result.Failure.Should().Be(RemoteChunkFailure.Overdue);
        result.Outcome.Error.Should().Contain("2 of the node's files each took more than 11 s").And.Contain("too slow");
        at.Should().BeApproximately(35, 1e-6, "the check after segment 3, the second late file with the init");
        result.SegmentsFetched.Should().Be(2, "segments 2 and 3 were delivered before the cut");
        Deleted(node, work).Should().BeTrue();
    }

    /// <summary> A handler that abandons the inner call when the request is cancelled (as a socket would). </summary>
    private sealed class Abandoning(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => base.SendAsync(request, cancellationToken).WaitAsync(cancellationToken);
    }
}
