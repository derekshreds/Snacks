using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.MediaServer.Realtime;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.MediaServer.Playback;
using Snacks.Tests.Pipeline;
using Xunit;
using static Snacks.Tests.MediaServer.Realtime.PlacementCluster;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The master's remote executor around the node chunk transport — against a scripted node. It holds a source lease for the
///     chunk's life, offers shared storage when the node may read it and otherwise a media-source token it revokes on every exit,
///     sends the rung as executed by the node's producer, ships a burn-in chunk's <c>.sup</c> made on the master, and maps every
///     node answer to what the scheduler and placement need (a failed node: produce elsewhere; 422: terminal; a shared-path
///     <c>source_changed</c> the master's own view contradicts: the node's mount). Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class RemoteChunkExecutorTests
{
    /// <summary> A real 64×36 H.264 init (the one the transport tests use). </summary>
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

    /// <summary> A scripted node: <see cref="Handler"/> answers by request; every request and posted work is recorded. </summary>
    private sealed class FakeNode : HttpMessageHandler
    {
        public ConcurrentQueue<string> Paths { get; } = new();
        public ConcurrentQueue<NodeChunkWork> Posted { get; } = new();
        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? Handler { get; set; }

        /// <summary> A handler that sees the request's cancellation (a hanging node that the client gives up on). </summary>
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Hanging { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Enqueue(request.Method.Method + " " + request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
                Posted.Enqueue((await request.Content!.ReadFromJsonAsync<NodeChunkWork>(NodeChunkWire.Json, cancellationToken))!);
            if (Hanging != null) return await Hanging(request, cancellationToken);
            return await Handler!(request);
        }
    }

    private sealed class MemorySink : ISegmentSink
    {
        public byte[]? InitBytes { get; private set; }
        public ConcurrentDictionary<int, byte[]> Segments { get; } = new();

        /// <summary> How often the executor reported the work sent. </summary>
        public int Dispatches;

        public void Dispatched() => Interlocked.Increment(ref Dispatches);

        public ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
        {
            InitBytes = init;
            return ValueTask.FromResult(InitWriteOutcome.Written);
        }

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await segment.WriteToAsync(buffer, cancellationToken);
            Segments[segment.Index] = buffer.ToArray();
        }
    }

    private sealed class FakeSubtitles(byte[] sup) : IBurnInSubtitleSource
    {
        public string? Written { get; private set; }

        public async Task<BurnInChunk> PrepareChunkAsync(PlaybackInput input, BurnInSubtitle subtitle, double from, double to, string directory, string name,
                                                         CancellationToken cancellationToken)
        {
            Written = Path.Combine(directory, name + ".sup");
            await File.WriteAllBytesAsync(Written, sup, cancellationToken);
            return new BurnInChunk(Written, from - 1);
        }
    }

    private static byte[] Body(int n) => Enumerable.Range(0, 900 + n).Select(i => (byte)(i * 11 + n)).ToArray();

    private static HttpResponseMessage FileOf(byte[] bytes, int? segment = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentLength = bytes.Length;
        response.Headers.Add(NodeChunkHeaders.ContentSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        if (segment is { } n)
            response.Headers.Add(NodeChunkHeaders.SegmentInfo, NodeChunkWire.SegmentInfoHeader(new SplitSegmentInfo(n, bytes.Length, 96, 4.0 * n, 4, 4.0 * n, true, 50, 360_000L * n)));
        else
            response.Headers.Add(NodeChunkHeaders.InitHash, PlaybackScheduler.ContentHash(bytes));
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body, options: NodeChunkWire.Json) };

    /// <summary> A healthy node answering everything, with <paramref name="status"/> as the chunk's final outcome. </summary>
    private static Func<HttpRequestMessage, Task<HttpResponseMessage>> Healthy(NodeChunkOutcomeDto? status = null)
        => request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) return Task.FromResult(Json(HttpStatusCode.Accepted, new NodeChunkAccepted { ChunkId = "x" }));
            if (request.Method == HttpMethod.Delete) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (path.EndsWith("/init", StringComparison.Ordinal)) return Task.FromResult(FileOf(Init));
            if (path.Contains("/segments/", StringComparison.Ordinal))
            {
                var n = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                return Task.FromResult(FileOf(Body(n), n));
            }
            return Task.FromResult(Json(HttpStatusCode.OK, new NodeChunkStatusDto { ChunkId = "x", State = "ended",
                                                                                 Outcome = status ?? new NodeChunkOutcomeDto { Kind = "completed", ExitCode = 0, ElapsedMilliseconds = 500 } }));
        };

    /// <summary> Everything one test needs: a source under the work dir, its library row, tokens, a cluster with one node. </summary>
    private sealed class Rig : IDisposable
    {
        public Rig(bool shared = false, IBurnInSubtitleSource? subtitles = null, bool burnIn = false, RemoteChunkExecutorOptions? options = null,
                   Microsoft.Extensions.Logging.ILogger? logger = null)
        {
            Work = new TempWorkDir();
            var folder = Path.Combine(Work.Path, "uploads", "media");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "synthetic-remote.mkv");
            File.WriteAllBytes(path, Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray());
            var info = new FileInfo(path);
            Input = new PlaybackInput(new SourceVersion(41, info.Length, info.LastWriteTimeUtc.Ticks), path);
            Catalog.Add(Input, folder);
            Tokens = new ClusterMediaSourceTokens(Catalog, new FileService(), new MediaSourceTokenOptions());
            Cluster = new PlacementCluster(Work.Path) { LocalEnabled = false };
            if (shared)
            {
                var config = Cluster.Host.Config;
                config.SharedStorageEnabled = true;
                Cluster.Host.Apply(config);
            }
            Cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)]);
            var rung = Rung1080() with { BurnIn = burnIn ? new BurnInSubtitle { Id = "e3", StreamIndex = 3 } : null };
            Rendition = RenditionDescriptor.ForTranscode(Input, PlacementCluster.Plan(), rung, "ffmpeg synthetic", open: true);
            var id = ChunkWork.NewId();
            var placement = Cluster.Place(Rendition, 0, 3, id: id).Placement!;
            Work0 = new ChunkWork { Id = id, Primary = Rendition, Start = 0, End = 3, Placement = placement };
            Options = options ?? new RemoteChunkExecutorOptions();
            Options.Transport = new RemoteChunkTransportOptions { RetryDelay = TimeSpan.FromMilliseconds(5) };
            Executor = new RemoteChunkExecutor(new ClusterPlaybackHttp(Cluster.Host, Node), Tokens, null, Cluster.Placement, Options,
                                               logger, subtitles, Path.Combine(Work.Path, "tmp"));
        }

        public TempWorkDir Work { get; }
        public PlaybackInput Input { get; }
        public FakeMediaSourceCatalog Catalog { get; } = new();
        public ClusterMediaSourceTokens Tokens { get; }
        public PlacementCluster Cluster { get; }
        public RenditionDescriptor Rendition { get; }
        public ChunkWork Work0 { get; }
        public FakeNode Node { get; } = new();
        public RemoteChunkExecutor Executor { get; }
        public RemoteChunkExecutorOptions Options { get; }
        public MemorySink Sink { get; } = new();

        public Task<ChunkOutcome> RunAsync(CancellationToken cancellationToken = default) => Executor.ExecuteAsync(Work0, Sink, cancellationToken);

        public void Dispose() => Work.Dispose();
    }

    [Fact]
    public async Task A_token_chunk_sends_the_rung_as_executed_streams_every_segment_and_revokes_its_token()
    {
        using var rig = new Rig();
        var tokensDuring = -1;
        var healthy = Healthy();
        rig.Node.Handler = request =>
        {
            if (request.Method == HttpMethod.Post) tokensDuring = rig.Tokens.Count;
            return healthy(request);
        };

        var outcome = await rig.RunAsync();

        outcome.Kind.Should().Be(ChunkOutcomeKind.Completed);
        outcome.RetryElsewhere.Should().BeFalse();
        rig.Sink.InitBytes.Should().Equal(Init);
        rig.Sink.Segments.Keys.Should().BeEquivalentTo([0, 1, 2]);
        var wire = rig.Node.Posted.Single();
        wire.ChunkId.Should().Be(rig.Work0.Id);
        wire.Spec.Encoder.Should().Be(PlaybackEncoders.Libx264, "the node's producer runs the rung (the session decided VideoToolbox)");
        wire.SpecCanonical.Should().Contain("|libx264|").And.Contain("|bf3|", "B-frames follow the executing encoder");
        wire.Producer.Should().BeEquivalentTo(new NodeChunkProducer { SignatureId = "sig-libx264", Encoder = PlaybackEncoders.Libx264, DeviceId = "cpu" });
        wire.Source.SharedPath.Should().BeNull("shared storage is off");
        NodeChunkWire.IsTokenShape(wire.Source.MediaSourceToken).Should().BeTrue();
        wire.DeadlineSeconds.Should().BeInRange(61, 3600);
        tokensDuring.Should().Be(1, "the token lives while the chunk runs");
        rig.Tokens.Count.Should().Be(0, "and is revoked when it ends");
        rig.Node.Paths.Should().Contain("DELETE /api/cluster/media-chunks/" + rig.Work0.Id, "the node's copy is deleted at once");
        rig.Rendition.Key.Should().Be(rig.Work0.Primary.Key, "the rendition's key stays the declared one");
    }

    [Fact]
    public async Task A_node_that_may_read_shared_storage_gets_the_masters_path_and_no_token()
    {
        using var rig = new Rig(shared: true);
        rig.Work0.Placement!.SharedPath.Should().BeTrue();
        rig.Node.Handler = Healthy();
        (await rig.RunAsync()).Kind.Should().Be(ChunkOutcomeKind.Completed);
        var wire = rig.Node.Posted.Single();
        wire.Source.SharedPath.Should().Be(rig.Input.Path);
        wire.Source.MediaSourceToken.Should().BeNull();
        rig.Catalog.Lookups.Should().Be(0, "no token was issued");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, NodeChunkErrors.Busy, "busy")]
    [InlineData(HttpStatusCode.Conflict, NodeChunkErrors.Incompatible, "incompatible")]
    [InlineData(HttpStatusCode.Conflict, NodeChunkErrors.SignatureMismatch, "signature")]
    [InlineData(HttpStatusCode.Conflict, NodeChunkErrors.Unsupported, "unsupported")]
    [InlineData(HttpStatusCode.Conflict, NodeChunkErrors.SourceUnavailable, "source")]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized", "failed")]
    public async Task A_refused_chunk_is_produced_elsewhere_and_placement_learns_why(HttpStatusCode status, string error, string learned)
    {
        using var rig = new Rig();
        rig.Node.Handler = request => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(status, new NodeChunkErrorBody { Error = error, Detail = "synthetic", Reason = error == NodeChunkErrors.Busy ? NodeChunkBusyReasons.Device : null })
            : new HttpResponseMessage(HttpStatusCode.NoContent));

        var outcome = await rig.RunAsync();

        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue("the node, not the segments, failed");
        rig.Tokens.Count.Should().Be(0);
        rig.Cluster.Placement.Release(rig.Work0.Placement!);
        var next = rig.Cluster.Place(rig.Rendition).Placement;
        switch (learned)
        {
            case "busy":
                next.Should().BeNull("its device waits 2 s");
                rig.Cluster.Now += TimeSpan.FromSeconds(3);
                rig.Cluster.Place(rig.Rendition).Placement.Should().NotBeNull();
                break;
            case "failed":
                rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
                next.Should().BeNull();
                break;
            default:
                next.Should().BeNull("ruled out until the node advertises anew");
                rig.Cluster.Now += TimeSpan.FromSeconds(31);
                rig.Cluster.Heartbeat("node-a");
                rig.Cluster.Place(rig.Rendition).Placement.Should().BeNull("not a cool-down: it holds");
                break;
        }
    }

    [Fact]
    public async Task A_node_that_stops_answering_is_cooled_down_and_its_chunk_is_produced_elsewhere()
    {
        using var rig = new Rig();
        var healthy = Healthy();
        rig.Node.Handler = request => request.RequestUri!.AbsolutePath.Contains("/segments/1", StringComparison.Ordinal)
            ? throw new HttpRequestException("synthetic: connection refused", null, HttpStatusCode.ServiceUnavailable)
            : healthy(request);

        var outcome = await rig.RunAsync();

        outcome.RetryElsewhere.Should().BeTrue();
        rig.Sink.Segments.Keys.Should().BeEquivalentTo([0], "what arrived stays");
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        rig.Tokens.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_unanswered_submit_is_an_unreachable_node_whose_other_chunks_are_given_up_at_once()
    {
        // A POST the node never answers is NodeUnreachable, like an unanswered pull — not NodeFailed ("refused the chunk"), which
        // would leave the node's other running chunks each waiting out their own stall bound.
        using var rig = new Rig();
        var healthy = Healthy();
        rig.Node.Handler = request => request.Method == HttpMethod.Post
            ? throw new HttpRequestException("synthetic: connection refused", null, HttpStatusCode.ServiceUnavailable)
            : healthy(request);
        var sibling = rig.Cluster.Placement.NodeLossToken("node-a");

        var outcome = await rig.RunAsync();

        outcome.RetryElsewhere.Should().BeTrue();
        outcome.Error.Should().Contain(RemoteChunkTransport.NoAnswer);
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        sibling.IsCancellationRequested.Should().BeTrue("the node's other running chunks wait on the same node that does not answer");
    }

    [Fact]
    public async Task A_shared_path_the_node_reads_as_another_version_is_its_mount_not_a_changed_file()
    {
        using var rig = new Rig(shared: true);
        rig.Node.Handler = request => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Conflict, new NodeChunkErrorBody { Error = NodeChunkErrors.SourceChanged, Detail = "synthetic" })
            : new HttpResponseMessage(HttpStatusCode.NoContent));

        var outcome = await rig.RunAsync();

        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed, "the master's own view is unchanged: no session may end for it");
        outcome.RetryElsewhere.Should().BeTrue();
        rig.Cluster.Placement.Release(rig.Work0.Placement!);
        rig.Cluster.Place(rig.Rendition).Placement!.SharedPath.Should().BeFalse("that node gets a token from now on");
    }

    [Fact]
    public async Task A_source_changed_through_the_token_route_ends_the_rendition_and_422_is_terminal()
    {
        using (var rig = new Rig())
        {
            rig.Node.Handler = request =>
            {
                // The file is replaced on the master between the token's issue and the node's pre-flight: its HEAD is answered 409.
                if (request.Method == HttpMethod.Post) File.AppendAllText(rig.Input.Path, "replaced");
                return Task.FromResult(request.Method == HttpMethod.Post
                    ? Json(HttpStatusCode.Conflict, new NodeChunkErrorBody { Error = NodeChunkErrors.SourceChanged, Detail = "synthetic" })
                    : new HttpResponseMessage(HttpStatusCode.NoContent));
            };
            var changed = await rig.RunAsync();
            changed.Kind.Should().Be(ChunkOutcomeKind.SourceChanged, "the master's own media source said so");
            changed.RetryElsewhere.Should().BeFalse();
        }
        using (var rig = new Rig())
        {
            rig.Node.Handler = request => Task.FromResult(request.Method == HttpMethod.Post
                ? Json(HttpStatusCode.UnprocessableEntity, new NodeChunkErrorBody { Error = NodeChunkErrors.Unavailable, Detail = "synthetic" })
                : new HttpResponseMessage(HttpStatusCode.NoContent));
            var unavailable = await rig.RunAsync();
            unavailable.Kind.Should().Be(ChunkOutcomeKind.Unavailable, "the subtitle can never be burned in: no retry anywhere");
            unavailable.RetryElsewhere.Should().BeFalse();
            rig.Cluster.Placement.CoolingDown("node-a").Should().BeFalse();
        }
    }

    /******************************************************************
     *  Source changes, rung misses and lost nodes
     ******************************************************************/

    [Fact]
    public async Task A_token_source_change_the_master_does_not_see_is_that_nodes_route_not_a_changed_file()
    {
        using var rig = new Rig();
        rig.Node.Handler = request => Task.FromResult(request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Conflict, new NodeChunkErrorBody { Error = NodeChunkErrors.SourceChanged, Detail = "synthetic: a proxy dropped the length" })
            : new HttpResponseMessage(HttpStatusCode.NoContent));

        var outcome = await rig.RunAsync();

        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed, "the file is unchanged here: no session of it may end");
        outcome.RetryElsewhere.Should().BeTrue();
        rig.Cluster.Placement.Release(rig.Work0.Placement!);
        rig.Cluster.Place(rig.Rendition).Placement.Should().BeNull("that node cannot read tokens and is offered no shared storage");
    }

    [Fact]
    public async Task A_file_replaced_while_the_node_read_it_is_a_source_change_not_a_node_failure()
    {
        using var rig = new Rig();
        var healthy = Healthy(new NodeChunkOutcomeDto { Kind = "failed", Error = "ProducerFailed: the producer did not complete the run: Input/output error", ExitCode = 1,
                                                        ElapsedMilliseconds = 300 });
        rig.Node.Handler = request =>
        {
            // The master's media source answered the node's ffmpeg 409 mid-run (the file was replaced); the node only saw I/O errors.
            if (request.RequestUri!.AbsolutePath.Contains("/segments/2", StringComparison.Ordinal))
            {
                File.AppendAllText(rig.Input.Path, "replaced");
                return Task.FromResult(Json(HttpStatusCode.Conflict, new NodeChunkErrorBody
                {
                    Error = NodeChunkErrors.Failed, Outcome = new NodeChunkOutcomeDto { Kind = "failed", Error = "ProducerFailed: Input/output error", ExitCode = 1 },
                }));
            }
            return healthy(request);
        };

        var outcome = await rig.RunAsync();

        outcome.Kind.Should().Be(ChunkOutcomeKind.SourceChanged, "the master's own view says why the node's run failed");
        outcome.RetryElsewhere.Should().BeFalse();
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeFalse("the node did nothing wrong");
    }

    [Fact]
    public async Task A_one_segment_chunk_that_still_misses_its_forced_idr_keeps_that_producer_off_the_rung()
    {
        using var rig = new Rig();
        rig.Cluster.Placement.Release(rig.Work0.Placement!);
        var id = ChunkWork.NewId();
        var single = new ChunkWork { Id = id, Primary = rig.Rendition, Start = 5, End = 6, Placement = rig.Cluster.Place(rig.Rendition, 5, 6, id: id).Placement! };
        single.Placement!.Remote.Should().BeTrue();
        rig.Node.Handler = Healthy(new NodeChunkOutcomeDto
        {
            Kind = "failed", Error = "MissingSyncSample: segment 5", ExitCode = 0, ElapsedMilliseconds = 200,
            Issues = [new NodeChunkIssueDto { Kind = nameof(SplitterIssueKind.MissingSyncSample), Message = "segment 5 does not start on a sync sample", Segment = 5 }],
        });

        var outcome = await rig.Executor.ExecuteAsync(single, rig.Sink, CancellationToken.None);

        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue("no shorter chunk exists for it: the segment is produced elsewhere, uncounted");
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeFalse("the node works; its encoder cannot make this rung");
        rig.Cluster.Placement.Release(single.Placement!);
        rig.Cluster.Place(rig.Rendition, 5, 6).Placement.Should().BeNull("that (node, encoder, pipeline) is off the rung for a while");

        // For a while only — the node's advertisement does not change while it runs, and the miss may be the source's.
        rig.Cluster.Now += TimeSpan.FromMinutes(9);
        rig.Cluster.Heartbeat("node-a");
        rig.Cluster.Place(rig.Rendition, 5, 6).Placement.Should().BeNull("still within the 10 min");
        rig.Cluster.Now += TimeSpan.FromMinutes(2);
        rig.Cluster.Heartbeat("node-a");
        rig.Cluster.Place(rig.Rendition, 5, 6).Placement!.NodeId.Should().Be("node-a", "the lesson expired: the producer is tried again");
    }

    [Fact]
    public async Task A_sup_too_large_for_a_node_makes_those_segments_this_hosts()
    {
        var sup = new byte[NodeChunkLimits.MaxSupBytes + 1];
        sup[0] = (byte)'P';
        sup[1] = (byte)'G';
        using var rig = new Rig(subtitles: new FakeSubtitles(sup), burnIn: true);
        rig.Node.Handler = Healthy();

        var outcome = await rig.RunAsync();

        outcome.RetryElsewhere.Should().BeTrue();
        rig.Node.Posted.Should().BeEmpty("nothing was sent");
        rig.Cluster.Placement.Release(rig.Work0.Placement!);
        rig.Cluster.Place(rig.Rendition, 6, 9).Placement!.Remote.Should().BeTrue("elsewhere the idle node still takes chunks");
        rig.Cluster.LocalEnabled = true;
        rig.Cluster.Place(rig.Rendition, 0, 3).Placement!.Remote.Should().BeFalse("those segments are burned in here, not sent to another node");
        rig.Cluster.LocalEnabled = false;                          // this host's GPU would come before the node's CPU
        rig.Cluster.Place(rig.Rendition, 0, 3).Placement.Should().BeNull("those segments are kept off the node");
        rig.Cluster.Now += TimeSpan.FromMinutes(11);
        rig.Cluster.Heartbeat("node-a");
        rig.Cluster.Place(rig.Rendition, 0, 3).Placement!.Remote.Should().BeTrue("the hint expires");
    }

    [Fact]
    public async Task A_running_chunk_is_given_up_at_once_when_its_node_is_found_lost()
    {
        using var rig = new Rig();
        var healthy = Healthy();
        var polled = new TaskCompletionSource();
        rig.Node.Hanging = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/segments/1", StringComparison.Ordinal))
            {
                polled.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);              // the node hangs (powered off, a frozen process)
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request);
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var run = rig.RunAsync();
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Cluster.Placement.NodeLost("node-a");

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "not after a long-poll bound");
        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue("its missing segments are produced elsewhere at once");
        rig.Sink.Segments.Keys.Should().BeEquivalentTo([0], "what arrived stays");
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        rig.Tokens.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_node_that_goes_silent_mid_chunk_is_given_up_within_its_long_poll_and_its_other_chunks_with_it()
    {
        using var rig = new Rig();
        var healthy = Healthy();
        rig.Node.Hanging = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/segments/1", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);              // black hole: no answer, no reset
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request);
        };
        var sibling = rig.Cluster.Placement.NodeLossToken("node-a");
        var executor = new RemoteChunkExecutor(new ClusterPlaybackHttp(rig.Cluster.Host, rig.Node), rig.Tokens, null, rig.Cluster.Placement,
                                               new RemoteChunkExecutorOptions { Transport = new RemoteChunkTransportOptions { LongPoll = TimeSpan.FromSeconds(1), RetryDelay = TimeSpan.FromMilliseconds(5) } },
                                               (Microsoft.Extensions.Logging.ILogger?)null);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var outcome = await executor.ExecuteAsync(rig.Work0, rig.Sink, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));

        NodeChunkClient.HeaderMargin.Should().Be(TimeSpan.FromSeconds(3));
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1 + 3 + 2),
                                          "one 1 s long-poll + its 3 s header margin, no retry of a timed-out call and no wait for the DELETE");
        outcome.RetryElsewhere.Should().BeTrue();
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        sibling.IsCancellationRequested.Should().BeTrue("the node's other running chunks wait on the same silent node: given up too");
    }

    /******************************************************************
     *  A chunk given up with its node
     ******************************************************************/

    [Theory]
    [InlineData("lost")]
    [InlineData("unreachable")]
    public async Task A_chunk_given_up_with_its_node_does_not_wait_for_that_nodes_delete(string trigger)
    {
        using var rig = new Rig();
        var healthy = Healthy();
        var polled = new TaskCompletionSource();
        rig.Node.Hanging = async (request, ct) =>
        {
            // A black hole from segment 1 on: neither the long-poll nor the final DELETE gets an answer, and nothing resets.
            if (request.RequestUri!.AbsolutePath.Contains("/segments/1", StringComparison.Ordinal) || request.Method == HttpMethod.Delete)
            {
                if (request.Method != HttpMethod.Delete) polled.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request);
        };
        var run = rig.RunAsync();
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (trigger == "lost") rig.Cluster.Placement.NodeLost("node-a");                      // the directory found it lost
        else
        {
            // Another chunk on the same node got no answer: its verdict gives up this one too (Interpret → Report).
            var sibling = rig.Cluster.Place(rig.Rendition, 6, 9).Placement!;
            sibling.NodeId.Should().Be("node-a");
            rig.Cluster.Placement.Report(sibling, RemoteChunkVerdict.NodeUnreachable);
        }

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));
        var elapsed = clock.Elapsed;

        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "not after the 5 s DELETE bound against a node that does not answer");
        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue("its missing segments are produced elsewhere at once");
        rig.Tokens.Count.Should().Be(0, "its token is revoked at once");
        await EngineTestSupport.WaitUntilAsync(() => rig.Node.Paths.Contains("DELETE /api/cluster/media-chunks/" + rig.Work0.Id),
                                               "the DELETE still goes, in the background (the node's TTL covers it if it never arrives)");
    }

    [Fact]
    public async Task The_masters_own_stop_still_waits_for_the_nodes_delete()
    {
        // The ledger row goes as soon as the outcome is back: a healthy node must have freed its device slot by then, or the next
        // chunk placed there (after a seek, a preemption) would be refused busy.
        using var rig = new Rig();
        using var cancel = new CancellationTokenSource();
        var healthy = Healthy();
        var deleted = 0;
        rig.Node.Handler = async request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/segments/1", StringComparison.Ordinal))
            {
                cancel.Cancel();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Delete)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400));
                Interlocked.Exchange(ref deleted, 1);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request);
        };

        var outcome = await rig.RunAsync(cancel.Token);

        outcome.Kind.Should().Be(ChunkOutcomeKind.Stopped);
        Volatile.Read(ref deleted).Should().Be(1, "the node answered the DELETE before the outcome went back");
    }

    [Fact]
    public async Task A_chunk_stopped_while_its_POST_is_unanswered_is_still_deleted_on_its_node_in_the_background()
    {
        // The POST may have reached the node (its answer is what is missing): without a DELETE its chunk would run on there unasked.
        using var rig = new Rig();
        using var cancel = new CancellationTokenSource();
        var posted = new TaskCompletionSource();
        rig.Node.Hanging = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                return Json(HttpStatusCode.Accepted, new NodeChunkAccepted { ChunkId = "x" });
            }
            if (request.Method == HttpMethod.Delete)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);                // a slow DELETE: the outcome does not wait for it
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };
        var run = rig.RunAsync(cancel.Token);
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        cancel.Cancel();

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(10));

        outcome.Kind.Should().Be(ChunkOutcomeKind.Stopped);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "the answer of a POST that never came says nothing about the node: no wait on its DELETE");
        rig.Tokens.Count.Should().Be(0);
        await EngineTestSupport.WaitUntilAsync(() => rig.Node.Paths.Contains("DELETE /api/cluster/media-chunks/" + rig.Work0.Id),
                                               "the DELETE goes in the background");
    }

    [Fact]
    public async Task A_chunk_the_scheduler_gives_up_ends_at_once_cools_its_node_and_is_made_elsewhere_without_waiting_for_the_nodes_delete()
    {
        // Through the engine's own dispatcher (the production wrapper): the give-up must reach the node executor, and the work must be
        // reported sent before the node is asked for anything.
        var logs = new CapturingLoggerProvider();
        using var rig = new Rig(logger: logs.CreateLogger("cluster-playback"));
        var polled = new TaskCompletionSource();
        var healthy = Healthy();
        rig.Node.Hanging = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);                // a slow DELETE: the outcome does not wait for it
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/init", StringComparison.Ordinal))
            {
                polled.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(60), ct);               // the node never answers its long-poll (frozen)
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request);
        };
        var executor = new PlacedChunkExecutor(new FakeChunkExecutor(), rig.Executor);
        var run = executor.ExecuteAsync(rig.Work0, rig.Sink, null, CancellationToken.None);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Volatile.Read(ref rig.Sink.Dispatches).Should().Be(1, "the work was reported sent once, before the node was polled");
        var others = rig.Cluster.Placement.NodeLossToken("node-a");                // the node's other running chunks
        var clock = System.Diagnostics.Stopwatch.StartNew();

        executor.GiveUp(rig.Work0, TimeSpan.FromSeconds(3.2));
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(10));

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(0.5), "neither the long-poll nor the node's DELETE is waited for");
        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue("its missing segments are made elsewhere at once");
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue("placement learns that the node stalled");
        others.IsCancellationRequested.Should().BeFalse("only this chunk is given up: the node's other chunks run on");
        logs.Lines.Should().Contain(l => l.StartsWith("Information ", StringComparison.Ordinal) && l.Contains(rig.Work0.Id, StringComparison.Ordinal)
                                         && l.Contains("given up: nothing from it for 3.2 s while a viewer waited", StringComparison.Ordinal),
                                    "the cause is logged at Information");
        rig.Tokens.Count.Should().Be(0, "its token is revoked at once");
        await EngineTestSupport.WaitUntilAsync(() => rig.Node.Paths.Contains("DELETE /api/cluster/media-chunks/" + rig.Work0.Id),
                                               "the DELETE goes in the background");
        executor.GiveUp(rig.Work0, TimeSpan.FromSeconds(1));                  // after the end: nothing to give up, nothing thrown
        rig.Cluster.Now += TimeSpan.FromSeconds(14.9);
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        rig.Cluster.Now += TimeSpan.FromSeconds(0.2);
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeFalse("a stalled node cools 15 s, not a failed node's 30 s");
    }

    [Fact]
    public async Task A_producer_failure_the_node_reports_stays_the_producers_for_the_scheduler()
    {
        using var rig = new Rig();
        rig.Node.Handler = Healthy(new NodeChunkOutcomeDto
        {
            Kind = "failed", Error = "MissingSyncSample: segment 1", ExitCode = 0, ElapsedMilliseconds = 400,
            Issues = [new NodeChunkIssueDto { Kind = nameof(SplitterIssueKind.MissingSyncSample), Message = "segment 1 does not start on a sync sample", Segment = 1 }],
        });

        var outcome = await rig.RunAsync();

        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeFalse("a missed forced IDR is the producer's: the scheduler downgrades it");
        outcome.Issues.Should().Contain(i => i.Kind == SplitterIssueKind.MissingSyncSample);
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeFalse();
    }

    [Fact]
    public async Task A_burn_in_chunk_ships_the_sup_made_on_the_master_and_removes_it()
    {
        var sup = Enumerable.Range(0, 300).Select(i => (byte)(i * 3)).ToArray();
        sup[0] = (byte)'P';
        sup[1] = (byte)'G';
        var subtitles = new FakeSubtitles(sup);
        using var rig = new Rig(subtitles: subtitles, burnIn: true);
        rig.Node.Handler = Healthy();

        (await rig.RunAsync()).Kind.Should().Be(ChunkOutcomeKind.Completed);

        var wire = rig.Node.Posted.Single();
        Convert.FromBase64String(wire.BurnIn!.SupBase64).Should().Equal(sup);
        wire.BurnIn.OffsetSeconds.Should().Be(-1, "the chunk's own offset (its first boundary − 1 here)");
        wire.Spec.BurnIn!.Id.Should().Be("e3");
        File.Exists(subtitles.Written!).Should().BeFalse("the master's chunk file is deleted once sent");
    }

    [Fact]
    public async Task A_source_replaced_on_the_master_never_reaches_a_node_and_the_lease_is_held_while_the_chunk_runs()
    {
        using var ctx = new MediaServerTestContext();
        var settings = ctx.Settings.Current.Clone();
        settings.Enabled = true;
        ctx.Settings.Save(settings);
        await ctx.Feature.InitializeAsync();
        var leases = new PlaybackLeaseRegistry(ctx.Settings, ctx.Feature);
        using var rig = new Rig();
        var executor = new RemoteChunkExecutor(new ClusterPlaybackHttp(rig.Cluster.Host, rig.Node), rig.Tokens, leases, rig.Cluster.Placement,
                                               new RemoteChunkExecutorOptions(), (Microsoft.Extensions.Logging.ILogger?)null);
        var leased = false;
        var healthy = Healthy();
        rig.Node.Handler = request =>
        {
            if (request.Method == HttpMethod.Post) leased = leases.IsLeased(rig.Input.Path);
            return healthy(request);
        };
        (await executor.ExecuteAsync(rig.Work0, rig.Sink, CancellationToken.None)).Kind.Should().Be(ChunkOutcomeKind.Completed);
        leased.Should().BeTrue("the transcoder must not replace the file while a node reads it");
        leases.IsLeased(rig.Input.Path).Should().BeFalse("released when the chunk ends");

        File.AppendAllText(rig.Input.Path, "replaced");
        var posts = rig.Node.Posted.Count;
        (await executor.ExecuteAsync(rig.Work0, rig.Sink, CancellationToken.None)).Kind.Should().Be(ChunkOutcomeKind.SourceChanged);
        rig.Node.Posted.Count.Should().Be(posts, "nothing was sent");
        rig.Tokens.Count.Should().Be(0);
    }

    [Fact]
    public async Task The_masters_cancellation_stops_the_chunk_deletes_it_and_revokes_its_token()
    {
        using var rig = new Rig();
        using var cancel = new CancellationTokenSource();
        var healthy = Healthy();
        rig.Node.Handler = async request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/segments/1", StringComparison.Ordinal))
            {
                cancel.Cancel();
                await Task.Delay(Timeout.Infinite, cancel.Token).ContinueWith(_ => { });
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return await healthy(request);
        };
        var outcome = await rig.RunAsync(cancel.Token);
        outcome.Kind.Should().Be(ChunkOutcomeKind.Stopped);
        outcome.RetryElsewhere.Should().BeFalse("the master stopped it on purpose");
        rig.Tokens.Count.Should().Be(0);
        rig.Node.Paths.Should().Contain("DELETE /api/cluster/media-chunks/" + rig.Work0.Id);
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeFalse();
    }

    // A raised segment wait grows the node's deadline: at ~4 × its expected time + 60 s alone, a node chunk stalled at a 250 s
    // segment wait would be handed elsewhere at that deadline, long before the wait ended.

    [Fact]
    public async Task The_node_deadline_is_unchanged_at_the_default_wait_and_outlasts_a_250_s_wait()
    {
        using (var rig = new Rig())
        {
            rig.Node.Handler = Healthy();
            (await rig.RunAsync()).Kind.Should().Be(ChunkOutcomeKind.Completed);
            var expected = RemoteChunkExecutor.ExpectedSeconds(rig.Work0, rig.Work0.Placement!);
            rig.Node.Posted.Single().DeadlineSeconds.Should().Be((int)Math.Ceiling(Math.Min(3600, expected * 4 + 60)), "the default wait leaves the deadline as it was");
        }
        using (var rig = new Rig(options: new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(250) }))
        {
            rig.Node.Handler = Healthy();
            (await rig.RunAsync()).Kind.Should().Be(ChunkOutcomeKind.Completed);
            var expected = RemoteChunkExecutor.ExpectedSeconds(rig.Work0, rig.Work0.Placement!);
            var bound = RemoteChunkExecutor.StallBound(rig.Options, rig.Work0, rig.Work0.Placement!).TotalSeconds;
            var deadline = rig.Node.Posted.Single().DeadlineSeconds;
            deadline.Should().Be((int)Math.Ceiling(expected * 4 + 60 + 240), "the wait's 240 s above its default are added to the deadline too");
            deadline.Should().BeGreaterThan((int)Math.Ceiling(bound) + 49, "the node must not give the chunk up before the 250 s wait ends");
        }
    }

    [Fact]
    public void Across_the_whole_wait_range_the_node_deadline_outlasts_the_stall_bound()
    {
        using var rig = new Rig();
        var placement = rig.Work0.Placement!;
        for (var margin = 5; margin <= 300; margin += 5)
        {
            var options = new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(margin) };
            var gap = RemoteChunkExecutor.Deadline(options, rig.Work0, placement) - RemoteChunkExecutor.StallBound(options, rig.Work0, placement);
            gap.TotalSeconds.Should().BeGreaterThanOrEqualTo(50, $"a {margin} s wait");
        }
    }

    [Fact]
    public void The_scheduler_is_given_the_very_bound_the_transport_applies_for_a_node_chunk_and_none_for_this_hosts()
    {
        using var rig = new Rig(options: new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(250) });
        var expected = RemoteChunkExecutor.StallBound(rig.Options, rig.Work0, rig.Work0.Placement!);
        rig.Executor.StallBoundFor(rig.Work0).Should().Be(expected);
        var placed = new PlacedChunkExecutor(new FakeChunkExecutor(), rig.Executor);
        placed.StallBoundFor(rig.Work0).Should().Be(expected, "a chunk sent to a node: the node executor's own bound");
        var local = rig.Work0 with { Placement = rig.Work0.Placement! with { NodeId = null, NodeBaseUrl = null } };
        local.Placement!.Remote.Should().BeFalse();
        placed.StallBoundFor(local).Should().BeNull("this host's chunk: no node bound");
        rig.Executor.StallBoundFor(local).Should().BeNull();
    }

    // The node's deadline grows by the whole raise of the wait, so a node that kept producing below its speed could hold its chunk up to
    // that much longer. The master gives such a chunk up at the deadline it had before the raise; the grown one is the node's backstop.

    [Fact]
    public void The_master_keeps_the_old_deadline_only_where_a_raised_wait_grew_the_nodes()
    {
        using var rig = new Rig();
        var placement = rig.Work0.Placement!;
        var expected = RemoteChunkExecutor.ExpectedSeconds(rig.Work0, placement);
        foreach (var margin in new[] { 5, 10 })
            RemoteChunkExecutor.SlowProducerBound(new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(margin) }, rig.Work0, placement)
                               .Should().BeNull($"a {margin} s wait leaves the node's deadline as it was: the node's is the bound");
        var raised = new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(250) };
        var bound = RemoteChunkExecutor.SlowProducerBound(raised, rig.Work0, placement)!.Value;
        bound.Deadline.TotalSeconds.Should().BeApproximately(Math.Min(3600, expected * 4 + 60), 1e-6, "the deadline before the raise");
        bound.Stall.Should().Be(RemoteChunkExecutor.StallBound(new RemoteChunkExecutorOptions(), rig.Work0, placement), "a stall is what the default wait calls one");
        RemoteChunkExecutor.Deadline(raised, rig.Work0, placement).TotalSeconds.Should().BeApproximately(Math.Min(3600, expected * 4 + 60 + 240), 1e-6,
                                                                                                       "the node's own deadline stays the grown one: its backstop");
    }

    [Fact]
    public async Task A_node_still_producing_at_its_chunks_old_deadline_cools_off_and_the_rest_goes_elsewhere_then()
    {
        // The executor end to end on the test's clock (each "not yet" long-poll is one second of it): a 250 s wait; the node's first segment
        // comes a second before the old deadline (a slow start the wait allows), the next two only 30 s and 60 s after it.
        using var rig = new Rig(options: new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(250) });
        var time = new ManualHoldTime();
        time.Advance(1000);                                       // the clock does not start at 0: the chunk's own start is what counts
        rig.Options.Transport!.Time = time;
        var placement = rig.Work0.Placement!;
        var bound = RemoteChunkExecutor.SlowProducerBound(rig.Options, rig.Work0, placement)!.Value;
        var deadline = bound.Deadline.TotalSeconds;
        (deadline - 1).Should().BeLessThan(RemoteChunkExecutor.StallBound(rig.Options, rig.Work0, placement).TotalSeconds, "the first segment comes within the wait");
        var healthy = Healthy();
        rig.Node.Handler = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/segments/", StringComparison.Ordinal))
            {
                var n = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                if (time.Seconds - 1000 < deadline - 1 + 30 * n - 1e-9)
                {
                    time.Advance(1);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                }
            }
            return healthy(request);
        };
        var outcome = await rig.RunAsync();
        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue("its missing segments are made elsewhere at once");
        outcome.Error.Should().Contain("too slow");
        (time.Seconds - 1000).Should().BeApproximately(deadline, 1, "at the old deadline, not the raised one ({0:0} s)", RemoteChunkExecutor.Deadline(rig.Options, rig.Work0, placement).TotalSeconds);
        rig.Sink.Segments.Keys.Should().BeEquivalentTo(new[] { 0 }, "the segment made before it is kept");
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue("a node too slow for its chunk cools off, as a node stopped at its own deadline does");
        rig.Node.Paths.Should().Contain("DELETE /api/cluster/media-chunks/" + rig.Work0.Id);
        rig.Tokens.Count.Should().Be(0);
    }

    /// <summary>
    ///     The end-to-end setting of the test above, on the test's clock (each "not yet" long-poll one second of it, after
    ///     <paramref name="postSeconds"/> on the POST): a 250 s wait; the node's first segment comes a second before the old deadline, the next
    ///     two 30 s and 60 s after it. Returns the rig, the clock and the old deadline.
    /// </summary>
    private static (Rig Rig, ManualHoldTime Time, double Deadline) SlowAtTheOldDeadline(double postSeconds = 0)
    {
        var rig = new Rig(options: new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(250) });
        var time = new ManualHoldTime();
        time.Advance(1000);                                       // the clock does not start at 0: the chunk's own start is what counts
        rig.Options.Transport!.Time = time;
        var deadline = RemoteChunkExecutor.SlowProducerBound(rig.Options, rig.Work0, rig.Work0.Placement!)!.Value.Deadline.TotalSeconds;
        var healthy = Healthy();
        rig.Node.Handler = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && postSeconds > 0) time.Advance(postSeconds);
            if (request.Method == HttpMethod.Get && path.Contains("/segments/", StringComparison.Ordinal))
            {
                var n = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                if (time.Seconds - 1000 < deadline - 1 + 30 * n - 1e-9)
                {
                    time.Advance(1);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                }
            }
            return healthy(request);
        };
        return (rig, time, deadline);
    }

    [Fact]
    public async Task A_node_too_slow_for_its_chunk_leaves_its_other_chunks_running()
    {
        // A node too slow for its chunk still answers — it cools off (NodeFailed) and only this chunk goes elsewhere. Only an unanswered
        // node (NodeUnreachable) gives up its other running chunks at once (ClusterChunkPlacement: CancelNodeChunks).
        var (rig, _, _) = SlowAtTheOldDeadline();
        using var _rig = rig;
        var sibling = rig.Cluster.Placement.NodeLossToken("node-a");
        var outcome = await rig.RunAsync();
        outcome.Error.Should().Contain("too slow");
        outcome.RetryElsewhere.Should().BeTrue();
        rig.Cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        sibling.IsCancellationRequested.Should().BeFalse("a slow node still answers: its other running chunks keep running");
    }

    [Fact]
    public async Task The_old_deadline_is_timed_from_the_masters_submit_so_a_slow_POST_counts()
    {
        // The old deadline runs from the moment the master SENT the chunk (before the POST), as the node's own deadline does from its
        // admit plus the POST's latency — an 8 s POST is part of it. Timed from the POST's answer, the cut would move 8 s later.
        var (rig, time, deadline) = SlowAtTheOldDeadline(postSeconds: 8);
        using var _rig = rig;
        var outcome = await rig.RunAsync();
        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.Error.Should().Contain("past its").And.Contain("too slow");
        (time.Seconds - 1000).Should().BeApproximately(deadline, 1, "at the old deadline from the submit, not {0:0} s (from the POST's answer)", deadline + 8);
        rig.Sink.Segments.Keys.Should().BeEquivalentTo(new[] { 0 });
    }

    [Fact]
    public async Task A_node_frozen_from_the_start_at_a_raised_wait_is_ended_by_the_wait_not_cut_at_the_old_deadline()
    {
        // The executor hands the transport the DEFAULT wait's bound as the slow-producer stall (TransportOptions:
        // SlowProducerStall = the slow bound's Stall). A node that serves its init and then nothing has, at the old deadline,
        // waited longer than that: a stall, which the raised 250 s wait ends, not the deadline. Were the raised wait's bound
        // handed instead, that same wait (≈ the deadline, below the raised bound) would read as "still producing" and the chunk
        // would be cut as too slow at the old deadline.
        using var rig = new Rig(options: new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(250) });
        var time = new ManualHoldTime();
        time.Advance(1000);
        rig.Options.Transport!.Time = time;
        var placement = rig.Work0.Placement!;
        var slow = RemoteChunkExecutor.SlowProducerBound(rig.Options, rig.Work0, placement)!.Value;
        var wait = RemoteChunkExecutor.StallBound(rig.Options, rig.Work0, placement).TotalSeconds;
        (slow.Deadline.TotalSeconds + 100).Should().BeLessThan(wait, "the setting: the raised wait ends long after the old deadline");
        slow.Deadline.Should().BeGreaterThan(slow.Stall, "the setting: at the old deadline the frozen node has waited longer than the default bound");
        var healthy = Healthy();
        rig.Node.Handler = request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/segments/", StringComparison.Ordinal))
            {
                time.Advance(1);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return healthy(request);
        };
        var outcome = await rig.RunAsync();
        outcome.Kind.Should().Be(ChunkOutcomeKind.Failed);
        outcome.RetryElsewhere.Should().BeTrue();
        outcome.Error.Should().Contain("produced no").And.NotContain("too slow");
        var elapsed = time.Seconds - 1000;
        elapsed.Should().BeApproximately(wait, 2, "the raised wait ends it");
        elapsed.Should().BeGreaterThan(slow.Deadline.TotalSeconds + 100, "never cut at the old deadline");
        rig.Sink.Segments.Should().BeEmpty();
    }

    [Fact]
    public void Below_the_hour_cap_every_stall_the_master_lets_run_ends_by_the_nodes_deadline_and_at_the_cap_a_long_lead_can_meet_the_cap_first()
    {
        // The grown deadline does not always outlast the wait: not where the decode lead nears the hour (the wait adds the lead after its
        // own cap; the deadline is capped at 3,600 s). The exact statement, over leads and waits.
        using var rig = new Rig();
        var placement = rig.Work0.Placement!;
        var index = new KeyframeIndex { FileId = 41, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = [0] };
        var plan = Snacks.MediaServer.Playback.Planning.SegmentPlanner.Plan(index, 4000, Snacks.MediaServer.Playback.Planning.SegmentPlanMode.Fixed, 24);
        var rendition = RenditionDescriptor.ForTranscode(rig.Input, plan, rig.Rendition.Transcode!, "ffmpeg synthetic", open: true);
        var capMet = false;
        var capMetAt3400 = false;
        var capArmed = 0;
        // 3,700 s — a decode lead past the hour (the plan is 4,000 s), where the wait's lead part is capped.
        foreach (var want in new[] { 0.0, 300, 900, 3000, 3400, 3700 })
        {
            var start = Array.FindIndex(plan.Boundaries, b => b >= want);
            var work = new ChunkWork { Id = ChunkWork.NewId(), Primary = rendition, Start = start, End = Math.Min(start + 3, plan.Count), Placement = placement };
            var lead = FfmpegPlaybackArgs.DecodeLead(plan, start);
            foreach (var margin in new[] { 5, 10, 30, 100, 250, 300 })
            {
                var options = new RemoteChunkExecutorOptions { StallMargin = TimeSpan.FromSeconds(margin) };
                var node = RemoteChunkExecutor.Deadline(options, work, placement).TotalSeconds;
                var wait = RemoteChunkExecutor.StallBound(options, work, placement).TotalSeconds;
                var label = $"lead {lead:0} s, a {margin} s wait";
                // The wait's lead part is at most the hour.
                wait.Should().BeLessThanOrEqualTo(options.MaxStall.TotalSeconds + Math.Max(0, margin - 10) + 3600 + 1e-6, label + ": the lead part capped at 3,600 s");
                // The bound above is looser than the uncapped lead reaches at 3,700 s (the wait's own part is ~170 s under its cap), so the
                // lead part is pinned exactly against a lead-free twin of the work (same 4 s segments, placement).
                var own = RemoteChunkExecutor.StallBound(options, new ChunkWork { Id = ChunkWork.NewId(), Primary = rendition, Start = 0, End = 3, Placement = placement }, placement).TotalSeconds;
                (wait - own).Should().BeApproximately(Math.Min(3600, lead), 1e-6, label + ": the lead part is the lead, capped at 3,600 s");
                // Where the deadline before the raise is already the hour cap, the raise cannot grow it — no old deadline, the node's own
                // (NodeStopped) ends the chunk, never the master's cut.
                if (RemoteChunkExecutor.Deadline(new RemoteChunkExecutorOptions(), work, placement).TotalSeconds >= 3600 && margin > 10)
                {
                    RemoteChunkExecutor.SlowProducerBound(options, work, placement).Should().BeNull(label + ": at the hour cap the deadline did not grow");
                    capArmed++;
                }
                if (node < 3600) (node - wait).Should().BeGreaterThanOrEqualTo(50, label + ": the whole wait from the start ends before the node's deadline");
                else if (wait > node + 30)
                {
                    capMet = true;                                // the exception: the hour cap (and its 30 s grace) ends the chunk first
                    // The stated case itself: the 3,700 s row meets the cap at any wait cap, so a bare 'any row' flag would not pin the
                    // raised cap.
                    if (want == 3400 && margin == 250) capMetAt3400 = true;
                    lead.Should().BeGreaterThan(3600 + 30 - (180 + 290), label + ": only a decode lead near the hour (the wait's own part is at most 3 min + the raise)");
                }
                if (RemoteChunkExecutor.SlowProducerBound(options, work, placement) is not { } slow)
                {
                    if (margin > 10) node.Should().Be(Math.Min(3600, RemoteChunkExecutor.ExpectedSeconds(work, placement) * 4 + 60), label + ": not grown (the cap)");
                    continue;
                }
                margin.Should().BeGreaterThan(10, label);
                // A stall the master lets run past the old deadline began at least the default bound before it; the wait ends it then plus the
                // rest of the wait — by the node's deadline below the hour cap.
                var latest = slow.Deadline.TotalSeconds + (wait - slow.Stall.TotalSeconds);
                (wait - slow.Stall.TotalSeconds).Should().BeLessThanOrEqualTo(margin - 10 + 1e-6, label + ": the stall's rest is at most the raise");
                if (slow.Deadline.TotalSeconds + (margin - 10) < 3600) latest.Should().BeLessThanOrEqualTo(node + 1e-6, label);
                else node.Should().Be(3600, label + ": the cap");
            }
        }
        capMet.Should().BeTrue("a lead of 3,400 s at a 250 s wait meets the hour cap first (the stated exception)");
        capMetAt3400.Should().BeTrue("exactly that case: a lead of 3,400 s at a 250 s wait (its wait cap raised by the 240 s above the default)");
        capArmed.Should().BeGreaterThan(0, "the grid reaches the hour cap at a raised wait");
    }

    /******************************************************************
     *  The node segment wait over its whole range
     ******************************************************************/

    [Theory]
    [InlineData(8.0, 10, 2 * 5 / 8.0 + 10)]              // the default
    [InlineData(0.05, 10, 180)]                          // a crawling node at the default: the 3 min cap (the stall protection) stays
    [InlineData(0.05, 5, 180)]
    [InlineData(8.0, 250, 2 * 5 / 8.0 + 250)]            // a margin above ~170 s must still take effect (not stop at 180)
    [InlineData(8.0, 300, 2 * 5 / 8.0 + 300)]
    [InlineData(0.05, 300, 180 + 290)]                   // the cap rises by what the margin adds above its 10 s default
    public void Every_configured_node_segment_wait_takes_effect_and_the_default_keeps_its_cap(double speed, int margin, double bound)
    {
        var placement = new ChunkPlacement { NodeId = "node-a", Encoder = PlaybackEncoders.Libx264, DeviceKey = "node-a/cpu", ExpectedSpeed = speed };
        var work = new ChunkWork
        {
            Id = ChunkWork.NewId(), Start = 4, End = 12, Placement = placement,
            Primary = RenditionDescriptor.ForTranscode(EngineTestSupport.Input(), EngineTestSupport.CopyPlan(), EngineTestSupport.Rung(), "ffmpeg test", open: true),
        };
        var options = new RemoteChunkExecutorOptions();
        MediaServerTuning.Apply(new MediaServerSettings { ClusterNodeSegmentTimeoutSeconds = margin }, null, options);
        options.StallMargin.Should().Be(TimeSpan.FromSeconds(margin));
        RemoteChunkExecutor.StallBound(options, work, placement).TotalSeconds.Should().BeApproximately(bound, 1e-6);
    }

    private static KeyframeIndex Index(params double[] keyframes) => new()
    {
        FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes,
    };

    /// <summary> The plan of a 3700 s film with one keyframe, at 0 (fixed 4 s boundaries; each seeks from that keyframe). </summary>
    private static SegmentPlan OneKeyframe(double duration = 3700, SegmentPlannerOptions? options = null)
        => SegmentPlanner.Plan(Index(0), duration, SegmentPlanMode.Fixed, 24, options: options);

    [Fact]
    public void A_nodes_chunk_with_a_long_lead_gets_the_time_to_decode_it()
    {
        // The node writes nothing while it decodes up to the chunk's first frame: its expected time (the node's deadline) and the
        // transport's stall bound count the lead, at real time — the placement's speed is the node's encode speed, which says nothing
        // about how fast it decodes this source. Without a lead (a copy plan) both stay the plain bounds.
        var plan = OneKeyframe();
        var placement = new ChunkPlacement { NodeId = "node-a", Encoder = PlaybackEncoders.Libx264, DeviceKey = "node-a/cpu", ExpectedSpeed = 8 };
        ChunkWork Work(SegmentPlan p, int start) => new()
        {
            Id = ChunkWork.NewId(), Start = start, End = start + 8, Placement = placement,
            Primary = RenditionDescriptor.ForTranscode(EngineTestSupport.Input(), p, EngineTestSupport.Rung(), "ffmpeg test", open: true),
        };
        var options = new Snacks.MediaServer.Realtime.RemoteChunkExecutorOptions();
        Snacks.MediaServer.Realtime.RemoteChunkExecutor.ExpectedSeconds(Work(plan, 400), placement).Should().BeApproximately(32 / 8.0 + 1600, 1e-6);
        Snacks.MediaServer.Realtime.RemoteChunkExecutor.StallBound(options, Work(plan, 400), placement).TotalSeconds
            .Should().BeApproximately(2 * 4 / 8.0 + 10 + 1600, 1e-6);
        var copy = EngineTestSupport.CopyPlan();
        Snacks.MediaServer.Realtime.RemoteChunkExecutor.ExpectedSeconds(Work(copy, 4), placement).Should().BeApproximately(40 / 8.0, 1e-6);
        Snacks.MediaServer.Realtime.RemoteChunkExecutor.StallBound(options, Work(copy, 4), placement).TotalSeconds.Should().BeApproximately(2 * 5 / 8.0 + 10, 1e-6);
    }
}
