using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Stream = System.IO.Stream;
using Snacks.Services;

namespace Snacks.MediaServer.Realtime;

/******************************************************************
 *  HTTP plumbing
 ******************************************************************/

/// <summary>
///     The master's HTTP client for node chunk routes: one pooled <see cref="SocketsHttpHandler"/> for every node (no
///     proxy, no redirects, no decompression, a bounded connect), and a <see cref="NodeChunkClient"/> per node that adds the
///     cluster secret header per request. Timeouts are per call: long-polls and streamed bodies have their own bounds.
/// </summary>
public sealed class ClusterPlaybackHttp : IDisposable
{
    private readonly IClusterPlaybackHost _host;
    private readonly Lazy<HttpClient> _client;

    /// <summary> Creates the plumbing (DI). </summary>
    /// <param name="host"> The cluster (secret, https). </param>
    public ClusterPlaybackHttp(IClusterPlaybackHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host   = host;
        _client = new Lazy<HttpClient>(() => new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect        = false,
            AutomaticDecompression   = DecompressionMethods.None,
            ConnectTimeout           = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer  = 64,
            UseProxy                 = false,
        }) { Timeout = Timeout.InfiniteTimeSpan }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary> Test constructor: every node request goes through <paramref name="handler"/> (a scripted node). </summary>
    /// <param name="host"> The cluster (secret, https). </param>
    /// <param name="handler"> The message handler. </param>
    internal ClusterPlaybackHttp(IClusterPlaybackHost host, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(handler);
        _host   = host;
        _client = new Lazy<HttpClient>(() => new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });
    }

    /// <summary> The client of <paramref name="node"/> (its registered address and port; https when the cluster uses it). </summary>
    /// <param name="node"> A cluster node. </param>
    public NodeChunkClient For(ClusterNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var builder = new UriBuilder(_host.Config.UseHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, node.IpAddress, node.Port);
        return For(builder.Uri);
    }

    /// <summary> The client of the node at <paramref name="baseUrl"/>. </summary>
    /// <param name="baseUrl"> The node's base URL. </param>
    public NodeChunkClient For(Uri baseUrl) => new(_client.Value, baseUrl, () => _host.Config.SharedSecret);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_client.IsValueCreated) _client.Value.Dispose();
    }
}

/// <summary> What a <see cref="NodeChunkClient"/> call found. </summary>
public enum NodeChunkResponseKind
{
    /// <summary> <c>200</c>/<c>202</c>: the file (or the acceptance). </summary>
    Ready,

    /// <summary> <c>204</c>: not yet within the long-poll. </summary>
    NotYet,

    /// <summary> <c>404</c>: the node does not know the chunk (expired, deleted, restarted) or the segment. </summary>
    NotFound,

    /// <summary> The chunk ended without it, or the node refused (status + <see cref="NodeChunkErrors"/> code). </summary>
    Refused,

    /// <summary> No HTTP answer (connection refused or reset, timeout). </summary>
    Unreachable,
}

/// <summary> One answer of a node chunk route; dispose it to release a streamed body. </summary>
public sealed class NodeChunkResponse : IDisposable
{
    internal NodeChunkResponse(NodeChunkResponseKind kind, int status, NodeChunkErrorBody? error = null, HttpResponseMessage? message = null, string? failure = null)
    {
        Kind    = kind;
        Status  = status;
        Body    = error;
        Message = message;
        Failure = failure;
    }

    /// <summary> What happened. </summary>
    public NodeChunkResponseKind Kind { get; }

    /// <summary> The HTTP status (0 = none). </summary>
    public int Status { get; }

    /// <summary> The error body of a refusal. </summary>
    public NodeChunkErrorBody? Body { get; }

    /// <summary> Why there was no HTTP answer. </summary>
    public string? Failure { get; }

    /// <summary> The response of a Ready file (its content is read as a stream). </summary>
    internal HttpResponseMessage? Message { get; }

    /// <summary> Body length (Ready). </summary>
    public long? Length => Message?.Content.Headers.ContentLength;

    /// <summary> <see cref="NodeChunkHeaders.ContentSha256"/> (Ready). </summary>
    public string? Sha256 => Header(NodeChunkHeaders.ContentSha256);

    /// <summary> <see cref="NodeChunkHeaders.InitHash"/> (Ready init). </summary>
    public string? InitHash => Header(NodeChunkHeaders.InitHash);

    /// <summary> <see cref="NodeChunkHeaders.SegmentInfo"/> parsed (Ready segment). </summary>
    public SplitSegmentInfo? Info => NodeChunkWire.ParseSegmentInfo(Header(NodeChunkHeaders.SegmentInfo));

    private string? Header(string name) => Message != null && Message.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    /// <inheritdoc/>
    public void Dispose() => Message?.Dispose();
}

/// <summary>
///     Typed client of one node's <c>api/cluster/media-chunks</c> routes (master side): <c>X-Snacks-Secret</c> on every
///     request (never logged), a bound on the time to the response headers of each call (the long-poll + a margin), bodies
///     read as streams (<see cref="HttpCompletionOption.ResponseHeadersRead"/>), never buffered whole.
/// </summary>
public sealed class NodeChunkClient
{
    /// <summary>
    ///     How long past its long-poll a call may wait for response headers: 3 s — a node answers a long-poll when its file lands
    ///     or at the end of the wait, so anything later is a node that does not answer (powered off, unplugged, hung), and every
    ///     second here is a second a viewer's buffer drains.
    /// </summary>
    public static readonly TimeSpan HeaderMargin = TimeSpan.FromSeconds(3);

    /// <summary> The largest JSON answer (status, error) read from a node; a longer one is a transport failure. </summary>
    public const int MaxJsonBytes = 1 << 20;

    /// <summary> <see cref="NodeChunkResponse.Failure"/> of a call that got no response headers within its bound. </summary>
    public const string TimedOut = "timed out";

    private readonly HttpClient _http;
    private readonly Func<string> _secret;

    /// <summary> Creates the client. </summary>
    /// <param name="http"> A shared client (its own timeout is not used). </param>
    /// <param name="baseUrl"> The node's base URL. </param>
    /// <param name="secret"> The cluster secret, read per request. </param>
    public NodeChunkClient(HttpClient http, Uri baseUrl, Func<string> secret)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(secret);
        _http   = http;
        BaseUrl = new Uri(baseUrl.GetLeftPart(UriPartial.Authority) + "/");
        _secret = secret;
    }

    /// <summary> The node's base URL. </summary>
    public Uri BaseUrl { get; }

    /// <summary> <c>POST api/cluster/media-chunks</c> → Ready (202), Refused (status + code) or Unreachable. </summary>
    /// <param name="work"> The work. </param>
    /// <param name="timeout"> Bound on the call. </param>
    /// <param name="cancellationToken"> Cancels it. </param>
    public async Task<NodeChunkResponse> SubmitAsync(NodeChunkWork work, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        var request = Request(HttpMethod.Post, "api/cluster/media-chunks");
        request.Content = JsonContent.Create(work, options: NodeChunkWire.Json);
        using var response = await SendAsync(request, timeout, cancellationToken).ConfigureAwait(false);
        if (response.Kind != NodeChunkResponseKind.Ready) return response;
        return new NodeChunkResponse(NodeChunkResponseKind.Ready, response.Status);
    }

    /// <summary> <c>GET …/{chunkId}/init?wait=s</c>. Dispose the answer. </summary>
    /// <param name="chunkId"> The chunk. </param>
    /// <param name="wait"> Long-poll (≤ 20 s). </param>
    /// <param name="cancellationToken"> Cancels it. </param>
    public Task<NodeChunkResponse> GetInitAsync(string chunkId, TimeSpan wait, CancellationToken cancellationToken)
        => SendAsync(Request(HttpMethod.Get, $"api/cluster/media-chunks/{Id(chunkId)}/init?wait={Seconds(wait)}"), wait + HeaderMargin, cancellationToken);

    /// <summary> <c>GET …/{chunkId}/segments/{n}?wait=s</c>. Dispose the answer. </summary>
    /// <param name="chunkId"> The chunk. </param>
    /// <param name="n"> Segment index. </param>
    /// <param name="wait"> Long-poll (≤ 20 s). </param>
    /// <param name="cancellationToken"> Cancels it. </param>
    public Task<NodeChunkResponse> GetSegmentAsync(string chunkId, int n, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        return SendAsync(Request(HttpMethod.Get, $"api/cluster/media-chunks/{Id(chunkId)}/segments/{n}?wait={Seconds(wait)}"), wait + HeaderMargin, cancellationToken);
    }

    /// <summary> The well-formed chunk id no master ever issues (22 zeros) that a liveness probe asks for. </summary>
    internal const string ProbeChunkId = "mc_0000000000000000000000";

    /// <summary>
    ///     Whether the node answers HTTP now — <c>GET …/media-chunks/{probe id}?wait=0</c>, which a live node answers
    ///     at once (<c>404</c> for the unknown chunk, a plain <c>404</c> while its gate is closed, <c>401</c> for another secret: all
    ///     answers). A module route, so a transcoder-only cluster sees no new traffic, and its framework log lines are filtered.
    /// </summary>
    /// <param name="timeout"> Bound on the answer's headers. </param>
    /// <param name="cancellationToken"> Cancels it. </param>
    /// <returns> Whether it answered, and whether the connection was refused (the process is gone). </returns>
    public async Task<(bool Answered, bool Refused)> ProbeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, $"api/cluster/media-chunks/{ProbeChunkId}?wait=0"), timeout, cancellationToken).ConfigureAwait(false);
        return response.Kind == NodeChunkResponseKind.Unreachable
            ? (false, response.Failure == nameof(HttpRequestError.ConnectionError))
            : (true, false);
    }

    /// <summary> <c>GET …/{chunkId}?wait=s</c> → the status, or null (unknown chunk or no answer). </summary>
    /// <param name="chunkId"> The chunk. </param>
    /// <param name="wait"> How long the node may wait for the chunk to end. </param>
    /// <param name="cancellationToken"> Cancels it. </param>
    public async Task<NodeChunkStatusDto?> GetStatusAsync(string chunkId, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, $"api/cluster/media-chunks/{Id(chunkId)}?wait={Seconds(wait)}"), wait + HeaderMargin, cancellationToken)
            .ConfigureAwait(false);
        if (response.Kind != NodeChunkResponseKind.Ready || response.Message == null) return null;
        try
        {
            return await ReadJsonAsync<NodeChunkStatusDto>(response.Message.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or NotSupportedException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    ///     A node's JSON answer read through a bound of <see cref="MaxJsonBytes"/> (a chunked body has no length to
    ///     check first): a longer one throws <see cref="InvalidDataException"/>, never buffers more.
    /// </summary>
    internal static async Task<T?> ReadJsonAsync<T>(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxJsonBytes) throw new InvalidDataException("the node's answer is too large");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxJsonBytes) throw new InvalidDataException("the node's answer is too large");
                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return JsonSerializer.Deserialize<T>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), NodeChunkWire.Json);
    }

    /// <summary> <c>DELETE …/{chunkId}</c> (best effort; true when the node answered 204). </summary>
    /// <param name="chunkId"> The chunk. </param>
    /// <param name="timeout"> Bound on the call. </param>
    public async Task<bool> CancelAsync(string chunkId, TimeSpan timeout)
    {
        using var response = await SendAsync(Request(HttpMethod.Delete, $"api/cluster/media-chunks/{Id(chunkId)}"), timeout, CancellationToken.None).ConfigureAwait(false);
        return response.Status == (int)HttpStatusCode.NoContent;
    }

    private HttpRequestMessage Request(HttpMethod method, string relative)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUrl, relative));
        request.Headers.TryAddWithoutValidation("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(_secret()));
        return request;
    }

    private async Task<NodeChunkResponse> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using (request)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(timeout);
            HttpResponseMessage message;
            try
            {
                message = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new NodeChunkResponse(NodeChunkResponseKind.Unreachable, 0, failure: TimedOut);
            }
            catch (HttpRequestException ex)
            {
                return new NodeChunkResponse(NodeChunkResponseKind.Unreachable, 0, failure: ex.HttpRequestError.ToString());
            }
            var status = (int)message.StatusCode;
            if (status is 200 or 202) return new NodeChunkResponse(NodeChunkResponseKind.Ready, status, message: message);
            using (message)
            {
                if (status == 204) return new NodeChunkResponse(NodeChunkResponseKind.NotYet, status);
                NodeChunkErrorBody? body = null;
                try
                {
                    if (message.Content.Headers.ContentType?.MediaType == "application/json")
                        body = await ReadJsonAsync<NodeChunkErrorBody>(message.Content, bound.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or OperationCanceledException or NotSupportedException
                                               or InvalidDataException)
                {
                    body = null;
                }
                return status == 404
                    ? new NodeChunkResponse(NodeChunkResponseKind.NotFound, status, body)
                    : new NodeChunkResponse(NodeChunkResponseKind.Refused, status, body ?? new NodeChunkErrorBody { Error = status == 401 ? "unauthorized" : "http_" + status });
            }
        }
    }

    private static string Id(string chunkId)
    {
        if (!NodeChunkWire.IsChunkId(chunkId)) throw new ArgumentException("Not a chunk id.", nameof(chunkId));
        return chunkId;
    }

    private static int Seconds(TimeSpan wait) => (int)Math.Clamp(Math.Round(wait.TotalSeconds), 0, NodeChunkLimits.LongPoll.TotalSeconds);
}

/******************************************************************
 *  Transport (pull loop)
 ******************************************************************/

/// <summary> Tunables of <see cref="RemoteChunkTransport"/>. </summary>
public sealed class RemoteChunkTransportOptions
{
    /// <summary>
    ///     Bound on the POST: 8 s — the node answers within its 5 s media-source pre-flight; a POST to a node that is gone costs
    ///     this before the chunk goes elsewhere.
    /// </summary>
    public TimeSpan SubmitTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    ///     Each long-poll (≤ 20 s): 5 s. A node answers as soon as its file lands, so a healthy node
    ///     costs no extra request; a node that stops answering is noticed within this + <see cref="NodeChunkClient.HeaderMargin"/>.
    /// </summary>
    public TimeSpan LongPoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Longest the node may go without a new init or segment before the chunk is given up (the node executor sets it per
    ///     chunk: 2 × the expected segment time + 10 s).
    /// </summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     The chunk's deadline as it was before a raised node segment wait grew the node's
    ///     (<c>RemoteChunkExecutor.SlowProducerBound</c>), measured from the POST; null: none (the node's own deadline is the only one).
    ///     Once it has passed, a chunk that is still producing — the file it waits for has waited less than
    ///     <see cref="SlowProducerStall"/> — is given up at once (<see cref="RemoteChunkFailure.Overdue"/>: its missing segments go
    ///     elsewhere), and one that has waited longer is in a stall: <see cref="StallTimeout"/> ends it, or it is given up as soon as its next
    ///     file came. A raised wait is for a node that stalls, not one that keeps producing below its speed: without this, such a node
    ///     would keep its chunk (and a viewer waiting on it) up to the whole raise longer. The wait is judged as of the deadline (not at
    ///     the first check after it), and a chunk two of whose files (the init included) each waited longer than
    ///     <see cref="SlowProducerStall"/> is given up at the check after the second, before the deadline too — counted without reset.
    /// </summary>
    public TimeSpan? SlowProducerDeadline { get; set; }

    /// <summary>
    ///     How long the file a chunk waits for must have waited, at <see cref="SlowProducerDeadline"/>, to count as a stall rather than
    ///     slow production — the stall bound at the default node segment wait (10 s). A file that took longer than this to come is a
    ///     late file; two give the chunk up (only while <see cref="SlowProducerDeadline"/> is set).
    /// </summary>
    public TimeSpan SlowProducerStall { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary> Test hook: the clock the stall and slow-producer bounds are timed on (default: the system's). </summary>
    internal TimeProvider? Time { get; set; }

    /// <summary> Longest bound on reading one body, init or segment (see <see cref="BodyMinBytesPerSecond"/>). </summary>
    public TimeSpan BodyTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     A segment's or the init's body may take 5 s + its length at this rate (512 KiB/s, far below any LAN), capped at
    ///     <see cref="BodyTimeout"/> — so a node that goes silent mid-body is given up in seconds, not after a minute.
    /// </summary>
    public double BodyMinBytesPerSecond { get; set; } = 512 * 1024;

    /// <summary> The bound on reading a body of <paramref name="bytes"/>. </summary>
    /// <param name="bytes"> The body's length. </param>
    internal TimeSpan BodyTimeoutFor(long bytes)
    {
        var scaled = TimeSpan.FromSeconds(5 + bytes / Math.Max(1, BodyMinBytesPerSecond));
        return scaled < BodyTimeout ? scaled : BodyTimeout;
    }

    /// <summary> Consecutive transfer failures (no answer, a broken or corrupt body) tolerated per file. </summary>
    public int Retries { get; set; } = 3;

    /// <summary> Pause between such retries. </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary> Bound on the final <c>DELETE</c>. </summary>
    public TimeSpan CancelTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary> What a remote chunk did, beyond its <see cref="ChunkOutcome"/>. </summary>
/// <param name="Outcome">
///     The chunk's outcome for the scheduler: the node's (kind, issues, exit code, redacted stderr) when it reported one, else
///     the transport's; <see cref="ChunkOutcome.ElapsedMilliseconds"/> is the master's wall time (POST → last segment).
/// </param>
/// <param name="Refusal"> The node's refusal of the POST (busy, incompatible, …), or null. </param>
/// <param name="SegmentsFetched"> Segments written into the sink. </param>
/// <param name="BytesFetched"> Bytes ingested (init + segments). </param>
/// <param name="FirstSegmentMilliseconds"> POST → first segment written (placement's per-node overhead EWMA), or null. </param>
/// <param name="NodeElapsedMilliseconds"> The node's own run time, when it reported one. </param>
/// <param name="ProducerInitHash"> <c>PlaybackScheduler.ContentHash</c> of the producer's init, when one arrived. </param>
public sealed record RemoteChunkResult(ChunkOutcome Outcome, NodeChunkRefusal? Refusal, int SegmentsFetched, long BytesFetched, long? FirstSegmentMilliseconds,
                                       long? NodeElapsedMilliseconds, string? ProducerInitHash)
{
    /// <summary> Why the chunk ended short, as placement reads it (the node's fault, or the producer's). </summary>
    public RemoteChunkFailure Failure { get; init; }
}

/// <summary> What kind of failure ended a remote chunk (<see cref="RemoteChunkResult.Failure"/>). </summary>
public enum RemoteChunkFailure
{
    /// <summary> No failure of the transport or the node (completed, the master stopped it, or the producer's own outcome). </summary>
    None,

    /// <summary> The node refused the work (<see cref="RemoteChunkResult.Refusal"/>), or did not answer the POST. </summary>
    Refused,

    /// <summary> The node stopped answering, stalled, lost the chunk or sent bodies that never verified. </summary>
    Transport,

    /// <summary> The node stopped the chunk itself (its gate closed, it shut down, the deadline passed). </summary>
    NodeStopped,

    /// <summary> The master's sink refused the producer's init (incompatible with the rendition, or not the open rung's declared spec). </summary>
    InitRefused,

    /// <summary>
    ///     The node gave no answer at all mid-chunk (no response headers within a long-poll + its margin, or the
    ///     connection refused or reset every retry): a node that is gone, not a slow one.
    /// </summary>
    Unreachable,

    /// <summary>
    ///     The chunk passed its deadline (as it was before a raised node segment wait grew it) while its node was still producing it,
    ///     below its expected speed (<see cref="RemoteChunkTransportOptions.SlowProducerDeadline"/>); or, with that deadline set, two of
    ///     its files each took longer than the default wait's bound to come.
    /// </summary>
    Overdue,
}

/// <summary>
///     The transport half of <c>RemoteChunkExecutor</c>: posts a <see cref="NodeChunkWork"/> to a
///     node, pulls its init and then each segment in order — every one a long-poll, streamed straight into the engine's
///     <see cref="ISegmentSink"/> (the sink's atomic <c>.partial</c> file; never buffered whole), its length and SHA-256
///     checked — and returns the chunk's outcome. The master keeps every claim: the sink's init CAS, segment registry and
///     pacing are the local executor's. A lost connection costs one file re-fetch (the node keeps its outputs), never a
///     re-encode. Cancellation, a stall and every exit path send a best-effort <c>DELETE</c>.
/// </summary>
public static class RemoteChunkTransport
{
    /// <summary> Runs one chunk on a node. Never throws for node or network failures. </summary>
    /// <param name="client"> The node's client. </param>
    /// <param name="work"> The work (<see cref="NodeChunkWire.Create"/>). </param>
    /// <param name="primary"> The rendition's sink. </param>
    /// <param name="options"> Tunables (defaults when null). </param>
    /// <param name="cancellationToken"> Stops the chunk (→ <see cref="ChunkOutcomeKind.Stopped"/>, node chunk deleted). </param>
    public static Task<RemoteChunkResult> RunAsync(NodeChunkClient client, NodeChunkWork work, ISegmentSink primary, RemoteChunkTransportOptions? options,
                                                   CancellationToken cancellationToken)
        => RunAsync(client, work, primary, options, CancellationToken.None, cancellationToken);

    /// <summary>
    ///     Runs one chunk on a node that may be found lost meanwhile. Never throws for node or network failures.
    /// </summary>
    /// <param name="client"> The node's client. </param>
    /// <param name="work"> The work (<see cref="NodeChunkWire.Create"/>). </param>
    /// <param name="primary"> The rendition's sink. </param>
    /// <param name="options"> Tunables (defaults when null). </param>
    /// <param name="nodeLoss">
    ///     Cancelled when the node is found lost (<c>ClusterChunkPlacement.NodeLossToken</c>). It stops the chunk
    ///     like <paramref name="cancellationToken"/>, but the final <c>DELETE</c> then goes in the background: the node does not
    ///     answer, and awaiting it would hold the outcome for the whole <see cref="RemoteChunkTransportOptions.CancelTimeout"/>.
    /// </param>
    /// <param name="cancellationToken"> Stops the chunk (→ <see cref="ChunkOutcomeKind.Stopped"/>, node chunk deleted). </param>
    public static async Task<RemoteChunkResult> RunAsync(NodeChunkClient client, NodeChunkWork work, ISegmentSink primary, RemoteChunkTransportOptions? options,
                                                         CancellationToken nodeLoss, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(primary);
        options ??= new RemoteChunkTransportOptions();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, nodeLoss);
        return await RunCoreAsync(client, work, primary, options, nodeLoss, stop.Token).ConfigureAwait(false);
    }

    private static async Task<RemoteChunkResult> RunCoreAsync(NodeChunkClient client, NodeChunkWork work, ISegmentSink primary, RemoteChunkTransportOptions options,
                                                              CancellationToken nodeLoss, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var state = new PullState { PostedAt = (options.Time ?? TimeProvider.System).GetTimestamp() };
        // From the POST on, the node may have the chunk until an answer says otherwise: a POST stopped or abandoned before its answer may
        // still reach the node and be accepted there, so it gets a DELETE too (in the background: nothing says the node answers).
        var submitted = true;
        var submittedAnswered = false;
        try
        {
            using (var accepted = await client.SubmitAsync(work, options.SubmitTimeout, cancellationToken).ConfigureAwait(false))
            {
                submittedAnswered = accepted.Kind != NodeChunkResponseKind.Unreachable;
                if (accepted.Kind != NodeChunkResponseKind.Ready)
                {
                    // An unanswered POST may still have been accepted: the DELETE below removes it. A refusal leaves nothing to delete.
                    submitted = accepted.Kind == NodeChunkResponseKind.Unreachable;
                    var refusal = RefusalOf(accepted);
                    var outcome = refusal.Error switch
                    {
                        NodeChunkErrors.SourceChanged => ChunkOutcome.Changed("the node reports the source changed"),
                        NodeChunkErrors.Unavailable   => ChunkOutcome.Unavailable("the node cannot burn this subtitle in", clock.ElapsedMilliseconds),
                        _                             => ChunkOutcome.Failure($"the node refused the chunk: {refusal.Error} ({refusal.Detail})", clock.ElapsedMilliseconds),
                    };
                    return new RemoteChunkResult(outcome, refusal, 0, 0, null, null, null) { Failure = RemoteChunkFailure.Refused };
                }
            }

            // Init, then every segment in order.
            var terminal = await PullInitAsync(client, work, primary, options, state, clock, cancellationToken).ConfigureAwait(false);
            for (var n = work.K; terminal == null && n < work.K + work.M; n++)
            {
                var ended = await PullSegmentAsync(client, work, n, primary, options, state, clock, cancellationToken).ConfigureAwait(false);
                // A segment the chunk ended without: later ones may still exist (a start mismatch skips only the first);
                // a source change or an unavailable subtitle ends the chunk.
                if (state.Lost || ended is { Kind: ChunkOutcomeKind.SourceChanged or ChunkOutcomeKind.Unavailable }) terminal = ended;
                else if (ended != null) state.Ended ??= ended;
            }
            if (terminal != null) return Result(terminal, state, clock);

            // The node's own outcome (issues, exit code) is the truth once it has one.
            using var final = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            final.CancelAfter(options.LongPoll + NodeChunkClient.HeaderMargin);
            var status = await client.GetStatusAsync(work.ChunkId, options.LongPoll, final.Token).ConfigureAwait(false);
            if (status?.Outcome is { } node)
            {
                state.NodeElapsed = node.ElapsedMilliseconds;
                if (node.Kind == NodeChunkWire.KindName(ChunkOutcomeKind.Stopped)) state.Failure = RemoteChunkFailure.NodeStopped;
                return Result(FromNode(node), state, clock);
            }
            return Result(state.Ended ?? (state.Segments == work.M
                ? new ChunkOutcome(ChunkOutcomeKind.Completed, null, [], 0, "", clock.ElapsedMilliseconds)
                : ChunkOutcome.Failure("the node gave no outcome", clock.ElapsedMilliseconds)), state, clock);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(ChunkOutcome.Stopped(clock.ElapsedMilliseconds), state, clock);
        }
        catch (RemoteChunkException ex)
        {
            state.Failure = ex.Issue == SplitterIssueKind.InitIncompatible ? RemoteChunkFailure.InitRefused
                            : ex.NoAnswer ? RemoteChunkFailure.Unreachable
                            : ex.Overdue ? RemoteChunkFailure.Overdue : RemoteChunkFailure.Transport;
            return Result(ChunkOutcome.Failure(ex.Message, clock.ElapsedMilliseconds), state, clock, ex.Issue);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            state.Failure = RemoteChunkFailure.Transport;
            return Result(ChunkOutcome.Failure("remote chunk: " + ex.GetType().Name + ": " + ex.Message, clock.ElapsedMilliseconds), state, clock);
        }
        finally
        {
            if (submitted)
            {
                if (state.Failure == RemoteChunkFailure.Unreachable || !submittedAnswered || nodeLoss.IsCancellationRequested)
                {
                    // A node that does not answer would hold the outcome for the whole DELETE bound — the scheduler must hear now.
                    // Sent in the background (the node's TTL removes the chunk if it never arrives); likewise when the chunk was given
                    // up because its node was found lost (a sibling's NodeUnreachable, the directory's NodeLost), or given up because it
                    // delivered nothing while a viewer waited (the executor's give-up comes in on the same token), or stopped before its
                    // POST was answered. The master's own stop of an accepted chunk still awaits it: a healthy node frees its device
                    // slot before this chunk's ledger row goes, so the next chunk placed there is not refused busy.
                    _ = Task.Run(async () =>
                    {
                        try { await client.CancelAsync(work.ChunkId, options.CancelTimeout).ConfigureAwait(false); }
                        catch (Exception) { /* best effort */ }
                    });
                }
                else
                {
                    try { await client.CancelAsync(work.ChunkId, options.CancelTimeout).ConfigureAwait(false); }
                    catch (Exception) { /* best effort: the node's TTL removes it */ }
                }
            }
        }
    }

    private static async Task<ChunkOutcome?> PullInitAsync(NodeChunkClient client, NodeChunkWork work, ISegmentSink primary, RemoteChunkTransportOptions options,
                                                           PullState state, Stopwatch clock, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var response = await PollAsync(() => client.GetInitAsync(work.ChunkId, options.LongPoll, cancellationToken), options, "init", state, cancellationToken)
                .ConfigureAwait(false);
            if (response.Kind != NodeChunkResponseKind.Ready) return Terminal(response, "init", clock, state);
            byte[] init;
            var progress = new BodyProgress();
            try
            {
                // Bounded like a segment's body (5 s + its length at 512 KiB/s), not by the flat 60 s.
                init = await ReadVerifiedAsync(response, NodeChunkLimits.MaxInitBytes, options, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && progress.Bytes == 0)
            {
                throw Silent("init");
            }
            catch (Exception ex) when (Transfer(ex) && attempt + 1 < options.Retries)
            {
                await Task.Delay(options.RetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }
            Fmp4InitInfo info;
            try { info = Fmp4InitParser.Parse(init); }
            catch (InvalidDataException) { throw new RemoteChunkException("the node's init is not a fragmented MP4 init", SplitterIssueKind.MalformedInput); }
            var outcome = await primary.WriteInitAsync(init, info, cancellationToken).ConfigureAwait(false);
            if (outcome == InitWriteOutcome.Incompatible)
                throw new RemoteChunkException("the node's init is incompatible with the rendition's", SplitterIssueKind.InitIncompatible);
            state.Bytes   += init.Length;
            state.InitHash = PlaybackScheduler.ContentHash(init);
            return null;
        }
    }

    private static async Task<ChunkOutcome?> PullSegmentAsync(NodeChunkClient client, NodeChunkWork work, int n, ISegmentSink primary, RemoteChunkTransportOptions options,
                                                              PullState state, Stopwatch clock, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var response = await PollAsync(() => client.GetSegmentAsync(work.ChunkId, n, options.LongPoll, cancellationToken), options, $"segment {n}", state, cancellationToken)
                .ConfigureAwait(false);
            if (response.Kind == NodeChunkResponseKind.NotFound) state.Lost = true;        // the node no longer knows the chunk: nothing more will come
            if (response.Kind != NodeChunkResponseKind.Ready) return Terminal(response, $"segment {n}", clock, state);
            var info = response.Info;
            var length = response.Length;
            var sha = response.Sha256;
            if (info == null || info.Index != n || length is not { } bytes || bytes != info.Bytes || bytes > NodeChunkLimits.MaxSegmentBytes || sha is not { Length: 64 })
                throw new RemoteChunkException($"the node's segment {n} has no valid segment headers", SplitterIssueKind.MalformedInput);
            using var body = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            body.CancelAfter(options.BodyTimeoutFor(bytes));
            var ingested = false;
            var progress = new BodyProgress();
            var write = new SegmentWrite(n, bytes, info, async (destination, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, body.Token);
                await using var source = await response.Message!.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
                await CopyVerifiedAsync(source, destination, bytes, sha, linked.Token, progress).ConfigureAwait(false);
                ingested = true;
            });
            try
            {
                await primary.WriteSegmentAsync(write, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && body.IsCancellationRequested && progress.Bytes == 0)
            {
                throw Silent($"segment {n}");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && Transfer(ex) && attempt + 1 < options.Retries)
            {
                // The sink removed its partial file and marked the segment missing again; fetch it once more.
                await Task.Delay(options.RetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }
            // A segment the sink already had is skipped without reading the body (the scheduler's rule, as for local runs).
            state.Segments++;
            if (ingested) state.Bytes += bytes;
            state.FirstSegment ??= clock.ElapsedMilliseconds;
            return null;
        }
    }

    /// <summary>
    ///     Re-polls a long-poll until it answers something other than "not yet", within the stall bound. A call that got no response
    ///     headers within its bound ends the chunk at once (the node is gone or hung: retrying would cost the whole bound again); a
    ///     refused or reset connection is retried up to <see cref="RemoteChunkTransportOptions.Retries"/>.
    /// </summary>
    private static async Task<NodeChunkResponse> PollAsync(Func<Task<NodeChunkResponse>> call, RemoteChunkTransportOptions options, string what,
                                                           PullState state, CancellationToken cancellationToken)
    {
        // Timed on the options' clock (the system's in production; a test steps it).
        var time = options.Time ?? TimeProvider.System;
        var since = time.GetTimestamp();
        var failures = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfOverdue(options, state, time, since);
            var response = await call().ConfigureAwait(false);
            switch (response.Kind)
            {
                case NodeChunkResponseKind.NotYet:
                    failures = 0;
                    break;
                case NodeChunkResponseKind.Unreachable:
                    response.Dispose();
                    if (response.Failure == NodeChunkClient.TimedOut)
                        throw new RemoteChunkException($"the node did not answer for the {what} ({response.Failure})") { NoAnswer = true };
                    if (++failures >= options.Retries) throw new RemoteChunkException($"the node did not answer for the {what} ({response.Failure})") { NoAnswer = true };
                    await Task.Delay(options.RetryDelay, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    // A file that waited longer than the default wait's bound is a late file. Counted per chunk WITHOUT reset — a slow
                    // producer delivers its files in bursts, so an on-time file right after a late one is no sign of recovery (every
                    // slow burst brings 2+ files).
                    if (options.SlowProducerDeadline != null && response.Kind == NodeChunkResponseKind.Ready && time.GetElapsedTime(since) > options.SlowProducerStall)
                        state.LateFiles++;
                    return response;
            }
            if (time.GetElapsedTime(since) > options.StallTimeout)
            {
                response.Dispose();
                throw new RemoteChunkException($"the node produced no {what} for {options.StallTimeout.TotalSeconds:0} s");
            }
        }
    }

    /// <summary>
    ///     Gives the chunk up once it passed <see cref="RemoteChunkTransportOptions.SlowProducerDeadline"/> while its node is still
    ///     producing — before each long-poll, so a file that came after the deadline is kept and the chunk ends before the next one.
    ///     A file that has waited at least <see cref="RemoteChunkTransportOptions.SlowProducerStall"/> is a stall: the node segment
    ///     wait (<see cref="RemoteChunkTransportOptions.StallTimeout"/>) ends it, or the chunk ends here when that file comes.
    /// </summary>
    /// <remarks>
    ///     The wait is judged as of the deadline itself, not at the first check after it — checks fall one long-poll apart, so a file
    ///     that had waited less than the bound at the deadline would be taken for a stall by a check up to a long-poll later, and the
    ///     chunk cut a whole producer cycle late (124.4 s where the rule says ≈ 94 s). And a node whose files twice came later than
    ///     <see cref="RemoteChunkTransportOptions.SlowProducerStall"/> (two late files in the chunk, counted without reset, the init
    ///     included) gives its chunk up at the check after the second one, before or after the deadline: it is producing below the
    ///     default wait's pace, which a raised wait is not for. A node frozen from the start, or one whose stall never resumes, brings
    ///     no late file: the wait still ends it.
    /// </remarks>
    private static void ThrowIfOverdue(RemoteChunkTransportOptions options, PullState state, TimeProvider time, long since)
    {
        if (options.SlowProducerDeadline is not { } deadline) return;
        if (state.LateFiles >= 2)
        {
            throw new RemoteChunkException(FormattableString.Invariant(
                $"{state.LateFiles} of the node's files each took more than {options.SlowProducerStall.TotalSeconds:0} s to come (the chunk sent {time.GetElapsedTime(state.PostedAt).TotalSeconds:0} s ago): too slow, made elsewhere"))
            {
                Overdue = true,
            };
        }
        var running = time.GetElapsedTime(state.PostedAt);
        // As of the deadline: a check past it does not count the time it runs past the deadline as waiting (the poll's start moves on).
        if (running > deadline) since += (long)Math.Round((running - deadline).Ticks * (double)time.TimestampFrequency / TimeSpan.TicksPerSecond);
        if (running < deadline || time.GetElapsedTime(since) >= options.SlowProducerStall) return;
        throw new RemoteChunkException(FormattableString.Invariant(
            $"the node was still producing the chunk {running.TotalSeconds:0} s after it was sent, past its {deadline.TotalSeconds:0} s deadline: too slow, made elsewhere"))
        {
            Overdue = true,
        };
    }

    private static ChunkOutcome Terminal(NodeChunkResponse response, string what, Stopwatch clock, PullState state)
    {
        if (response.Kind == NodeChunkResponseKind.NotFound)
        {
            state.Failure = RemoteChunkFailure.Transport;
            return ChunkOutcome.Failure($"the node no longer has the chunk ({what})", clock.ElapsedMilliseconds);
        }
        var body = response.Body;
        if (body?.Error == NodeChunkErrors.Stopped || body?.Outcome?.Kind == NodeChunkWire.KindName(ChunkOutcomeKind.Stopped))
            state.Failure = RemoteChunkFailure.NodeStopped;
        if (body?.Outcome is { } outcome) return FromNode(outcome) with { ElapsedMilliseconds = clock.ElapsedMilliseconds };
        return body?.Error switch
        {
            NodeChunkErrors.SourceChanged => ChunkOutcome.Changed("the node reports the source changed"),
            NodeChunkErrors.Unavailable   => ChunkOutcome.Unavailable("the node cannot burn this subtitle in", clock.ElapsedMilliseconds),
            NodeChunkErrors.Stopped       => ChunkOutcome.Failure($"the node stopped the chunk before its {what}", clock.ElapsedMilliseconds),
            var error                     => ChunkOutcome.Failure($"the node answered {response.Status} {error} for the {what}", clock.ElapsedMilliseconds),
        };
    }

    /// <summary>
    ///     A node's outcome for the scheduler: a chunk the <b>node</b> stopped (its gate closed, it is shutting down, the deadline
    ///     passed) is a failure here — its missing segments must be produced again — while <see cref="ChunkOutcomeKind.Stopped"/>
    ///     stays reserved for the master's own cancellation.
    /// </summary>
    private static ChunkOutcome FromNode(NodeChunkOutcomeDto dto)
    {
        var outcome = NodeChunkWire.FromDto(dto);
        return outcome.Kind == ChunkOutcomeKind.Stopped ? outcome with { Kind = ChunkOutcomeKind.Failed, Error = "the node stopped the chunk" } : outcome;
    }

    /// <summary>
    ///     The refusal code of a submit the node never answered (connection refused or reset, timed out): master-side only, never
    ///     on the wire. The executor maps it to <see cref="RemoteChunkVerdict.NodeUnreachable"/>.
    /// </summary>
    public const string NoAnswer = "unreachable";

    private static NodeChunkRefusal RefusalOf(NodeChunkResponse response)
        => response.Kind == NodeChunkResponseKind.Unreachable
            ? new NodeChunkRefusal(0, NoAnswer, response.Failure ?? "no answer")
            : new NodeChunkRefusal(response.Status, response.Body?.Error ?? "http_" + response.Status, response.Body?.Detail ?? "", response.Body?.Reason);

    private static RemoteChunkResult Result(ChunkOutcome outcome, PullState state, Stopwatch clock, SplitterIssueKind? issue = null)
    {
        var issues = issue is { } kind && outcome.Issues.All(i => i.Kind != kind)
            ? outcome.Issues.Append(new SplitterIssue(kind, outcome.Error ?? kind.ToString())).ToList()
            : outcome.Issues;
        return new RemoteChunkResult(outcome with { ElapsedMilliseconds = clock.ElapsedMilliseconds, Issues = issues }, null, state.Segments, state.Bytes,
                                     state.FirstSegment, state.NodeElapsed, state.InitHash) { Failure = state.Failure };
    }

    private static bool Transfer(Exception ex) => ex is IOException or HttpRequestException or InvalidDataException or OperationCanceledException;

    /// <summary>
    ///     A body whose own bound passed before a single byte of it arrived — the node sent its response headers and
    ///     then went silent (frozen, powered off, unplugged). Like a call that gets no headers in its bound, this ends the chunk at
    ///     once as an unreachable node; a re-fetch would cost a whole long-poll + margin more against the same silent node. A body
    ///     that was arriving, only too slowly, or that broke, is still fetched again.
    /// </summary>
    private static RemoteChunkException Silent(string what) => new($"the node sent nothing of the {what} after its headers") { NoAnswer = true };

    private static async Task<byte[]> ReadVerifiedAsync(NodeChunkResponse response, int limit, RemoteChunkTransportOptions options, BodyProgress progress,
                                                        CancellationToken cancellationToken)
    {
        if (response.Length is not { } length || length > limit || response.Sha256 is not { Length: 64 } sha)
            throw new InvalidDataException("the node's init has no valid length or hash");
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(options.BodyTimeoutFor(length));
        await using var source = await response.Message!.Content.ReadAsStreamAsync(bound.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream((int)length);
        await CopyVerifiedAsync(source, buffer, length, sha, bound.Token, progress).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>
    ///     Copies exactly <paramref name="length"/> bytes, checking their SHA-256; throws <see cref="InvalidDataException"/> otherwise.
    ///     The copy buffer is pooled (a fresh 128 KiB array per segment would be large-object-heap garbage).
    /// </summary>
    private static async Task CopyVerifiedAsync(Stream source, Stream destination, long length, string sha256, CancellationToken cancellationToken,
                                                BodyProgress? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long total = 0;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, 128 * 1024), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (progress != null) progress.Bytes = total;
                if (total > length) throw new InvalidDataException("the node sent more bytes than announced");
                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        if (total != length) throw new InvalidDataException("the node's body was cut short");
        if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("the node's body does not match its hash");
    }

    /// <summary> Bytes of one body read so far (tells a silent node from a slow or broken body). </summary>
    private sealed class BodyProgress
    {
        public long Bytes;
    }

    private sealed class PullState
    {
        public int Segments;
        public long Bytes;
        public long? FirstSegment;
        public long? NodeElapsed;
        public string? InitHash;
        public ChunkOutcome? Ended;
        public bool Lost;
        public RemoteChunkFailure Failure;
        /// <summary> When the chunk was sent (<see cref="RemoteChunkTransportOptions.Time"/>'s timestamp). </summary>
        public long PostedAt;
        /// <summary>
        ///     Files of this chunk (the init included) that waited longer than <see cref="RemoteChunkTransportOptions.SlowProducerStall"/>
        ///     — never reset; two give the chunk up (only while a slow-producer deadline is set).
        /// </summary>
        public int LateFiles;
    }

    private sealed class RemoteChunkException(string message, SplitterIssueKind? issue = null) : Exception(message)
    {
        public SplitterIssueKind? Issue { get; } = issue;

        /// <summary> The node gave no answer (<see cref="RemoteChunkFailure.Unreachable"/>). </summary>
        public bool NoAnswer { get; init; }

        /// <summary> The chunk passed its deadline while still producing (<see cref="RemoteChunkFailure.Overdue"/>). </summary>
        public bool Overdue { get; init; }
    }
}
