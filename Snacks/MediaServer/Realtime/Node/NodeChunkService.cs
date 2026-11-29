using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.Models;
using Stream = System.IO.Stream;
using Snacks.Services.Cluster;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary> Tunables of <see cref="NodeChunkService"/>. </summary>
public sealed class NodeChunkOptions
{
    /// <summary> Folder (under the work directory) of chunk outputs: <c>{folder}/{chunkId}/</c>. </summary>
    public string Folder { get; set; } = "playback-chunks";

    /// <summary> How long a chunk's outputs stay after it ended or was last read. </summary>
    public TimeSpan OutputTtl { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary> Most bytes all chunk outputs may take on this node (running chunks count their estimate). </summary>
    public long MaxOutputBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary> How often expired outputs and overdue chunks are cleaned while the gate is open. </summary>
    public TimeSpan JanitorInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary> How long a running chunk may overrun its deadline before it is stopped. </summary>
    public TimeSpan DeadlineGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Longest a long-poll waits (≤ 20 s). </summary>
    public TimeSpan LongPollLimit { get; set; } = NodeChunkLimits.LongPoll;

    /// <summary> Segment payload a chunk's splitter keeps in memory before spilling into the chunk folder. </summary>
    public long SplitterMemoryLimitBytes { get; set; } = 16L << 20;

    /// <summary>
    ///     Priority of the node's playback ffmpeg: <c>AboveNormal</c> on Windows, like the master's
    ///     <c>LocalChunkExecutor</c>; elsewhere raising needs a privilege, so batch encodes are lowered instead.
    /// </summary>
    public ProcessPriorityClass? Priority { get; set; } = OperatingSystem.IsWindows() ? ProcessPriorityClass.AboveNormal : null;

    /// <summary> How long the node's pre-flight <c>HEAD</c> of a media-source URL may take. </summary>
    public TimeSpan SourceProbeTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary> Test hook: the clock. </summary>
    internal Func<DateTime>? Clock { get; set; }

    /// <summary> Test hook: the handler of the media-source pre-flight client. </summary>
    internal Func<HttpMessageHandler>? SourceProbeHandler { get; set; }

    /// <summary> Test hook: runs after an admitted chunk's folder was created, before its ffmpeg starts. </summary>
    internal Func<Task>? BeforeStart { get; set; }

    /// <summary>
    ///     Test hook: the CA bundle for https media sources in place of <see cref="PlaybackHttpInput.SystemCaBundle"/>
    ///     (ffmpeg's <c>-ca_file</c> and the trust of the pre-flight <c>HEAD</c>).
    /// </summary>
    internal Func<string?>? CaBundleOverride { get; set; }
}

/// <summary> What <see cref="NodeChunkService.SubmitAsync"/> decided. </summary>
/// <param name="Accepted"> The chunk runs (or ran: <see cref="Existing"/>). </param>
/// <param name="Existing"> A chunk with this id is already known. </param>
/// <param name="Refusal"> Why not. </param>
public sealed record NodeChunkAdmission(bool Accepted, bool Existing, NodeChunkRefusal? Refusal)
{
    internal static NodeChunkAdmission Refused(NodeChunkRefusal refusal) => new(false, false, refusal);
}

/// <summary> One read of a node chunk's init or segment. </summary>
public enum NodeChunkReadKind
{
    /// <summary> The file is ready. </summary>
    Ready,

    /// <summary> Not yet within the long-poll (<c>204</c>). </summary>
    NotYet,

    /// <summary> The chunk ended without it (<see cref="NodeChunkRead.Outcome"/> says how). </summary>
    Ended,

    /// <summary> Unknown chunk, or a segment outside it (<c>404</c>). </summary>
    NotFound,
}

/// <summary> A ready node file (init or segment). </summary>
/// <param name="Path"> Its path in the chunk folder. </param>
/// <param name="Length"> Bytes. </param>
/// <param name="Sha256"> SHA-256 (lower-case hex). </param>
/// <param name="Info"> Segment facts (segments only). </param>
/// <param name="InitHash"> <c>PlaybackScheduler.ContentHash</c> (inits only). </param>
public sealed record NodeChunkFile(string Path, long Length, string Sha256, SplitSegmentInfo? Info = null, string? InitHash = null);

/// <summary> The answer to a node chunk read. </summary>
/// <param name="Kind"> What happened. </param>
/// <param name="File"> The file (Ready). </param>
/// <param name="Outcome"> The chunk's outcome (Ended). </param>
public sealed record NodeChunkRead(NodeChunkReadKind Kind, NodeChunkFile? File = null, ChunkOutcome? Outcome = null);

/// <summary>
///     The node's chunk executor: accepts the master's transcode chunks while the
///     node playback gate is open, runs each as one ffmpeg (<see cref="FfmpegPlaybackArgs.TranscodeChunk"/> built from the
///     <b>received</b> plan and spec — never recomputed) through the same <see cref="BoxSplitter"/> + atomic sink path the
///     master uses, into node-local files the master pulls (long-poll, streamed). Enforces the node's caps (concurrent
///     chunks, per-device playback slots, output disk), keeps outputs for <see cref="NodeChunkOptions.OutputTtl"/> after a
///     chunk ended or was last read, and stops everything — processes killed, folders removed — when the gate closes.
/// </summary>
/// <remarks>
///     <para>Independent of the media server (always off on a node): no <c>mediaserver.db</c>, no <c>MediaServerDbContext</c>,
///     no <c>MediaServerFeature</c>. While the gate is closed nothing runs and the chunk folder is never touched.</para>
///     <para>Source access: a shared path is mapped and checked with <see cref="SharedStoragePathValidator"/> (the node's
///     allowlist and rewrites) and its size/mtime compared; a media-source token is turned into a URL on the master this node
///     heartbeats to (<see cref="IClusterPlaybackHost.MasterUrl"/>), checked with one <c>HEAD</c>, and read by ffmpeg over
///     HTTP (<see cref="PlaybackHttpInput"/>) — the token is the only credential on its argv and is redacted from every
///     log line and stderr tail.</para>
/// </remarks>
public sealed class NodeChunkService : IHostedService, IAsyncDisposable
{
    /// <summary> Tolerance of a shared path's modification time (network file systems round it). </summary>
    public static readonly TimeSpan SharedMtimeTolerance = TimeSpan.FromSeconds(2);

    private readonly NodePlaybackRuntime _runtime;
    private readonly IClusterPlaybackHost _host;
    private readonly NodePlaybackActivity _activity;
    private readonly NodeChunkOptions _options;
    private readonly ILogger<NodeChunkService>? _logger;
    private readonly IPlaybackBinaries _binaries;
    private readonly object _sync = new();
    private readonly Dictionary<string, NodeChunk> _chunks = new(StringComparer.Ordinal);
    private readonly Lazy<HttpClient> _probe;
    private readonly MediaSourceTrust _trust;
    private Timer? _janitor;
    private int _caWarned;
    private bool _started;
    private int _disposed;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="runtime"> The node playback runtime (gate, environment, registry, slots). </param>
    /// <param name="host"> The cluster (configuration, work directory, master URL). </param>
    /// <param name="activity"> Playback activity (drives the batch-priority hook). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="binaries"> The ffmpeg chunks run (default <see cref="PlaybackBinaries.Default"/>). </param>
    public NodeChunkService(NodePlaybackRuntime runtime, IClusterPlaybackHost host, NodePlaybackActivity activity, NodeChunkOptions options,
                            ILogger<NodeChunkService>? logger = null, IPlaybackBinaries? binaries = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(options);
        _runtime  = runtime;
        _host     = host;
        _activity = activity;
        _options  = options;
        _logger   = logger;
        _binaries = binaries ?? PlaybackBinaries.Default;
        _trust    = new MediaSourceTrust(CaBundle);
        _probe    = new Lazy<HttpClient>(() => new HttpClient(_options.SourceProbeHandler?.Invoke() ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout    = TimeSpan.FromSeconds(5),
            UseProxy          = false,
            // An https master is trusted exactly as the chunk's ffmpeg will trust it (the same CA bundle).
            SslOptions        = new System.Net.Security.SslClientAuthenticationOptions { RemoteCertificateValidationCallback = _trust.Validate },
        }) { Timeout = Timeout.InfiniteTimeSpan }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary> The CA bundle the node's ffmpeg verifies an https master against (and its pre-flight too). </summary>
    private string? CaBundle() => _options.CaBundleOverride != null ? _options.CaBundleOverride() : PlaybackHttpInput.SystemCaBundle();

    /// <summary> The chunk folder (created only while the gate is open). </summary>
    public string Folder => Path.Combine(_host.WorkDirectory, _options.Folder);

    /// <summary> Chunks running now. </summary>
    public int Running
    {
        get { lock (_sync) return _chunks.Values.Count(c => !c.Ended); }
    }

    /// <summary> Chunks known (running or keeping outputs). </summary>
    public int Count
    {
        get { lock (_sync) return _chunks.Count; }
    }

    /// <summary> Bytes the chunk outputs take (running chunks: at least their estimate). </summary>
    public long ReservedBytes
    {
        get { lock (_sync) return ReservedBytesLocked(); }
    }

    /// <summary> Process ids of the chunk ffmpeg processes running now (tests, diagnostics). </summary>
    internal IReadOnlyCollection<int> ProcessIds
    {
        get { lock (_sync) return _chunks.Values.Where(c => c.ProcessId is not null && !c.Ended).Select(c => c.ProcessId!.Value).ToList(); }
    }

    private DateTime Now => _options.Clock?.Invoke() ?? DateTime.UtcNow;

    /******************************************************************
     *  IHostedService
     ******************************************************************/

    /// <summary> Follows the gate (registered after the runtime, so the first open event is seen). </summary>
    /// <param name="cancellationToken"> Unused. </param>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_started) return Task.CompletedTask;
            _started = true;
        }
        _runtime.OpenChanged += OnOpenChanged;
        if (_runtime.IsOpen) OnOpenChanged(true);
        return Task.CompletedTask;
    }

    /// <summary> Stops every chunk (processes killed) and removes their outputs. </summary>
    /// <param name="cancellationToken"> Bounds the wait. </param>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _runtime.OpenChanged -= OnOpenChanged;
        lock (_sync) _started = false;
        await StopAllAsync("the host is stopping", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (_probe.IsValueCreated) _probe.Value.Dispose();
    }

    private void OnOpenChanged(bool open)
    {
        if (open)
        {
            Interlocked.Exchange(ref _caWarned, 0);
            lock (_sync)
            {
                if (!_started) return;
                _janitor ??= new Timer(_ => Sweep(), null, _options.JanitorInterval, _options.JanitorInterval);
            }
            // Leftovers of an earlier period (a crash) go now; never while the gate is closed.
            SweepFolder();
            return;
        }
        _ = StopAllAsync("the node no longer accepts playback chunks", CancellationToken.None);
    }

    private async Task StopAllAsync(string reason, CancellationToken cancellationToken)
    {
        List<NodeChunk> chunks;
        lock (_sync)
        {
            chunks = _chunks.Values.ToList();
            _chunks.Clear();
            _janitor?.Dispose();
            _janitor = null;
        }
        if (chunks.Count > 0) _logger?.LogInformation("Cluster playback: stopping {Count} playback chunk(s) ({Reason})", chunks.Count, reason);
        foreach (var chunk in chunks) chunk.Cancel(reason);
        try { await Task.WhenAll(chunks.Select(c => c.Run)).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false); }
        catch (Exception) { /* each runner kills its ffmpeg synchronously in its finally */ }
        foreach (var chunk in chunks) DeleteDirectory(chunk.Directory);
        if (chunks.Count > 0 || Directory.Exists(Folder)) SweepFolder();
    }

    /******************************************************************
     *  Submit
     ******************************************************************/

    /// <summary>
    ///     Validates and starts a chunk (or refuses it with the status the master understands): <c>400</c>
    ///     malformed, <c>409 incompatible | signature_mismatch | unsupported | source_changed | source_unavailable</c>,
    ///     <c>413</c>, <c>422 unavailable</c>, <c>503 busy</c> (<c>chunks</c>, <c>device</c>, <c>disk</c>, <c>testing</c>).
    /// </summary>
    /// <param name="wire"> The posted work. </param>
    /// <param name="cancellationToken"> The request. </param>
    public async Task<NodeChunkAdmission> SubmitAsync(NodeChunkWork? wire, CancellationToken cancellationToken)
    {
        if (!_runtime.IsOpen) return NodeChunkAdmission.Refused(new NodeChunkRefusal(404, NodeChunkErrors.NotFound, "the node does not accept playback chunks"));
        var work = NodeChunkWire.Decode(wire, out var refusal);
        if (work == null) return NodeChunkAdmission.Refused(refusal!);
        lock (_sync)
            if (_chunks.ContainsKey(work.ChunkId)) return new NodeChunkAdmission(true, true, null);

        // The producer and what the rung needs must be what this node has validated in this gate period.
        var environment = _runtime.Environment;
        var registry    = _runtime.Registry;
        if (environment == null || registry == null || _runtime.State == NodePlaybackStates.Testing)
            return NodeChunkAdmission.Refused(new NodeChunkRefusal(503, NodeChunkErrors.Busy, "the node is still self-testing its encoders", NodeChunkBusyReasons.Testing));
        if (ProducerRefusal(work, environment, registry, _runtime.ToneMappers) is { } producerRefusal) return NodeChunkAdmission.Refused(producerRefusal);

        // Source access (before any slot is taken: a refused source never holds one).
        PlaybackHttpInput? http = null;
        string? path = null;
        if (work.SharedPath is { } shared)
        {
            var source = SharedSource(shared, work);
            if (source.Refusal != null) return NodeChunkAdmission.Refused(source.Refusal);
            path = source.Path;
        }
        else
        {
            var source = await HttpSourceAsync(work, cancellationToken).ConfigureAwait(false);
            if (source.Refusal != null) return NodeChunkAdmission.Refused(source.Refusal);
            http = source.Input;
        }

        var estimate = EstimateBytes(work);
        NodeChunk chunk;
        lock (_sync)
        {
            if (!_runtime.IsOpen) return NodeChunkAdmission.Refused(new NodeChunkRefusal(404, NodeChunkErrors.NotFound, "the node does not accept playback chunks"));
            if (_chunks.ContainsKey(work.ChunkId)) return new NodeChunkAdmission(true, true, null);
            var running = _chunks.Values.Count(c => !c.Ended);
            if (running >= _runtime.MaxConcurrentChunks)
                return NodeChunkAdmission.Refused(new NodeChunkRefusal(503, NodeChunkErrors.Busy, "as many chunks run as this node takes", NodeChunkBusyReasons.Chunks));
            if (ReservedBytesLocked() + estimate > _options.MaxOutputBytes)
                return NodeChunkAdmission.Refused(new NodeChunkRefusal(503, NodeChunkErrors.Busy, "the node's chunk output is full", NodeChunkBusyReasons.Disk));
            var slot = _runtime.Slots.TryAcquire(work.Producer.DeviceId, work.ChunkId);
            if (slot == null)
                return NodeChunkAdmission.Refused(new NodeChunkRefusal(503, NodeChunkErrors.Busy, "the producer's device has no free playback slot", NodeChunkBusyReasons.Device));
            chunk = new NodeChunk(work, Path.Combine(Folder, work.ChunkId), estimate, slot, Now);
            _chunks[work.ChunkId] = chunk;
        }

        try
        {
            Directory.CreateDirectory(chunk.Directory);
            if (_options.BeforeStart is { } beforeStart) await beforeStart().ConfigureAwait(false);
            BurnInChunk? burnIn = null;
            if (work.Sup is { } sup)
            {
                var supPath = Path.Combine(chunk.Directory, work.Spec.BurnIn is { Matroska: true } ? "chunk.mks" : "chunk.sup");
                await File.WriteAllBytesAsync(supPath, sup, cancellationToken).ConfigureAwait(false);
                burnIn = new BurnInChunk(supPath, work.SupOffsetSeconds);
            }
            var input = new PlaybackInput(work.Version, path ?? chunk.Directory);
            // A VAAPI or Quick Sync encoder opens the device this node's transcoder detected it on.
            var run   = FfmpegPlaybackArgs.TranscodeChunk(input, work.Plan, work.K, work.M, work.Spec, work.SeekPreroll, burnIn, http,
                                                          _runtime.Environment?.DeviceOf(work.Spec.Encoder));
            // Exactly the local executor's transcode run: spill files next to the outputs, the same memory bound.
            run = run with { Splitter = run.Splitter with { SpillDirectory = chunk.Directory, MemoryLimitBytes = _options.SplitterMemoryLimitBytes } };
            // The gate may have closed since the chunk was admitted (its stop found no run to wait for and removed
            // the folder): start only while it is still open and the chunk still known — under the lock the stop takes its list
            // under, so either the stop waits for this run or this run never starts.
            bool started;
            lock (_sync)
            {
                started = _runtime.IsOpen && _chunks.TryGetValue(work.ChunkId, out var known) && ReferenceEquals(known, chunk);
                if (started) chunk.Start(Task.Run(() => RunAsync(chunk, run, http, path), CancellationToken.None));
            }
            if (!started)
            {
                lock (_sync) if (_chunks.TryGetValue(work.ChunkId, out var known) && ReferenceEquals(known, chunk)) _chunks.Remove(work.ChunkId);
                chunk.Slot.Dispose();
                DeleteDirectory(chunk.Directory);
                RemoveFolderIfClosed();
                return NodeChunkAdmission.Refused(new NodeChunkRefusal(404, NodeChunkErrors.NotFound, "the node does not accept playback chunks"));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_sync) _chunks.Remove(work.ChunkId);
            chunk.Slot.Dispose();
            DeleteDirectory(chunk.Directory);
            RemoveFolderIfClosed();
            _logger?.LogWarning("Cluster playback: chunk {ChunkId} could not start: {Error}", work.ChunkId, ex.GetType().Name);
            return NodeChunkAdmission.Refused(NodeChunkRefusal.Bad("the chunk could not be started"));
        }
        _logger?.LogDebug("Cluster playback: chunk {ChunkId} started — segments {Start}–{End} on {Encoder} ({Source})",
                          work.ChunkId, work.K, work.End - 1, work.Producer.Encoder, http != null ? "media source" : "shared path");
        return new NodeChunkAdmission(true, false, null);
    }

    private static NodeChunkRefusal? ProducerRefusal(DecodedNodeChunk work, PlaybackEnvironment environment, PlaybackEncoderRegistry registry,
                                                     ToneMapperCapabilities? toneMappers)
    {
        var encoder = work.Producer.Encoder;
        if (!NodePlaybackAdvertisementBuilder.OfferedEncoders(environment).Contains(encoder, StringComparer.Ordinal)
            || environment.SignatureOf(encoder).Id != work.Producer.SignatureId)
            return new NodeChunkRefusal(409, NodeChunkErrors.SignatureMismatch, "this node has no such encoder signature now");
        if (!NodePlaybackAdvertisementBuilder.Offers(encoder, registry.Result(encoder)))     // a GPU vendor's only once it passed
            return new NodeChunkRefusal(409, NodeChunkErrors.SignatureMismatch, "the encoder is not usable on this node now");
        var spec = work.Spec;
        if (spec.Hdr && !registry.OffersHdr(encoder))                      // only an HDR-tested HEVC encoder keeps HDR
            return new NodeChunkRefusal(409, NodeChunkErrors.Unsupported, "this node's encoder has not passed the HDR self-test");
        if (spec.ToneMapper != ToneMapper.None)
        {
            var support = toneMappers?.Mappers.FirstOrDefault(m => m.Mapper == spec.ToneMapper);
            if (support == null || !support.Serves(encoder, spec.BurnIn != null)
                || ToneMappers.RequiredFilters(spec.ToneMapper).Any(f => !environment.Filters.Contains(f)))
                return new NodeChunkRefusal(409, NodeChunkErrors.Unsupported, "this node has not validated the rung's tone mapper for this encoder");
        }
        if (spec.BurnIn != null && !environment.Capabilities.Overlay)
            return new NodeChunkRefusal(409, NodeChunkErrors.Unsupported, "this node has no overlay filter for burn-in");
        if (spec.Deinterlace && !environment.Filters.Contains("bwdif"))
            return new NodeChunkRefusal(409, NodeChunkErrors.Unsupported, "this node has no bwdif deinterlacer");
        return null;
    }

    private (string? Path, NodeChunkRefusal? Refusal) SharedSource(string shared, DecodedNodeChunk work)
    {
        var config = _host.Config;
        var ack = SharedStoragePathValidator.Validate(new JobMetadata { SharedStorageInputPath = shared }, config);
        if (ack.Mode != "shared" || ack.ResolvedInputPath == null)
        {
            _logger?.LogInformation("Cluster playback: chunk {ChunkId} refused the shared path ({Reason})", work.ChunkId, ack.Reason ?? "not accepted");
            return (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceUnavailable, "this node cannot read the source on shared storage"));
        }
        try
        {
            var info = new FileInfo(ack.ResolvedInputPath);
            if (!info.Exists || info.Length != work.Version.Size
                || Math.Abs(info.LastWriteTimeUtc.Ticks - work.Version.Mtime) > SharedMtimeTolerance.Ticks)
                return (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceChanged, "the file on shared storage is not the version the work names"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceUnavailable, "this node cannot read the source on shared storage"));
        }
        return (ack.ResolvedInputPath, null);
    }

    private async Task<(PlaybackHttpInput? Input, NodeChunkRefusal? Refusal)> HttpSourceAsync(DecodedNodeChunk work, CancellationToken cancellationToken)
    {
        var master = _host.MasterUrl;
        if (string.IsNullOrEmpty(master) || !Uri.TryCreate(master.TrimEnd('/') + "/", UriKind.Absolute, out var masterBase)
            || (masterBase.Scheme != Uri.UriSchemeHttp && masterBase.Scheme != Uri.UriSchemeHttps))
            return (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceUnavailable, "this node knows no master URL to read the media source from"));
        // On https ffmpeg verifies the master's certificate (-tls_verify 1) against the platform's CA bundle; a node without one
        // is refused here — cleanly, the master then keeps it off the token route — instead of failing every chunk in ffmpeg's
        // TLS handshake. The pre-flight below trusts that same bundle only (not the system store), so a master certificate the
        // bundle does not anchor is refused here too, never charged as a segment failure.
        string? caFile = null;
        if (masterBase.Scheme == Uri.UriSchemeHttps)
        {
            caFile = CaBundle();
            if (caFile == null)
            {
                if (Interlocked.Exchange(ref _caWarned, 1) == 0)
                    _logger?.LogWarning("Cluster playback: this node has no CA bundle for ffmpeg to verify the master's HTTPS certificate; set SSL_CERT_FILE. "
                                        + "Until then it takes playback chunks only from shared storage");
                return (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceUnavailable, "this node has no CA bundle to verify the master's certificate (set SSL_CERT_FILE)"));
            }
        }
        // Bounded range requests only where this node's ffmpeg has them (8.0+; the Docker image's 7.1 refuses the options).
        var bounded = await PlaybackHttpInput.SupportsBoundedRequestsAsync(_binaries.Ffmpeg, cancellationToken)
                                             .ConfigureAwait(false);
        PlaybackHttpInput input;
        try
        {
            input = new PlaybackHttpInput(new Uri(new Uri(masterBase.GetLeftPart(UriPartial.Authority) + "/"), "api/cluster/media-source/" + work.MediaSourceToken),
                                          caFile: caFile, boundedRequests: bounded);
        }
        catch (ArgumentException)
        {
            return (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceUnavailable, "the master URL is not usable"));
        }
        var status = await ProbeSourceAsync(input, work.Version.Size, cancellationToken).ConfigureAwait(false);
        return status switch
        {
            SourceProbe.Ok      => (input, null),
            SourceProbe.Changed => (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceChanged, "the master reports the source changed")),
            _                   => (null, new NodeChunkRefusal(409, NodeChunkErrors.SourceUnavailable, "the media source could not be read from this node")),
        };
    }

    private enum SourceProbe { Ok, Changed, Unavailable }

    /// <summary> One <c>HEAD</c> of the media source: OK when it answers with the work's size, Changed on <c>409</c>. </summary>
    private async Task<SourceProbe> ProbeSourceAsync(PlaybackHttpInput input, long size, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.SourceProbeTimeout);
        try
        {
            using var request  = new HttpRequestMessage(HttpMethod.Head, input.Url);
            using var response = await _probe.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict) return SourceProbe.Changed;
            if (response.StatusCode != HttpStatusCode.OK) return SourceProbe.Unavailable;
            // No length (a proxy, a non-standard HEAD answer) says nothing about the file: unavailable, not changed.
            return response.Content.Headers.ContentLength switch
            {
                null                  => SourceProbe.Unavailable,
                var length when length == size => SourceProbe.Ok,
                _                     => SourceProbe.Changed,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return SourceProbe.Unavailable;
        }
    }

    private static long EstimateBytes(DecodedNodeChunk work)
    {
        var seconds = 0.0;
        for (var n = work.K; n < work.End; n++) seconds += work.Plan.DurationOf(n);
        // VBV peak (max rate + one buffer per segment) with room to spare, plus the init and spill slack.
        var bits = work.Spec.MaxRate * seconds + work.Spec.BufferSize * (double)work.M;
        return (long)Math.Min(long.MaxValue / 4, bits / 8 * 1.5) + (1L << 20);
    }

    private long ReservedBytesLocked() => _chunks.Values.Sum(c => c.Ended ? c.BytesWritten : Math.Max(c.Estimate, c.BytesWritten));

    /******************************************************************
     *  Run
     ******************************************************************/

    private async Task RunAsync(NodeChunk chunk, PlaybackRun run, PlaybackHttpInput? http, string? path)
    {
        var clock = Stopwatch.StartNew();
        var outcome = ChunkOutcome.Failure("the chunk ended unexpectedly", 0);
        try
        {
            outcome = await ProduceAsync(chunk, run, clock).ConfigureAwait(false);
            if (outcome.Kind == ChunkOutcomeKind.Failed)
            {
                // A source replaced mid-run reads as an ffmpeg failure: tell the master what it was.
                if (http != null && await ProbeSourceAsync(http, chunk.Work.Version.Size, CancellationToken.None).ConfigureAwait(false) == SourceProbe.Changed)
                    outcome = outcome with { Kind = ChunkOutcomeKind.SourceChanged };
                else if (path != null && SharedChanged(path, chunk.Work))
                    outcome = outcome with { Kind = ChunkOutcomeKind.SourceChanged };
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            outcome = ChunkOutcome.Failure(ex.GetType().Name + ": " + ex.Message, clock.ElapsedMilliseconds);
        }
        finally
        {
            // Every exit path frees the device slot and publishes an outcome (long-polls end at once).
            chunk.Slot.Dispose();
            outcome = Redacted(outcome, chunk.Work.MediaSourceToken);
            chunk.End(outcome, Now);
        }
        if (outcome.Kind is ChunkOutcomeKind.Completed or ChunkOutcomeKind.Stopped)
            _logger?.LogDebug("Cluster playback: chunk {ChunkId} {Outcome} after {Elapsed} ms", chunk.Work.ChunkId, NodeChunkWire.KindName(outcome.Kind), outcome.ElapsedMilliseconds);
        else
            _logger?.LogInformation("Cluster playback: chunk {ChunkId} {Outcome}: {Error}", chunk.Work.ChunkId, NodeChunkWire.KindName(outcome.Kind), outcome.Error);
        bool kept;
        lock (_sync) kept = _chunks.TryGetValue(chunk.Work.ChunkId, out var known) && ReferenceEquals(known, chunk);
        if (!kept) DeleteDirectory(chunk.Directory);
    }

    /// <summary> Runs the chunk's ffmpeg through the splitter into the chunk folder (the local executor's transcode path). </summary>
    private async Task<ChunkOutcome> ProduceAsync(NodeChunk chunk, PlaybackRun run, Stopwatch clock)
    {
        ChunkOutcome outcome;
        using (_activity.BeginChunk())
        {
            try
            {
                var sink   = new NodeChunkSink(chunk);
                var result = await PlaybackFfmpegRunner.RunAsync(_binaries.Ffmpeg, run, sink, chunk.Token,
                                                                 priority: _options.Priority, onStarted: pid => chunk.ProcessId = pid).ConfigureAwait(false);
                // The token goes before anything is cut — a cut through it would leave a prefix the exact
                // replacement no longer finds (ffmpeg prints the input URL in its errors).
                var token  = chunk.Work.MediaSourceToken;
                var stderr = MediaSourceTokenText.Redact(result.StandardError, token);
                var issues = result.Primary.Issues.Select(i => i with { Message = MediaSourceTokenText.Redact(i.Message, token) }).ToList();
                if (issues.Count == 0)
                {
                    outcome = new ChunkOutcome(ChunkOutcomeKind.Completed, null, issues, result.ExitCode, stderr, clock.ElapsedMilliseconds);
                }
                else
                {
                    var error = string.Join("; ", issues.Select(i => i.Kind + ": " + i.Message)).Trim();
                    outcome = new ChunkOutcome(ChunkOutcomeKind.Failed, error.Length <= 500 ? error : error[..500], issues, result.ExitCode, stderr,
                                               clock.ElapsedMilliseconds);
                }
            }
            catch (OperationCanceledException) when (chunk.Token.IsCancellationRequested)
            {
                outcome = ChunkOutcome.Stopped(clock.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                outcome = ChunkOutcome.Failure(ex.GetType().Name + ": " + ex.Message, clock.ElapsedMilliseconds);
            }
        }
        return outcome;
    }

    private static bool SharedChanged(string path, DecodedNodeChunk work)
    {
        try
        {
            var info = new FileInfo(path);
            return !info.Exists || info.Length != work.Version.Size || Math.Abs(info.LastWriteTimeUtc.Ticks - work.Version.Mtime) > SharedMtimeTolerance.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary> <paramref name="outcome"/> with every occurrence of <paramref name="token"/> redacted. </summary>
    private static ChunkOutcome Redacted(ChunkOutcome outcome, string? token)
    {
        if (string.IsNullOrEmpty(token)) return outcome;
        string R(string? text) => MediaSourceTokenText.Redact(text ?? "", token);
        return outcome with
        {
            Error         = outcome.Error == null ? null : R(outcome.Error),
            StandardError = R(outcome.StandardError),
            Issues        = outcome.Issues.Select(i => i with { Message = R(i.Message) }).ToList(),
        };
    }

    /******************************************************************
     *  Reads
     ******************************************************************/

    /// <summary> Whether a chunk with this (validated) id is known. </summary>
    /// <param name="chunkId"> A chunk id. </param>
    public bool Contains(string chunkId)
    {
        lock (_sync) return _chunks.ContainsKey(chunkId);
    }

    /// <summary> Waits up to <paramref name="wait"/> (≤ the long-poll limit) for the chunk's init. </summary>
    /// <param name="chunkId"> A validated chunk id. </param>
    /// <param name="wait"> Longest wait. </param>
    /// <param name="cancellationToken"> The request. </param>
    public Task<NodeChunkRead> ReadInitAsync(string chunkId, TimeSpan wait, CancellationToken cancellationToken)
        => ReadAsync(chunkId, null, wait, cancellationToken);

    /// <summary> Waits up to <paramref name="wait"/> for segment <paramref name="n"/> of the chunk. </summary>
    /// <param name="chunkId"> A validated chunk id. </param>
    /// <param name="n"> A plan segment index. </param>
    /// <param name="wait"> Longest wait. </param>
    /// <param name="cancellationToken"> The request. </param>
    public Task<NodeChunkRead> ReadSegmentAsync(string chunkId, int n, TimeSpan wait, CancellationToken cancellationToken)
        => ReadAsync(chunkId, n, wait, cancellationToken);

    private async Task<NodeChunkRead> ReadAsync(string chunkId, int? segment, TimeSpan wait, CancellationToken cancellationToken)
    {
        NodeChunk? chunk;
        lock (_sync) _chunks.TryGetValue(chunkId, out chunk);
        if (chunk == null) return new NodeChunkRead(NodeChunkReadKind.NotFound);
        if (segment is { } n && (n < chunk.Work.K || n >= chunk.Work.End)) return new NodeChunkRead(NodeChunkReadKind.NotFound);
        var limit = Clamp(wait);
        var until = Stopwatch.StartNew();
        while (true)
        {
            chunk.Touch(Now);
            var (file, ended, outcome, changed) = chunk.Look(segment);
            if (file != null) return new NodeChunkRead(NodeChunkReadKind.Ready, file);
            if (ended) return new NodeChunkRead(NodeChunkReadKind.Ended, null, outcome);
            var remaining = limit - until.Elapsed;
            if (remaining <= TimeSpan.Zero) return new NodeChunkRead(NodeChunkReadKind.NotYet);
            try { await changed.WaitAsync(remaining, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { return new NodeChunkRead(NodeChunkReadKind.NotYet); }
            lock (_sync)
                if (!_chunks.ContainsKey(chunkId)) return new NodeChunkRead(NodeChunkReadKind.NotFound);
        }
    }

    /// <summary> The chunk's status, after waiting up to <paramref name="wait"/> for it to end. Null when unknown. </summary>
    /// <param name="chunkId"> A validated chunk id. </param>
    /// <param name="wait"> Longest wait (0 = answer now). </param>
    /// <param name="cancellationToken"> The request. </param>
    public async Task<NodeChunkStatusDto?> StatusAsync(string chunkId, TimeSpan wait, CancellationToken cancellationToken)
    {
        NodeChunk? chunk;
        lock (_sync) _chunks.TryGetValue(chunkId, out chunk);
        if (chunk == null) return null;
        var limit = Clamp(wait);
        var until = Stopwatch.StartNew();
        while (true)
        {
            chunk.Touch(Now);
            var (_, ended, _, changed) = chunk.Look(-1);
            var remaining = limit - until.Elapsed;
            if (ended || remaining <= TimeSpan.Zero) break;
            try { await changed.WaitAsync(remaining, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { break; }
        }
        return chunk.Status();
    }

    /// <summary> Cancels a chunk (its ffmpeg is killed), removes its outputs and forgets it. Unknown ids are no-ops. </summary>
    /// <param name="chunkId"> A validated chunk id. </param>
    public async Task CancelAsync(string chunkId)
    {
        NodeChunk? chunk;
        lock (_sync)
        {
            if (!_chunks.Remove(chunkId, out chunk)) return;
        }
        chunk.Cancel("cancelled by the master");
        try { await chunk.Run.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (Exception) { /* the runner kills synchronously in its finally */ }
        DeleteDirectory(chunk.Directory);
    }

    private TimeSpan Clamp(TimeSpan wait)
        => wait < TimeSpan.Zero ? TimeSpan.Zero : wait > _options.LongPollLimit ? _options.LongPollLimit : wait;

    /******************************************************************
     *  Janitor
     ******************************************************************/

    /// <summary> Removes expired outputs and stops overdue chunks (also called by tests). </summary>
    internal void Sweep()
    {
        var now = Now;
        List<NodeChunk> expired = [], overdue = [];
        lock (_sync)
        {
            foreach (var chunk in _chunks.Values)
            {
                if (chunk.Ended && now - chunk.LastActivity > _options.OutputTtl) expired.Add(chunk);
                else if (!chunk.Ended && now > chunk.Deadline + _options.DeadlineGrace) overdue.Add(chunk);
            }
            foreach (var chunk in expired) _chunks.Remove(chunk.Work.ChunkId);
        }
        foreach (var chunk in overdue)
        {
            _logger?.LogInformation("Cluster playback: chunk {ChunkId} overran its deadline and was stopped", chunk.Work.ChunkId);
            chunk.Cancel("deadline");
        }
        foreach (var chunk in expired) DeleteDirectory(chunk.Directory);
    }

    /// <summary> Deletes every entry of the chunk folder that is not a known chunk's directory. </summary>
    private void SweepFolder()
    {
        var folder = Folder;
        try
        {
            if (!Directory.Exists(folder)) return;
            HashSet<string> live;
            lock (_sync) live = _chunks.Values.Select(c => c.Directory).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                if (live.Contains(entry)) continue;
                if (Directory.Exists(entry)) DeleteDirectory(entry);
                else try { File.Delete(entry); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next sweep */ }
            }
            lock (_sync)
                if (_chunks.Count == 0 && !_runtime.IsOpen) try { Directory.Delete(folder); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not empty */ }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug("Cluster playback: the chunk folder could not be cleaned: {Error}", ex.GetType().Name);
        }
    }

    /// <summary> Removes the (empty) chunk folder while the gate is closed and no chunk is known (a late starter's folder). </summary>
    private void RemoveFolderIfClosed()
    {
        lock (_sync)
        {
            if (_chunks.Count > 0 || _runtime.IsOpen) return;
            try { if (Directory.Exists(Folder) && !Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next open sweeps it */ }
        }
    }

    private static void DeleteDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next sweep removes it */ }
    }

    /******************************************************************
     *  One chunk
     ******************************************************************/

    /// <summary> A chunk the node accepted: its work, folder, outputs, outcome and long-poll signal. </summary>
    internal sealed class NodeChunk
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancel = new();
        private readonly Dictionary<int, NodeChunkFile> _segments = new();
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NodeChunkFile? _init;
        private ChunkOutcome? _outcome;
        private DateTime _lastActivity;
        private long _bytes;

        public NodeChunk(DecodedNodeChunk work, string directory, long estimate, IDisposable slot, DateTime now)
        {
            Work          = work;
            Directory     = directory;
            Estimate      = estimate;
            Slot          = slot;
            Deadline      = now + work.Deadline;
            _lastActivity = now;
        }

        public DecodedNodeChunk Work { get; }
        public string Directory { get; }
        public long Estimate { get; }
        public IDisposable Slot { get; }
        public DateTime Deadline { get; }
        public Task Run { get; private set; } = Task.CompletedTask;
        public int? ProcessId { get; set; }
        public CancellationToken Token => _cancel.Token;

        public bool Ended
        {
            get { lock (_gate) return _outcome != null; }
        }

        public long BytesWritten
        {
            get { lock (_gate) return _bytes; }
        }

        public DateTime LastActivity
        {
            get { lock (_gate) return _lastActivity; }
        }

        public void Start(Task run) => Run = run;

        public void Touch(DateTime now)
        {
            lock (_gate) if (now > _lastActivity) _lastActivity = now;
        }

        public void Cancel(string reason)
        {
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { /* ended */ }
        }

        /// <summary> The file of <paramref name="segment"/> (null = the init; −1 = none), whether the chunk ended, and the signal to wait on. </summary>
        public (NodeChunkFile? File, bool Ended, ChunkOutcome? Outcome, Task Changed) Look(int? segment)
        {
            lock (_gate)
            {
                NodeChunkFile? file = segment switch
                {
                    null => _init,
                    -1   => null,
                    { } n => _segments.GetValueOrDefault(n),
                };
                return (file, _outcome != null, _outcome, _changed.Task);
            }
        }

        public void InitWritten(NodeChunkFile file)
        {
            lock (_gate)
            {
                _init = file;
                _bytes += file.Length;
            }
            Signal();
        }

        public void SegmentWritten(NodeChunkFile file)
        {
            lock (_gate)
            {
                _segments[file.Info!.Index] = file;
                _bytes += file.Length;
            }
            Signal();
        }

        public void End(ChunkOutcome outcome, DateTime now)
        {
            lock (_gate)
            {
                _outcome ??= outcome;
                if (now > _lastActivity) _lastActivity = now;
            }
            Signal();
        }

        public NodeChunkStatusDto Status()
        {
            lock (_gate)
            {
                return new NodeChunkStatusDto
                {
                    ChunkId  = Work.ChunkId,
                    State    = _outcome == null ? "running" : "ended",
                    Start    = Work.K,
                    End      = Work.End,
                    Init     = _init != null,
                    Segments = _segments.Keys.OrderBy(n => n).ToList(),
                    Outcome  = _outcome == null ? null : NodeChunkWire.ToDto(_outcome),
                };
            }
        }

        private void Signal()
        {
            TaskCompletionSource previous;
            lock (_gate)
            {
                previous = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            previous.TrySetResult();
        }
    }

    /// <summary>
    ///     The node-local sink of a chunk: atomic files in the chunk folder (<see cref="DirectorySegmentSink"/>'s write rule),
    ///     with each file's SHA-256 computed while it is written, then published to the chunk's long-poll waiters.
    /// </summary>
    private sealed class NodeChunkSink(NodeChunk chunk) : ISegmentSink
    {
        private readonly DirectorySegmentSink _files = new(chunk.Directory);

        public async ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
        {
            var outcome = await _files.WriteInitAsync(init, info, cancellationToken).ConfigureAwait(false);
            if (outcome == InitWriteOutcome.Written)
                chunk.InitWritten(new NodeChunkFile(_files.InitPath, init.Length, Convert.ToHexStringLower(SHA256.HashData(init)), null, PlaybackScheduler.ContentHash(init)));
            return outcome;
        }

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            var path = _files.SegmentPath(segment.Index);
            string? sha = null;
            await DirectorySegmentSink.WriteAtomicallyAsync(path, async (stream, ct) =>
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var hashing = new HashingWriteStream(stream, hash)) await segment.WriteToAsync(hashing, ct).ConfigureAwait(false);
                sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            }, cancellationToken).ConfigureAwait(false);
            chunk.SegmentWritten(new NodeChunkFile(path, segment.Length, sha!, segment.Info));
        }
    }

    /// <summary> A write-only pass-through stream that feeds every byte into a hash. </summary>
    private sealed class HashingWriteStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            hash.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hash.AppendData(buffer.Span);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing) { /* the inner stream belongs to the atomic writer */ }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary> Redaction of media-source tokens in text (every log line, stderr tail and wire outcome). </summary>
public static class MediaSourceTokenText
{
    /// <summary> <c>tok_…</c> + the token's last 4 characters. </summary>
    /// <param name="token"> A token. </param>
    public static string Short(string? token) => string.IsNullOrEmpty(token) ? "tok_…" : "tok_…" + token[Math.Max(0, token.Length - 4)..];

    /// <summary> Shortest piece of a token at a cut edge of the text that is redacted (shorter ones carry next to nothing). </summary>
    private const int EdgePiece = 6;

    private static readonly System.Text.RegularExpressions.Regex RoutePattern =
        new(@"media-source/(?!tok_…)([A-Za-z0-9_-]+)", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    ///     <paramref name="text"/> with every trace of a media-source token removed: every occurrence of <paramref name="token"/>
    ///     replaced by <see cref="Short"/>; also anything after <c>media-source/</c> (another token, or one cut
    ///     short: <c>tok_…</c> + its last 4 characters for a whole one, nothing of a partial one), and a piece of
    ///     <paramref name="token"/> at either edge of a text that was cut (a tail that starts inside it, a text cut inside it).
    /// </summary>
    /// <param name="text"> Text (stderr, an error). </param>
    /// <param name="token"> The token (null = route pattern only). </param>
    public static string Redact(string text, string? token)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var redacted = string.IsNullOrEmpty(token) ? text : text.Replace(token, Short(token), StringComparison.Ordinal);
        redacted = RoutePattern.Replace(redacted, m => m.Groups[1].Value.Length == 43 ? "media-source/" + Short(m.Groups[1].Value) : "media-source/tok_…");
        if (string.IsNullOrEmpty(token) || token.Length < EdgePiece) return redacted;
        // A text that starts inside the token (a tail cut from the end) begins with one of its suffixes …
        for (var length = Math.Min(token.Length - 1, redacted.Length); length >= EdgePiece; length--)
            if (redacted.StartsWith(token.AsSpan(token.Length - length), StringComparison.Ordinal)) { redacted = "tok_…" + redacted[length..]; break; }
        // … and one cut inside it ends with one of its prefixes.
        for (var length = Math.Min(token.Length - 1, redacted.Length); length >= EdgePiece; length--)
            if (redacted.EndsWith(token.AsSpan(0, length), StringComparison.Ordinal)) { redacted = redacted[..^length] + "tok_…"; break; }
        return redacted;
    }
}
