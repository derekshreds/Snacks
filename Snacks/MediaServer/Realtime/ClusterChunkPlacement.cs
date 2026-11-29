using System.Globalization;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services.Slots;

namespace Snacks.MediaServer.Realtime;

/******************************************************************
 *  Options and settings
 ******************************************************************/

/// <summary> Tunables of <see cref="ClusterChunkPlacement"/>. </summary>
public sealed class ClusterChunkPlacementOptions
{
    /// <summary>
    ///     A node whose last heartbeat is older than this is not placed on. Null (the default) = three of the cluster's heartbeat
    ///     intervals, at least 15 s (30 s with the default 10 s interval), so it follows a shorter interval.
    /// </summary>
    public TimeSpan? HeartbeatFreshness { get; set; }

    /// <summary>
    ///     How long the segments of a chunk whose burn-in <c>.sup</c> was too large to ship are produced on this host only (the
    ///     next attempt would build the same file).
    /// </summary>
    public TimeSpan LocalOnlyLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     How long a node that advertises <c>testing</c> before it lists any encoder (its environment probe has not finished)
    ///     counts as a producer about to appear for every rung (<see cref="ClusterChunkPlacement.ProducerPending"/>):
    ///     the node's self-test budget (20 s) plus one heartbeat (10 s), from the first time this advertisement was seen.
    /// </summary>
    public TimeSpan UnlistedTestingGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> How long a node that failed a chunk (no answer, stalled, stopped it) gets no new chunk. </summary>
    public TimeSpan NodeCooldown { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> How long a node device that answered <c>503 busy</c> gets no new chunk. </summary>
    public TimeSpan BusyCooldown { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     How long a node gets no new chunk after one of its chunks was given up because it delivered nothing while a viewer waited
    ///     (<see cref="RemoteChunkVerdict.Stalled"/>): shorter than <see cref="NodeCooldown"/> — the node may only have been slow once.
    /// </summary>
    public TimeSpan StallCooldown { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary> A node given up again within this long of its last <see cref="RemoteChunkVerdict.Stalled"/> cools for <see cref="NodeCooldown"/>. </summary>
    public TimeSpan StallRepeatWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     How long a lesson that may be transient keeps a node's route or producer out —
    ///     <see cref="RemoteChunkVerdict.SourceUnavailable"/> (a pre-flight that timed out on a busy master, a network or mount blip)
    ///     and <see cref="RemoteChunkVerdict.MissedForcedIdr"/>. Its advertisement does not change while it runs (its self-tests
    ///     rerun only when its gate opens), so without an expiry one blip would keep the node out until it restarts. Lessons that
    ///     cannot pass (another build, a signature gone, a producer that cannot make the rung) still hold until it advertises anew.
    /// </summary>
    public TimeSpan TransientExclusionLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> Streams first: at most one library job stopped per device in this long. </summary>
    public TimeSpan PreemptionInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary> Streams first: a device a stream took from a library job stays held for streams until none used it for this long. </summary>
    public TimeSpan PlaybackHoldQuiet { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary> Streams first: how long a stream waits for a stopped job's hardware encoder session before trying elsewhere. </summary>
    public TimeSpan PreemptionStopWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary> A node's per-chunk overhead (POST → first segment beyond its encode time) before one was measured. </summary>
    public double OverheadSeedSeconds { get; set; } = 0.8;

    /// <summary> Extra overhead of a chunk whose node reads the source through a media-source token. </summary>
    public double TokenSourceOverheadSeconds { get; set; } = 0.3;

    /// <summary> Weight of a new sample in a node's overhead average. </summary>
    public double OverheadEwmaWeight { get; set; } = 0.3;

    /// <summary> Test and simulation seam: the clock (UTC) in place of <see cref="DateTime.UtcNow"/>. </summary>
    internal Func<DateTime>? Clock { get; set; }
}

/// <summary> The media-server settings placement reads on every decision. </summary>
/// <param name="LocalEncodingEnabled"> <c>PlaybackLocalEncodingEnabled</c>: this host encodes playback chunks too (default true). </param>
/// <param name="LocalLimit"> <c>PlaybackLocalMaxConcurrency</c>, for the admin views (the scheduler passes its own limit to placement). </param>
/// <param name="Running"> Whether the media server runs (the cluster dashboard shows playback slots only then). </param>
public readonly record struct ClusterPlacementSettings(bool LocalEncodingEnabled, int? LocalLimit = null, bool Running = true);

/// <summary> Why a remote chunk ended without its segments, as placement learns from it (<see cref="ClusterChunkPlacement.Report"/>). </summary>
public enum RemoteChunkVerdict
{
    /// <summary> Delivered (or stopped by the master): nothing to learn but its overhead. </summary>
    Delivered,

    /// <summary> The node did not answer, stalled, lost or stopped the chunk: it gets no chunk for <see cref="ClusterChunkPlacementOptions.NodeCooldown"/>. </summary>
    NodeFailed,

    /// <summary> The producer's device was full on the node (<c>503 busy</c>). </summary>
    Busy,

    /// <summary>
    ///     The node gave no answer at all (connection refused or reset, or a timed-out request): like
    ///     <see cref="NodeFailed"/>, and the node's other running chunks are given up at once (they wait on the same dead node).
    /// </summary>
    NodeUnreachable,

    /// <summary> The node runs another build than this master (<c>409 incompatible</c>): never again until its advertisement changes. </summary>
    Incompatible,

    /// <summary> The node no longer has that encoder signature, or it is not usable (<c>409 signature_mismatch</c>). </summary>
    SignatureGone,

    /// <summary>
    ///     The producer cannot make this rung (<c>409 unsupported</c>, or its init did not declare the open rung's spec): that
    ///     (node, encoder, pipeline) is not placed on again until the advertisement changes.
    /// </summary>
    Unsupported,

    /// <summary>
    ///     The node cannot read the source the way it was offered (<c>409 source_unavailable</c>, or a shared path it reads as another
    ///     version): that route is out for <see cref="ClusterChunkPlacementOptions.TransientExclusionLifetime"/> — a timed-out
    ///     pre-flight or a mount blip passes.
    /// </summary>
    SourceUnavailable,

    /// <summary>
    ///     A one-segment chunk still missed its forced IDR (<c>MissingSyncSample</c>, not a late preroll start): that
    ///     (node, encoder, pipeline) is kept off the rung kind for <see cref="ClusterChunkPlacementOptions.TransientExclusionLifetime"/>
    ///     (the miss may be that source's, not the producer's). A producer whose init does not declare the rung stays
    ///     <see cref="Unsupported"/>.
    /// </summary>
    MissedForcedIdr,

    /// <summary>
    ///     The scheduler gave the chunk up: its node delivered nothing while a viewer needed its next file now. The node gets no chunk for
    ///     <see cref="ClusterChunkPlacementOptions.StallCooldown"/>, or <see cref="ClusterChunkPlacementOptions.NodeCooldown"/> when it was
    ///     given up before within <see cref="ClusterChunkPlacementOptions.StallRepeatWindow"/>; its other chunks run on.
    /// </summary>
    Stalled,
}

/******************************************************************
 *  Placement
 ******************************************************************/

/// <summary>
///     The master's chunk placement: for every transcode chunk the scheduler starts,
///     the fastest free slot among this host's encoder (unless <c>PlaybackLocalEncodingEnabled</c> is off) and — for an
///     <b>open</b> rung only — every ready cluster node that advertises a capable producer. It books the chunk in the cluster's
///     <see cref="SlotLedger"/> as a <see cref="SlotClass.Playback"/> row (the ledger is the final word on a free slot), and
///     answers the session layer (<see cref="IRenditionProducers.MayMix"/>: open the rung?) and admission
///     (<see cref="IPlaybackCapacitySource"/>: the cluster's (node, device) budgets).
/// </summary>
/// <remarks>
///     <para><b>Hard filters</b> (else not a candidate): a node that is compatible, <c>ready</c>, heard from within
///     <see cref="ClusterChunkPlacementOptions.HeartbeatFreshness"/> and not cooling down; a usable advertised encoder of the
///     rung's codec family (HEVC: <c>hevc_videotoolbox</c> only; the level it emits is the one the rung declares); for a
///     tone-mapped rung a validated mapper of exactly that kind serving that encoder (never substituted); <c>overlay</c> for
///     burn-in, <c>bwdif</c> for deinterlacing; a playback slot on that device; a way to read the source (shared path offered
///     to it, or a media-source token).</para>
///     <para><b>Score</b> = expected completion time of the requested range: media seconds ÷ (speed ÷ (chunks already on that
///     device + 1)) + the node's measured overhead (POST → first segment beyond its encode time, seeded 0.8 s; + 0.3 s for a
///     token source) for every chunk the producer needs for it (a 1-segment producer pays it per segment); 0 overhead locally. Ties: this host, then a shared path, then the most free slots. A first chunk after play or seek is
///     1–2 segments, so this host wins unless it is busy or disabled; later ~30 s chunks hide a node's overhead in the buffer.</para>
///     <para><b>Chunk length</b>: a producer whose forced IDRs are unreliable (its self-test, or a runtime miss on this master)
///     gets 1-segment chunks; a node at most <see cref="NodeChunkLimits.MaxSegmentsPerChunk"/>.</para>
///     <para>Every member runs under the scheduler's lock or the session layer's: in-memory only.</para>
/// </remarks>
public sealed class ClusterChunkPlacement : IChunkPlacement, IRenditionProducers, IPlaybackCapacitySource
{
    private readonly object _gate = new();
    private readonly IClusterPlaybackHost _host;
    private readonly IClusterPlaybackNodeSource _nodes;
    private readonly PlaybackEncoderRegistry? _encoders;
    private readonly Func<SlotLedger?> _ledger;
    private readonly Func<ClusterPlacementSettings> _settings;
    private readonly ClusterChunkPlacementOptions _options;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly Func<IStreamPreemption?> _preemption;
    /// <summary> Cooling nodes: until when, and the advertisement they had then — a new one ends it. </summary>
    private readonly Dictionary<string, (DateTime Until, string? Advert)> _cooldown = new(StringComparer.Ordinal);

    /// <summary> Remote chunks placed per device key while no slot ledger books them (hosts without the cluster). </summary>
    private readonly Dictionary<string, int> _unbooked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _busy = new(StringComparer.Ordinal);
    /// <summary> When each node last had a chunk given up as <see cref="RemoteChunkVerdict.Stalled"/>. </summary>
    private readonly Dictionary<string, DateTime> _lastStalled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Advert, Dictionary<string, DateTime?> Keys)> _excluded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _downgraded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _overhead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _nodeLoss = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _localOnly = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Advert, DateTime Since)> _testingUnlisted = new(StringComparer.Ordinal);
    private long _tryPlaceCalls;
    private int _localRunning;
    private long _placedLocal, _placedRemote;

    /// <summary> Creates placement (DI). </summary>
    /// <param name="host"> The cluster. </param>
    /// <param name="directory"> Nodes that advertise playback chunks. </param>
    /// <param name="encoders"> This master's encoder registry (speeds, traits). </param>
    /// <param name="transcoder"> The cluster's slot ledger, resolved on first use (absent in hosts without the cluster). </param>
    /// <param name="settings"> Media server settings (<c>PlaybackLocalEncodingEnabled</c>, <c>PlaybackLocalMaxConcurrency</c>). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="advertisement">
    ///     The transcoder's playback holder: its <c>LocalPlaybackCapacity</c> is pointed at <c>PlaybackLocalMaxConcurrency</c>, the
    ///     default playback cap of this host's own devices in the ledger.
    /// </param>
    /// <param name="feature"> The media server's state (the cluster dashboard's playback slots exist only while it is on). </param>
    /// <param name="peers"> The media-source token table, resolved when a node card is built. </param>
    public ClusterChunkPlacement(IClusterPlaybackHost host, ClusterPlaybackNodeDirectory directory, PlaybackEncoderRegistry encoders, TranscoderServices transcoder,
                                 MediaServerSettingsStore settings, ClusterChunkPlacementOptions options, ILogger<ClusterChunkPlacement> logger,
                                 Snacks.Services.Cluster.ClusterPlaybackAdvertisement? advertisement = null, MediaServerFeature? feature = null,
                                 MediaServerPeers? peers = null)
        : this(host, directory, encoders, LazyLedger(transcoder),
               () => new ClusterPlacementSettings(settings.Current.PlaybackLocalEncodingEnabled, settings.Current.PlaybackLocalMaxConcurrency, feature?.IsEnabled ?? true),
               options, logger, () => transcoder.Cluster?.StreamPreemption)
    {
        // Resolved when a node card is built (the token table depends on more of the module than placement does).
        SourceMismatches = nodeId => peers?.SourceTokens is { } tokens ? tokens.LastMismatch(nodeId, options.TransientExclusionLifetime) : null;
        if (advertisement == null) return;
        advertisement.LocalPlaybackCapacity = () => settings.Current.PlaybackLocalMaxConcurrency;
        advertisement.SlotUsage = SlotUsage;
    }

    /// <summary>
    ///     The last media-source read of a node refused for its address (<see cref="ClusterMediaSourceTokens.LastMismatch"/>),
    ///     which the node card names while the node is kept off the token route; null = none known.
    /// </summary>
    internal Func<string, MediaSourceMismatch?>? SourceMismatches { get; set; }

    /// <summary> Test and simulation constructor. </summary>
    /// <param name="host"> The cluster. </param>
    /// <param name="nodes"> Nodes that advertise playback chunks. </param>
    /// <param name="encoders"> Encoder registry (null = default speeds, every producer assumed reliable). </param>
    /// <param name="ledger"> The slot ledger (null = this placement counts slots itself). </param>
    /// <param name="settings"> Settings. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="preemption"> Streams first: stops library jobs for streams (null = never). </param>
    internal ClusterChunkPlacement(IClusterPlaybackHost host, IClusterPlaybackNodeSource nodes, PlaybackEncoderRegistry? encoders, Func<SlotLedger?> ledger,
                                   Func<ClusterPlacementSettings> settings, ClusterChunkPlacementOptions options, Microsoft.Extensions.Logging.ILogger? logger = null,
                                   Func<IStreamPreemption?>? preemption = null)
    {
        _preemption = preemption ?? (() => null);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        _host     = host;
        _nodes    = nodes;
        _encoders = encoders;
        _ledger   = ledger;
        _settings = settings;
        _options  = options;
        _logger   = logger;
        _nodes.NodeLost += NodeLost;
        _nodes.NodeRecovered += NodeRecovered;
    }

    private static Func<SlotLedger?> LazyLedger(TranscoderServices transcoder)
    {
        ArgumentNullException.ThrowIfNull(transcoder);
        return () => transcoder.Ledger;
    }

    private DateTime Now => _options.Clock?.Invoke() ?? DateTime.UtcNow;

    /// <summary> <see cref="ClusterChunkPlacementOptions.HeartbeatFreshness"/>, or three of the cluster's heartbeat intervals (≥ 15 s). </summary>
    private TimeSpan Freshness => _options.HeartbeatFreshness ?? TimeSpan.FromSeconds(Math.Max(15, 3 * Math.Max(1, _host.Config.HeartbeatIntervalSeconds)));

    /// <summary> Chunks placed on this host and on nodes since start (diagnostics, tests). </summary>
    internal (long Local, long Remote) Placed
    {
        get { lock (_gate) return (_placedLocal, _placedRemote); }
    }

    /// <summary> This host's playback chunks running now. </summary>
    public int LocalRunning
    {
        get { lock (_gate) return _localRunning; }
    }

    /******************************************************************
     *  Producers
     ******************************************************************/

    /// <summary> One producer that could run a rung: this host's encoder or a node's. </summary>
    internal sealed record Producer(
        ClusterPlaybackNode? Node, string Encoder, string? SignatureId, string ClusterDevice, string DeviceKey, string? ProducerId,
        bool Reliable, IReadOnlyDictionary<string, double>? Seeds, bool SharedPath)
    {
        public bool Remote => Node != null;
    }

    /// <summary> Encoders that emit a rung's codec family: libx264, VideoToolbox, and the GPU vendors' H.264 and HEVC encoders. </summary>
    private static bool EmitsFamily(string encoder, VideoTranscodeSpec rung)
        => PlaybackEncoders.IsKnown(encoder) && PlaybackEncoders.IsHevc(encoder) == (rung.VideoCodec == "hevc");

    /// <summary>
    ///     The node's advertisement identity: exclusions learned from refusals hold until it changes. The test time counts in
    ///     whole seconds — the same advertisement reaches the master through the heartbeat reply (milliseconds) and the
    ///     handshake body (100 ns ticks), and must not look new every time one replaces the other.
    /// </summary>
    internal static string AdvertIdentity(NodePlaybackCapabilities advert)
        => string.Create(CultureInfo.InvariantCulture,
                         $"{advert.CompatibilityId}|{advert.FfmpegBuildHash}|{(advert.TestedAt is { } at ? at.Ticks / TimeSpan.TicksPerSecond : 0)}|{advert.State}");

    /// <summary>
    ///     Whether a refusal keeps <paramref name="key"/> (<c>node</c>, <c>shared</c>, <c>token</c>, <c>sig:…</c>, <c>rung:…</c>) of
    ///     <paramref name="node"/> out now: until its advertisement changes, or — for a transient lesson — until its expiry.
    /// </summary>
    private bool ExcludedLocked(ClusterPlaybackNode node, string key, DateTime now)
    {
        if (!_excluded.TryGetValue(node.NodeId, out var entry)) return false;
        if (entry.Advert != AdvertIdentity(node.Advertisement))
        {
            _excluded.Remove(node.NodeId);                          // a new advertisement: what was learned is retried
            return false;
        }
        if (!entry.Keys.TryGetValue(key, out var until)) return false;
        if (until is not { } expiry || expiry > now) return true;
        entry.Keys.Remove(key);                                     // a transient lesson expired: retried
        return false;
    }

    /// <summary>
    ///     Whether what placement learned leaves <paramref name="node"/> no chunk at all — another build, no way left
    ///     to the source, or every usable advertised encoder's signature gone. Such a node shows <c>excluded</c> and offers no slots.
    ///     (A producer kept off one rung kind still serves the others: not counted here.)
    /// </summary>
    private bool WhollyExcludedLocked(ClusterPlaybackNode node, DateTime now)
    {
        if (!_excluded.ContainsKey(node.NodeId)) return false;
        if (ExcludedLocked(node, "node", now)) return true;
        var shared = _host.OffersSharedStorageTo(node.NodeId) && !ExcludedLocked(node, "shared", now);
        if (!shared && ExcludedLocked(node, "token", now)) return true;
        var signed = (node.Advertisement.Encoders ?? []).Where(e => e is { Usable: true } && !string.IsNullOrEmpty(e.SignatureId)).ToList();
        return signed.Count > 0 && signed.All(e => ExcludedLocked(node, "sig:" + e.SignatureId, now));
    }

    private static string PipelineKey(string encoder, VideoTranscodeSpec rung) => "rung:" + encoder + "|" + PlaybackEncoderRegistry.PipelineOf(rung);

    /// <summary>
    ///     The nodes' producers that pass every hard filter for <paramref name="rung"/> (capacity aside). Cool-downs count unless
    ///     <paramref name="ignoreCooldown"/> (the session layer asks whether the cluster could ever help this rung).
    /// </summary>
    private List<Producer> RemoteProducersLocked(VideoTranscodeSpec rung, DateTime now, bool ignoreCooldown)
    {
        var producers = new List<Producer>();
        var self = _host.Config.NodeId;
        foreach (var node in _nodes.Nodes)
        {
            var advert = node.Advertisement;
            if (!node.Compatible || node.NodeId == self || advert is not { AcceptsChunks: true, State: "ready" }) continue;
            if (node.Status is NodeStatus.Unreachable or NodeStatus.Offline || node.Suspect || string.IsNullOrEmpty(node.IpAddress) || node.Port <= 0) continue;
            if (now - node.LastHeartbeat > Freshness) continue;
            if (!ignoreCooldown && CoolingLocked(node, now)) continue;
            if (ExcludedLocked(node, "node", now)) continue;
            if (rung.BurnIn is { } burnIn && !ClusterPlaybackProtocol.BurnsIn(advert, burnIn)) continue;   // its format too
            if (rung.Deinterlace && !advert.Filters.Contains("bwdif")) continue;
            var shared = _host.OffersSharedStorageTo(node.NodeId) && !ExcludedLocked(node, "shared", now);
            if (!shared && ExcludedLocked(node, "token", now)) continue;
            foreach (var encoder in advert.Encoders ?? [])
            {
                if (encoder == null || !encoder.Usable || string.IsNullOrEmpty(encoder.SignatureId) || !EmitsFamily(encoder.Encoder, rung)) continue;
                if (rung.Hdr && !encoder.Hdr10) continue;                    // an HDR rung needs an HDR-tested HEVC encoder
                if (ExcludedLocked(node, "sig:" + encoder.SignatureId, now) || ExcludedLocked(node, PipelineKey(encoder.Encoder, rung), now)) continue;
                if (rung.ToneMapper != ToneMapper.None && !MapsTones(advert, rung, encoder.Encoder)) continue;
                var device = string.IsNullOrEmpty(encoder.DeviceId) ? ClusterPlaybackProtocol.ClusterDeviceOf(encoder.Encoder) ?? "cpu" : encoder.DeviceId;
                if (ClusterCapacityAdvertised(advert, device) <= 0) continue;
                var producerId = ClusterPlaybackProtocol.ProducerId(node.NodeId, encoder.SignatureId);
                producers.Add(new Producer(node, encoder.Encoder, encoder.SignatureId, device, node.NodeId + "/" + device, producerId,
                                           encoder.ForcedIdrReliable && !_downgraded.Contains(producerId), encoder.Speeds, shared));
            }
        }
        return producers;
    }

    /// <summary> Whether the node validated exactly the rung's mapper for <paramref name="encoder"/> (with an overlay when burning in). </summary>
    private static bool MapsTones(NodePlaybackCapabilities advert, VideoTranscodeSpec rung, string encoder)
    {
        var name = ToneMappers.Name(rung.ToneMapper);
        var mapper = advert.ToneMappers?.FirstOrDefault(m => m != null && m.Mapper == name);
        if (mapper == null) return false;
        if (ToneMappers.RequiredFilters(rung.ToneMapper).Any(f => !advert.Filters.Contains(f))) return false;
        var support = new ToneMapperSupport(rung.ToneMapper, mapper.SoftwareFrames, mapper.HardwareEncoders ?? []);
        return support.Serves(encoder, rung.BurnIn != null);
    }

    private static int ClusterCapacityAdvertised(NodePlaybackCapabilities advert, string device)
        => advert.Devices?.FirstOrDefault(d => d != null && d.DeviceId == device)?.MaxConcurrency ?? 0;

    /// <summary> This host's producer for a rung: its decided encoder (the session chose it from this host's environment). </summary>
    private Producer LocalProducer(VideoTranscodeSpec rung)
    {
        var traits = _encoders?.Traits(rung.Encoder);
        // The detected device that runs it (an AMD GPU's VAAPI encoders book the amd device, not intel).
        return new Producer(null, rung.Encoder, null, ClusterPlaybackProtocol.ClusterDeviceOf(rung.Encoder, _host.LocalDevices) ?? "cpu", PlaybackEncoderRegistry.DeviceOf(rung.Encoder),
                            null, traits is not { ForcedIdrReliable: false }, null, false);
    }

    private double SpeedOf(Producer producer, string? sourceClass, VideoTranscodeSpec rung)
    {
        if (producer.Remote)
        {
            if (_encoders != null) return _encoders.EstimateProducer(producer.ProducerId!, producer.Seeds, sourceClass, rung).Speed;
            return producer.Seeds != null && producer.Seeds.TryGetValue(PlaybackEncoderRegistry.RungClassOf(rung), out var seed) && seed > 0 ? seed : 2.0;
        }
        return _encoders?.Estimate(rung.Encoder, sourceClass ?? "", rung).Speed ?? 2.0;
    }

    /******************************************************************
     *  IChunkPlacement
     ******************************************************************/

    /// <inheritdoc/>
    public ChunkPlacementResult TryPlace(ChunkPlacementRequest request)
    {
        Interlocked.Increment(ref _tryPlaceCalls);
        if (request.Rendition.Transcode is not { } rung || request.End <= request.Start) return new ChunkPlacementResult(null, false);
        var settings = _settings();
        var ledger = _ledger();
        var self = _host.Config.NodeId;
        lock (_gate)
        {
            var now = Now;
            var candidates = CandidatesLocked(request, rung, settings, ledger, self, now, excludeNodeId: null, out var eligible);
            // Streams first: a free GPU slot anywhere, then a library job stopped on a GPU, the CPU last.
            var ordered = candidates.OrderBy(c => c.Score)
                                    .ThenBy(c => c.Producer.Remote ? 1 : 0)
                                    .ThenBy(c => c.Producer.SharedPath ? 0 : 1)
                                    .ThenByDescending(c => c.Free)
                                    .ToList();
            foreach (var (producer, _, _, most, speed) in ordered.Where(c => !OnCpu(c.Producer)))
                if (TakeLocked(producer, most, speed, request, ledger, self) is { } placed) return placed;
            if (request.MayPreempt)
            {
                if (StreamsFirstLocked(request, rung, settings, ledger, self, now, out var waiting) is { } freed) return freed;
                if (waiting) return new ChunkPlacementResult(null, true);    // a library job is stopping for this stream: not the CPU
            }
            foreach (var (producer, _, _, most, speed) in ordered.Where(c => OnCpu(c.Producer)))
                if (TakeLocked(producer, most, speed, request, ledger, self) is { } placed) return placed;
            return new ChunkPlacementResult(null, eligible);
        }
    }

    private static bool OnCpu(Producer producer) => string.Equals(producer.ClusterDevice, "cpu", StringComparison.Ordinal);

    /// <summary> Reserves <paramref name="producer"/>'s slot for the request and builds its placement; null when its slot was taken. Under <c>_gate</c>. </summary>
    private ChunkPlacementResult? TakeLocked(Producer producer, int? most, double speed, ChunkPlacementRequest request, SlotLedger? ledger, string? self)
    {
        var name = Path.GetFileName(request.Rendition.Input.Path);
        if (!producer.Remote)
        {
            var booked = ledger != null && !string.IsNullOrEmpty(self) && KnowsLocalDevice(producer.ClusterDevice);
            if (booked && !ledger!.TryReserve(self!, producer.ClusterDevice, request.ChunkId, name, SlotClass.Playback)) return null;
            _localRunning++;
            _placedLocal++;
            _stopping.Remove((self ?? "") + "/" + producer.ClusterDevice);
            return new ChunkPlacementResult(new ChunkPlacement
            {
                Encoder = producer.Encoder, DeviceKey = producer.DeviceKey, ClusterDevice = producer.ClusterDevice, MaxSegments = most,
                ExpectedSpeed = speed, Reservation = new Slot(this, booked ? ledger : null, request.ChunkId, local: true, null, self, producer.ClusterDevice, name),
            }, false);
        }
        var node = producer.Node!;
        if (ledger != null && !ledger.TryReserve(node.NodeId, producer.ClusterDevice, request.ChunkId, name, SlotClass.Playback)) return null;
        if (ledger == null) _unbooked[producer.DeviceKey] = _unbooked.GetValueOrDefault(producer.DeviceKey) + 1;
        _placedRemote++;
        _stopping.Remove(producer.DeviceKey);
        return new ChunkPlacementResult(new ChunkPlacement
        {
            NodeId = node.NodeId, Producer = string.IsNullOrEmpty(node.Name) ? node.NodeId : node.Name, Label = ClusterPlaybackProtocol.NodeLabel(node.NodeId),
            Encoder = producer.Encoder,
            SignatureId = producer.SignatureId, ProducerId = producer.ProducerId, DeviceKey = producer.DeviceKey, ClusterDevice = producer.ClusterDevice,
            MaxSegments = most, NodeBaseUrl = BaseUrlOf(node), PeerAddress = node.IpAddress, SharedPath = producer.SharedPath, ExpectedSpeed = speed,
            Reservation = new Slot(this, ledger, request.ChunkId, local: false, ledger == null ? producer.DeviceKey : null),
        }, false);
    }

    /******************************************************************
     *  Streams first
     ******************************************************************/

    /// <summary> When each (node/device) last had a library job stopped for a stream (one per <see cref="ClusterChunkPlacementOptions.PreemptionInterval"/>). </summary>
    private readonly Dictionary<string, DateTime> _lastPreempted = new(StringComparer.Ordinal);

    /// <summary> Devices with a hardware session limit whose stopped library job has not given its session back yet: the stream waits for it. </summary>
    private readonly Dictionary<string, DateTime> _stopping = new(StringComparer.Ordinal);

    /// <summary>
    ///     Streams first: no GPU has a free slot for a stream's chunk, so the library job with the least progress on a GPU that
    ///     could run it is stopped (requeued as pending, not failed) and the chunk takes its slot. Only devices whose streams are
    ///     below their Streams cap and that are full at Max encodes because of library jobs qualify; a finishing job (uploading,
    ///     downloading, muxing, placing, ≥ 90 %) is never stopped; one stop per device per
    ///     <see cref="ClusterChunkPlacementOptions.PreemptionInterval"/>; the device is then held for streams
    ///     (<see cref="SlotLedger.HoldForPlayback"/>) so the stopped job does not restart there while they play. On a device with
    ///     a hardware session limit the chunk waits for the job's session to close (<paramref name="waiting"/>) instead of
    ///     opening one beside it. Library jobs never stop streams. Under <c>_gate</c>, in-memory only.
    /// </summary>
    private ChunkPlacementResult? StreamsFirstLocked(ChunkPlacementRequest request, VideoTranscodeSpec rung, ClusterPlacementSettings settings,
                                                     SlotLedger? ledger, string? self, DateTime now, out bool waiting)
    {
        waiting = false;
        var preemption = _preemption();
        if (ledger == null || preemption == null) return null;

        var gpus = new List<(Producer Producer, string NodeId)>();
        if (settings.LocalEncodingEnabled && !string.IsNullOrEmpty(self) && _localRunning < request.LocalLimit)
        {
            var local = LocalProducer(rung);
            if (!OnCpu(local) && KnowsLocalDevice(local.ClusterDevice)) gpus.Add((local, self!));
        }
        if (request.Rendition.IsOpen && !LocalOnlyLocked(request.Rendition.Key, request.Start, request.End, now))
        {
            foreach (var producer in RemoteProducersLocked(rung, now, ignoreCooldown: false))
                if (!OnCpu(producer) && !(_busy.TryGetValue(producer.DeviceKey, out var busyUntil) && busyUntil > now))
                    gpus.Add((producer, producer.Node!.NodeId));
        }

        // A stop already under way on a device this chunk could use: wait for it rather than stop a second job.
        foreach (var (producer, nodeId) in gpus)
        {
            if (_stopping.TryGetValue(nodeId + "/" + producer.ClusterDevice, out var until) && until > now)
            {
                waiting = true;
                return null;
            }
        }

        SlotReservation? victim = null;
        (Producer Producer, string NodeId) target = default;
        var least = int.MaxValue;
        var rows = ledger.EnumerateAll();
        var why = gpus.Count == 0 ? new List<string> { "no GPU producer for this rung" } : new List<string>();
        foreach (var (producer, nodeId) in gpus.DistinctBy(g => g.NodeId + "/" + g.Producer.ClusterDevice))
        {
            var device = producer.ClusterDevice;
            var at = (nodeId == self ? "local" : nodeId) + "/" + device;
            if (_lastPreempted.TryGetValue(nodeId + "/" + device, out var last) && now - last < _options.PreemptionInterval) { why.Add(at + ": stopped a job moments ago"); continue; }
            var streams = ledger.UsedDeviceSlots(nodeId, device, SlotClass.Playback);
            var streamCap = ledger.PlaybackDeviceCapacity(nodeId, device);
            if (streams >= streamCap) { why.Add($"{at}: streams full ({streams}/{streamCap})"); continue; }   // stopping a library job frees nothing
            var library = ledger.UsedDeviceSlots(nodeId, device, SlotClass.Batch);
            var total = ledger.TotalDeviceCapacity(nodeId, device);
            if (library == 0 || library + streams < total) { why.Add($"{at}: {library} library + {streams} streams of {total}"); continue; }
            foreach (var row in rows)
            {
                if (row.Class != SlotClass.Batch || row.NodeId != nodeId || row.DeviceId != device) continue;
                if (!preemption.CanPreempt(row, out var progress)) { why.Add($"{at}: {row.FileName}: {preemption.WhyNot(row)}"); continue; }
                if (progress >= StreamPreemption.FinishingProgress) { why.Add($"{at}: {row.FileName} is finishing ({progress} %)"); continue; }
                if (victim == null || progress < least || (progress == least && row.ReservedAt > victim.ReservedAt))
                {
                    victim = row;
                    least = progress;
                    target = (producer, nodeId);
                }
            }
        }
        if (victim == null)
        {
            NoStopLocked(rung, now, why);
            return null;
        }
        if (!preemption.Preempt(victim)) return null;

        var (gpu, gpuNode) = (target.Producer!, target.NodeId!);
        var gpuDevice = gpu.ClusterDevice;
        var key = gpuNode + "/" + gpuDevice;
        if (_lastPreempted.Count >= 4096) _lastPreempted.Clear();
        _lastPreempted[key] = now;
        ledger.HoldForPlayback(gpuNode, gpuDevice, ledger.UsedDeviceSlots(gpuNode, gpuDevice, SlotClass.Playback) + 1, _options.PlaybackHoldQuiet);
        _logger?.LogInformation("Streams first: stopping library job {File} ({Progress} %) on {Node}/{Device} for a stream",
                                victim.FileName, least, gpuNode, gpuDevice);
        if (ledger.SessionLimit(gpuNode, gpuDevice) != null)
        {
            // A hard encoder-session limit (NVENC): the chunk starts once the job's session has closed and its row is released.
            _stopping[key] = now + _options.PreemptionStopWait;
            waiting = true;
            return null;
        }
        ledger.Release(victim.JobId, ReleaseReason.Preempted);
        var (most, speed) = EstimateLocked(gpu, gpuNode, request, rung, ledger);
        return TakeLocked(gpu, most, speed, request, ledger, self);
    }

    private DateTime _lastNoStopLog;

    /// <summary> Says (at most every 30 s) why a waiting stream found every GPU full and no library job to stop. </summary>
    private void NoStopLocked(VideoTranscodeSpec rung, DateTime now, List<string> why)
    {
        if (now - _lastNoStopLog < TimeSpan.FromSeconds(30)) return;
        _lastNoStopLog = now;
        _logger?.LogInformation("Streams first: a stream ({Encoder}) waits for a GPU and no library job can be stopped: {Why}",
                                rung.Encoder, why.Count == 0 ? "nothing to stop" : string.Join("; ", why.Distinct()));
    }

    /// <summary> Chunk length and expected speed of <paramref name="producer"/> for the request, as <see cref="CandidatesLocked"/> scores them. </summary>
    private (int? Most, double Speed) EstimateLocked(Producer producer, string nodeId, ChunkPlacementRequest request, VideoTranscodeSpec rung, SlotLedger ledger)
    {
        var used = ledger.UsedDeviceSlots(nodeId, producer.ClusterDevice, SlotClass.Playback);
        var speed = SpeedOf(producer, request.SourceClass, rung) / (used + BatchSharing(ledger, nodeId, producer.ClusterDevice) + 1);
        int? most = producer.Remote ? (producer.Reliable ? NodeChunkLimits.MaxSegmentsPerChunk : 1) : (producer.Reliable ? null : 1);
        return (most, speed);
    }

    /// <inheritdoc/>
    /// <remarks> <see cref="TryPlace"/>'s candidates (<see cref="CandidatesLocked"/>): a producer with a free slot now, nothing reserved. </remarks>
    public bool HasFreeProducer(ChunkPlacementRequest request, string? excludeNodeId)
    {
        if (request.Rendition.Transcode is not { } rung || request.End <= request.Start) return false;
        var settings = _settings();
        var ledger = _ledger();
        var self = _host.Config.NodeId;
        lock (_gate) return CandidatesLocked(request, rung, settings, ledger, self, Now, excludeNodeId, out _).Count > 0;
    }

    /// <summary>
    ///     Every producer with a free slot for <paramref name="request"/> now, with its score (the expected completion time of the range),
    ///     free slots, chunk length and expected speed — this host's encoder unless local encoding is off, and every node passing the hard
    ///     filters (an open rung only), but none of <paramref name="excludeNodeId"/>. <paramref name="eligible"/>: whether any producer of the
    ///     rung exists at all, free or not (a full cluster rather than none). Under <c>_gate</c>.
    /// </summary>
    private List<(Producer Producer, double Score, int Free, int? MaxSegments, double Speed)> CandidatesLocked(
        ChunkPlacementRequest request, VideoTranscodeSpec rung, ClusterPlacementSettings settings, SlotLedger? ledger, string? self, DateTime now,
        string? excludeNodeId, out bool eligible)
    {
        var candidates = new List<(Producer Producer, double Score, int Free, int? MaxSegments, double Speed)>();
        eligible = false;
        if (settings.LocalEncodingEnabled)
        {
            eligible = true;
            var local = LocalProducer(rung);
            var booked = ledger != null && !string.IsNullOrEmpty(self) && KnowsLocalDevice(local.ClusterDevice);
            var used = booked ? ledger!.UsedDeviceSlots(self!, local.ClusterDevice, SlotClass.Playback) : _localRunning;
            var cap  = booked ? ledger!.PlaybackDeviceCapacity(self!, local.ClusterDevice) : request.LocalLimit;
            if (_localRunning < request.LocalLimit && used < cap)
            {
                var most = local.Reliable ? (int?)null : 1;
                var speed = SpeedOf(local, request.SourceClass, rung) / (used + BatchSharing(ledger, booked ? self : null, local.ClusterDevice) + 1);
                candidates.Add((local, MediaOf(request) / Math.Max(0.01, speed), cap - used, most, speed));
            }
        }
        if (request.Rendition.IsOpen && !LocalOnlyLocked(request.Rendition.Key, request.Start, request.End, now))
        {
            foreach (var producer in RemoteProducersLocked(rung, now, ignoreCooldown: false))
            {
                var node = producer.Node!;
                if (excludeNodeId != null && node.NodeId == excludeNodeId) continue;
                eligible = true;
                if (_busy.TryGetValue(producer.DeviceKey, out var busyUntil) && busyUntil > now) continue;
                var cap  = ledger?.PlaybackDeviceCapacity(node.NodeId, producer.ClusterDevice) ?? ClusterCapacityAdvertised(node.Advertisement, producer.ClusterDevice);
                var used = ledger?.UsedDeviceSlots(node.NodeId, producer.ClusterDevice, SlotClass.Playback) ?? _unbooked.GetValueOrDefault(producer.DeviceKey);
                if (used >= cap) continue;
                var most = producer.Reliable ? NodeChunkLimits.MaxSegmentsPerChunk : 1;
                var speed = SpeedOf(producer, request.SourceClass, rung) / (used + BatchSharing(ledger, node.NodeId, producer.ClusterDevice) + 1);
                var overhead = (_overhead.TryGetValue(node.NodeId, out var measured) ? measured : _options.OverheadSeedSeconds)
                               + (producer.SharedPath ? 0 : _options.TokenSourceOverheadSeconds);
                // The whole requested range, in as many chunks as this producer needs (each pays the node's overhead).
                var chunks = (int)Math.Ceiling((request.End - request.Start) / (double)most);
                candidates.Add((producer, MediaOf(request) / Math.Max(0.01, speed) + overhead * chunks, cap - used, most, speed));
            }
        }
        return candidates;
    }

    /// <summary>
    ///     Batch encodes on <paramref name="device"/> of <paramref name="nodeId"/> that a playback chunk shares its
    ///     time with — a <c>cpu</c> device runs batch and playback encodes side by side (batch is lowered only as root with
    ///     CAP_SYS_NICE), so a node mid-batch-encode scores slower than an idle one. Score only, never the cap; 0 for hardware
    ///     encoders (their sessions are separate) or without a ledger.
    /// </summary>
    private static int BatchSharing(SlotLedger? ledger, string? nodeId, string device)
        => ledger != null && !string.IsNullOrEmpty(nodeId) && device == "cpu" ? ledger.UsedDeviceSlots(nodeId, device, SlotClass.Batch) : 0;

    private bool KnowsLocalDevice(string device)
    {
        // Before (or without) hardware detection the ledger cannot resolve this host's device: the chunk then runs unbooked under
        // the local limit alone, as on a single-host media server.
        foreach (var known in _host.LocalDevices)
            if (known != null && known.DeviceId == device) return true;
        return false;
    }

    private Uri BaseUrlOf(ClusterPlaybackNode node)
        => new UriBuilder(_host.Config.UseHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, node.IpAddress, node.Port).Uri;

    /// <summary> Media seconds of the request's range. </summary>
    private static double MediaOf(ChunkPlacementRequest request)
    {
        var descriptor = request.Rendition;
        var end = Math.Min(request.End, descriptor.Count);
        return Math.Max(0.1, descriptor.EndOf(end - 1) - descriptor.StartOf(request.Start));
    }

    /// <inheritdoc/>
    public void Release(ChunkPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        placement.Reservation?.Dispose();
    }

    /// <inheritdoc/>
    public void Idle(ChunkPlacement placement, bool idle)
    {
        ArgumentNullException.ThrowIfNull(placement);
        (placement.Reservation as Slot)?.Idle(idle);
    }

    /// <inheritdoc/>
    public int TranscodeSlots(int localLimit)
    {
        var settings = _settings();
        var ledger = _ledger();
        lock (_gate)
        {
            var now = Now;
            var slots = settings.LocalEncodingEnabled ? Math.Max(1, localLimit) : 0;
            var self = _host.Config.NodeId;
            foreach (var node in _nodes.Nodes)
            {
                var advert = node.Advertisement;
                if (!node.Compatible || node.NodeId == self || advert is not { AcceptsChunks: true, State: "ready" }) continue;
                if (node.Status is NodeStatus.Unreachable or NodeStatus.Offline || node.Suspect || now - node.LastHeartbeat > Freshness) continue;
                if (CoolingLocked(node, now)) continue;
                // A node placement would never use counts nothing (the scheduler and admission read this count).
                if (WhollyExcludedLocked(node, now)) continue;
                var devices = (advert.Encoders ?? []).Where(e => e is { Usable: true } && !ExcludedLocked(node, "sig:" + e.SignatureId, now))
                                                     .Select(e => e.DeviceId).Distinct(StringComparer.Ordinal);
                foreach (var device in devices)
                    slots += ledger?.PlaybackDeviceCapacity(node.NodeId, device) ?? ClusterCapacityAdvertised(advert, device);
            }
            return slots;
        }
    }

    /// <inheritdoc/>
    public void Downgrade(ChunkPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        if (placement.ProducerId == null) return;
        lock (_gate)
        {
            if (_downgraded.Count >= 4096) _downgraded.Clear();
            if (_downgraded.Add(placement.ProducerId))
                _logger?.LogWarning("Cluster playback: node {Node}'s {Encoder} missed a forced keyframe; its chunks cover one segment from now on",
                                    placement.Producer, placement.Encoder);
        }
    }

    /// <summary>
    ///     What a remote chunk taught placement (the remote executor's feedback): its node's overhead (POST → first segment beyond
    ///     its encode time), or a verdict that keeps the node, a device, a signature, a rung kind or a source route out for a while.
    /// </summary>
    /// <param name="placement"> The chunk's placement. </param>
    /// <param name="verdict"> What happened. </param>
    /// <param name="overheadSeconds"> The measured overhead, when the chunk delivered its first segment. </param>
    /// <param name="rung"> The rung (for <see cref="RemoteChunkVerdict.Unsupported"/> and <see cref="RemoteChunkVerdict.MissedForcedIdr"/>). </param>
    public void Report(ChunkPlacement placement, RemoteChunkVerdict verdict, double? overheadSeconds = null, VideoTranscodeSpec? rung = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        if (placement.NodeId is not { } nodeId) return;
        var advert = _nodes.Nodes.FirstOrDefault(n => n.NodeId == nodeId)?.Advertisement;
        lock (_gate)
        {
            var now = Now;
            if (overheadSeconds is { } sample && double.IsFinite(sample))
            {
                var weight = Math.Clamp(_options.OverheadEwmaWeight, 0.01, 1);
                var clamped = Math.Clamp(sample, 0, 30);
                _overhead[nodeId] = _overhead.TryGetValue(nodeId, out var old) ? old * (1 - weight) + clamped * weight : clamped;
            }
            switch (verdict)
            {
                case RemoteChunkVerdict.NodeFailed:
                case RemoteChunkVerdict.NodeUnreachable:
                    CoolLocked(nodeId, advert, now);
                    break;
                case RemoteChunkVerdict.Stalled:
                    var again = _lastStalled.TryGetValue(nodeId, out var last) && now - last <= _options.StallRepeatWindow;
                    if (_lastStalled.Count >= 4096) _lastStalled.Clear();
                    _lastStalled[nodeId] = now;
                    CoolLocked(nodeId, advert, now, again ? _options.NodeCooldown : _options.StallCooldown);
                    break;
                case RemoteChunkVerdict.Busy:
                    _busy[placement.DeviceKey] = now + _options.BusyCooldown;
                    break;
                case RemoteChunkVerdict.Incompatible:
                    Exclude(nodeId, advert, "node");
                    break;
                case RemoteChunkVerdict.SignatureGone when placement.SignatureId != null:
                    Exclude(nodeId, advert, "sig:" + placement.SignatureId);
                    break;
                case RemoteChunkVerdict.Unsupported when rung != null:
                    Exclude(nodeId, advert, PipelineKey(placement.Encoder, rung));
                    break;
                case RemoteChunkVerdict.SourceUnavailable:
                    Exclude(nodeId, advert, placement.SharedPath ? "shared" : "token", now + _options.TransientExclusionLifetime);
                    break;
                case RemoteChunkVerdict.MissedForcedIdr when rung != null:
                    Exclude(nodeId, advert, PipelineKey(placement.Encoder, rung), now + _options.TransientExclusionLifetime);
                    break;
            }
            if (verdict != RemoteChunkVerdict.Delivered)
                _logger?.LogInformation("Cluster playback: node {Node} {Verdict} a chunk ({Encoder} on {Device})", placement.Producer, verdict, placement.Encoder, placement.ClusterDevice);
        }
        // Its other running chunks wait on the same node that does not answer: give them up now, not one stall bound each.
        if (verdict == RemoteChunkVerdict.NodeUnreachable) CancelNodeChunks(nodeId);
    }

    /// <inheritdoc/>
    public void Failed(ChunkPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        Report(placement, RemoteChunkVerdict.NodeFailed);
    }

    /// <inheritdoc/>
    public bool EncodesLocally => _settings().LocalEncodingEnabled;

    /// <summary> Calls of <see cref="TryPlace"/> (diagnostics, tests). </summary>
    internal long TryPlaceCalls => Interlocked.Read(ref _tryPlaceCalls);

    /// <inheritdoc/>
    /// <remarks>
    ///     <see cref="TryPlace"/> reads only the rung (<see cref="RemoteProducersLocked"/>, the local producer), whether the rendition
    ///     is open, the local limit and — for the score — the source class; the range and the chunk id do not change whether a slot
    ///     is free, except for a range kept on this host (<see cref="LocalOnlyLocked"/>), which has no shared key. Where library jobs
    ///     may be stopped for streams, whether the request may stop one is part of the key too (an encode-ahead's "full" must not
    ///     stand for a waiting viewer's chunk).
    /// </remarks>
    public string? PlacementClass(ChunkPlacementRequest request)
    {
        if (request.Rendition.Transcode is not { } rung) return null;
        lock (_gate)
            if (request.Rendition.IsOpen && LocalOnlyLocked(request.Rendition.Key, request.Start, request.End, Now)) return null;
        var stops = request.MayPreempt && _preemption() != null ? "|stops" : "";
        return string.Create(CultureInfo.InvariantCulture,
                             $"{rung.Canonical}|open={(request.Rendition.IsOpen ? 1 : 0)}|local={request.LocalLimit}|src={request.SourceClass}{stops}");
    }

    /// <inheritdoc/>
    /// <remarks>
    ///     This host's chunk frees a local slot (any rung this host's session layer decided is one its encoder makes) while local
    ///     encoding is on; a node's chunk frees its device only for a producer that passes every hard filter for the rung now —
    ///     an open rung, a ready, fresh, non-cooling node with a usable encoder of the rung's family (and mapper, overlay,
    ///     deinterlacer) on that very device.
    /// </remarks>
    public bool CanFree(RenditionDescriptor rendition, ChunkPlacement victim)
    {
        ArgumentNullException.ThrowIfNull(rendition);
        ArgumentNullException.ThrowIfNull(victim);
        if (rendition.Transcode is not { } rung) return false;
        if (!victim.Remote) return _settings().LocalEncodingEnabled;
        if (!rendition.IsOpen) return false;                       // only this host writes a pinned rung
        lock (_gate)
        {
            foreach (var producer in RemoteProducersLocked(rung, Now, ignoreCooldown: false))
                if (string.Equals(producer.DeviceKey, victim.DeviceKey, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <inheritdoc/>
    /// <remarks>
    ///     A compatible node that accepts chunks and self-tests an encoder of the rung's codec family (as <see cref="MayMix"/> counts
    ///     it). Also one that self-tests before it lists any encoder — a restarting node publishes its encoders only after its
    ///     environment probe, and the master reads its advertisement from the 10 s heartbeat, so without this it would see
    ///     <c>testing</c> with no encoders and answer every request <c>no_encoder</c> for a producer seconds away (a player would
    ///     then step down for nothing). Such a node counts for every rung for <see cref="ClusterChunkPlacementOptions.UnlistedTestingGrace"/>
    ///     after this advertisement was first seen; a node stuck there stops counting.
    /// </remarks>
    public bool ProducerPending(RenditionDescriptor rendition)
    {
        ArgumentNullException.ThrowIfNull(rendition);
        if (rendition.Transcode is not { } rung || !rendition.IsOpen) return false;
        var self = _host.Config.NodeId;
        foreach (var node in _nodes.Nodes)
        {
            var advert = node.Advertisement;
            if (!node.Compatible || node.NodeId == self || advert is not { AcceptsChunks: true, State: NodePlaybackStates.Testing }) continue;
            var encoders = advert.Encoders ?? [];
            if (encoders.Any(e => e != null && EmitsFamily(e.Encoder, rung))) return true;
            if (encoders.Count == 0 && UnlistedTesting(node.NodeId, advert)) return true;
        }
        return false;
    }

    /// <summary> Whether <paramref name="advert"/>, a <c>testing</c> one with no encoder yet, is still within its grace. </summary>
    private bool UnlistedTesting(string nodeId, NodePlaybackCapabilities advert)
    {
        var identity = AdvertIdentity(advert);
        var now = Now;
        lock (_gate)
        {
            if (!_testingUnlisted.TryGetValue(nodeId, out var seen) || seen.Advert != identity)
            {
                if (_testingUnlisted.Count >= 4096) _testingUnlisted.Clear();
                _testingUnlisted[nodeId] = seen = (identity, now);
            }
            return now - seen.Since <= _options.UnlistedTestingGrace;
        }
    }

    /// <summary>
    ///     A token that is cancelled when <paramref name="nodeId"/> is lost (<see cref="NodeLost"/>) or stops
    ///     answering one of its chunks (<see cref="RemoteChunkVerdict.NodeUnreachable"/>). The remote executor links it into each
    ///     chunk it runs there, and maps that cancellation to a node failure (its segments are produced elsewhere at once).
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    public CancellationToken NodeLossToken(string nodeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        lock (_gate)
        {
            if (!_nodeLoss.TryGetValue(nodeId, out var source))
            {
                if (_nodeLoss.Count >= 4096) _nodeLoss.Clear();
                _nodeLoss[nodeId] = source = new CancellationTokenSource();
            }
            return source.Token;
        }
    }

    /// <summary>
    ///     The node directory found <paramref name="nodeId"/> lost (unreachable, offline, or silent for several
    ///     heartbeats): it gets no chunk for <see cref="ClusterChunkPlacementOptions.NodeCooldown"/> and its running chunks are
    ///     given up (their segments are produced elsewhere at once).
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    public void NodeLost(string nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return;
        var advert = _nodes.Nodes.FirstOrDefault(n => n.NodeId == nodeId)?.Advertisement;
        bool running;
        lock (_gate)
        {
            CoolLocked(nodeId, advert, Now);
            running = _nodeLoss.ContainsKey(nodeId);
        }
        if (running) _logger?.LogInformation("Cluster playback: node {NodeId} is lost; its running chunks are produced elsewhere", nodeId);
        CancelNodeChunks(nodeId);
    }

    /// <summary>
    ///     The node directory found <paramref name="nodeId"/> back after it was lost (heard from again,
    ///     no longer unreachable or offline): its cool-down ends now — it was cooling because it was gone, and it is not any more.
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    public void NodeRecovered(string nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return;
        bool cleared;
        lock (_gate) cleared = _cooldown.Remove(nodeId);
        if (cleared) _logger?.LogInformation("Cluster playback: node {NodeId} is back; it takes chunks again", nodeId);
    }

    private void CancelNodeChunks(string nodeId)
    {
        CancellationTokenSource? source;
        lock (_gate)
        {
            if (!_nodeLoss.Remove(nodeId, out source)) return;
        }
        try { source.Cancel(); }
        catch (AggregateException ex) { _logger?.LogDebug(ex, "Cluster playback: cancelling a lost node's chunks failed"); }
        finally { source.Dispose(); }
    }

    /// <summary>
    ///     Segments <paramref name="start"/>…<paramref name="end"/> − 1 of rendition <paramref name="renditionKey"/>
    ///     are produced on this host only for <see cref="ClusterChunkPlacementOptions.LocalOnlyLifetime"/> (their burn-in
    ///     subtitle file is too large to send to a node). With local encoding off nothing can produce them: they fail as usual.
    /// </summary>
    /// <param name="renditionKey"> The rendition's key. </param>
    /// <param name="start"> First segment. </param>
    /// <param name="end"> One past the last segment. </param>
    public void LocalOnly(string renditionKey, int start, int end)
    {
        ArgumentException.ThrowIfNullOrEmpty(renditionKey);
        lock (_gate)
        {
            var until = Now + _options.LocalOnlyLifetime;
            if (_localOnly.Count + (end - start) > 4096) _localOnly.Clear();
            for (var n = start; n < end; n++) _localOnly[renditionKey + "#" + n.ToString(CultureInfo.InvariantCulture)] = until;
        }
    }

    private bool LocalOnlyLocked(string renditionKey, int start, int end, DateTime now)
    {
        if (_localOnly.Count == 0) return false;
        for (var n = start; n < end; n++)
        {
            var key = renditionKey + "#" + n.ToString(CultureInfo.InvariantCulture);
            if (!_localOnly.TryGetValue(key, out var until)) continue;
            if (until > now) return true;
            _localOnly.Remove(key);
        }
        return false;
    }

    /// <summary> Keeps <paramref name="key"/> of a node out until its advertisement changes, or until <paramref name="until"/>. </summary>
    private void Exclude(string nodeId, NodePlaybackCapabilities? advert, string key, DateTime? until = null)
    {
        var identity = advert == null ? "" : AdvertIdentity(advert);
        if (!_excluded.TryGetValue(nodeId, out var entry) || entry.Advert != identity)
            _excluded[nodeId] = entry = (identity, new Dictionary<string, DateTime?>(StringComparer.Ordinal));
        if (entry.Keys.TryGetValue(key, out var held) && held == null) return;     // a lasting lesson is never shortened by a passing one
        entry.Keys[key] = until;
    }

    /// <summary> Whether <paramref name="nodeId"/> is cooling down now (tests, diagnostics). </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    internal bool CoolingDown(string nodeId)
    {
        var node = _nodes.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        lock (_gate)
        {
            if (node != null) return CoolingLocked(node, Now);
            return _cooldown.TryGetValue(nodeId, out var entry) && entry.Until > Now;
        }
    }

    /// <summary>
    ///     Whether <paramref name="node"/> cools down now. A cool-down ends early when the node advertises anew
    ///     (<see cref="AdvertIdentity"/>: a restart always re-tests, so its test time and state change) — a restarted node does not
    ///     wait out the cool-down of its previous life. A newer heartbeat alone does not end it: a node that answers heartbeats
    ///     but stalls its chunks would get a chunk, and cost a stall, every few seconds.
    /// </summary>
    private bool CoolingLocked(ClusterPlaybackNode node, DateTime now)
    {
        if (!_cooldown.TryGetValue(node.NodeId, out var entry)) return false;
        if (entry.Until > now && (entry.Advert == null || entry.Advert == AdvertIdentity(node.Advertisement))) return true;
        _cooldown.Remove(node.NodeId);
        return false;
    }

    /// <summary>
    ///     Starts (or extends) <paramref name="nodeId"/>'s cool-down — <see cref="ClusterChunkPlacementOptions.NodeCooldown"/> unless
    ///     <paramref name="length"/> says otherwise, never shortening a longer one under way — remembering the advertisement it had.
    /// </summary>
    private void CoolLocked(string nodeId, NodePlaybackCapabilities? advert, DateTime now, TimeSpan? length = null)
    {
        var until = now + (length ?? _options.NodeCooldown);
        var identity = advert == null ? null : AdvertIdentity(advert);
        // A longer cool-down of the same advertisement stands (one of an older advertisement has ended: CoolingLocked).
        if (length != null && _cooldown.TryGetValue(nodeId, out var held) && held.Until > until && (held.Advert == null || held.Advert == identity)) until = held.Until;
        _cooldown[nodeId] = (until, identity);
    }

    /******************************************************************
     *  Admin views
     ******************************************************************/

    /// <summary> How a node stands for placement now: <c>ready</c>, or why it gets no chunk. </summary>
    private string NodeStateLocked(ClusterPlaybackNode node, DateTime now)
    {
        if (!node.Compatible) return "incompatible";
        if (node.Advertisement is not { AcceptsChunks: true } advert) return "off";
        if (advert.State != "ready") return advert.State;
        if (node.Status is NodeStatus.Unreachable or NodeStatus.Offline || node.Suspect || now - node.LastHeartbeat > Freshness) return "stale";
        if (CoolingLocked(node, now)) return "cooling";
        if (WhollyExcludedLocked(node, now)) return "excluded";
        return "ready";
    }

    /// <summary>
    ///     The devices of a node's usable advertised encoders (the ones placement may book), in advertised order. Also the
    ///     devices a node lists on its own dashboard (<see cref="Node.NodePlaybackRuntime.OwnSlotUsage"/>).
    /// </summary>
    internal static List<string> EncoderDevices(NodePlaybackCapabilities advert)
        => (advert.Encoders ?? []).Where(e => e is { Usable: true }).Select(e => string.IsNullOrEmpty(e.DeviceId) ? ClusterPlaybackProtocol.ClusterDeviceOf(e.Encoder) ?? "cpu" : e.DeviceId)
                                  .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    ///     The cluster's playback placement as the administration API shows it (<c>GET /api/media-server/sessions</c> →
    ///     <c>cluster</c>): this host's local encoding, every node that advertises playback chunks with its state, slots per
    ///     device (the slot ledger's playback rows against the node's caps), source route and measured overhead, and the ledger's
    ///     playback rows in all. In-memory only.
    /// </summary>
    public ClusterPlaybackView Describe()
    {
        var settings = _settings();
        var ledger = _ledger();
        var self = _host.Config.NodeId;
        var localLimit = Math.Max(1, settings.LocalLimit ?? 1);
        var transcodeSlots = TranscodeSlots(localLimit);
        lock (_gate)
        {
            var now = Now;
            var nodes = new List<ClusterPlaybackNodeView>();
            foreach (var node in _nodes.Nodes)
            {
                if (node.NodeId == self) continue;
                var advert = node.Advertisement;
                var devices = EncoderDevices(advert).Select(device => new ClusterPlaybackDeviceView(
                    device,
                    ledger?.UsedDeviceSlots(node.NodeId, device, SlotClass.Playback) ?? 0,
                    ledger?.PlaybackDeviceCapacity(node.NodeId, device) ?? ClusterCapacityAdvertised(advert, device))).ToList();
                nodes.Add(new ClusterPlaybackNodeView
                {
                    NodeId          = node.NodeId,
                    Name            = string.IsNullOrEmpty(node.Name) ? node.NodeId : node.Name,
                    State           = NodeStateLocked(node, now),
                    Compatible      = node.Compatible,
                    SourceRoute     = _host.OffersSharedStorageTo(node.NodeId) && !ExcludedLocked(node, "shared", now) ? "shared" : "token",
                    OverheadSeconds = _overhead.TryGetValue(node.NodeId, out var overhead) ? Math.Round(overhead, 3) : null,
                    Encoders        = (advert.Encoders ?? []).Where(e => e is { Usable: true }).Select(e => e.Encoder).Distinct(StringComparer.Ordinal).ToList(),
                    Running         = devices.Sum(d => d.Running),
                    Capacity        = devices.Sum(d => d.Capacity),
                    Devices         = devices,
                    LastHeartbeat   = node.LastHeartbeat,
                });
            }
            var rows = ledger?.EnumerateAll().Count(r => r.Class == SlotClass.Playback) ?? 0;
            return new ClusterPlaybackView
            {
                LocalEncodingEnabled = settings.LocalEncodingEnabled,
                LocalRunning         = _localRunning,
                LocalCapacity        = settings.LocalEncodingEnabled ? localLimit : 0,
                PlacedLocal          = _placedLocal,
                PlacedRemote         = _placedRemote,
                TranscodeSlots       = transcodeSlots,
                PlaybackRows         = rows,
                Nodes                = nodes,
            };
        }
    }

    /// <summary>
    ///     The playback-chunk slots of this master and its nodes for the transcoder's cluster dashboard
    ///     (<c>ClusterPlaybackAdvertisement.SlotUsage</c>): null while the media server is off. This host is listed while its local
    ///     playback encoding is on; every node that advertises playback chunks is listed with its state.
    /// </summary>
    public IReadOnlyList<NodePlaybackSlotUsage>? SlotUsage()
    {
        var settings = _settings();
        if (!settings.Running) return null;
        var view = Describe();
        var ledger = _ledger();
        var self = _host.Config.NodeId;
        var usage = new List<NodePlaybackSlotUsage>();
        if (view.LocalEncodingEnabled && !string.IsNullOrEmpty(self))
        {
            var booked = ledger?.Snapshot(self, SlotClass.Playback) ?? [];
            usage.Add(new NodePlaybackSlotUsage
            {
                NodeId   = self,
                Used     = view.LocalRunning,
                Capacity = view.LocalCapacity,
                State    = "ready",
                // A device's own Streams (the Hardware Devices dialog) bounds it below this server's playback encode limit.
                Devices  = booked.GroupBy(r => r.DeviceId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                                 .Select(g => new DevicePlaybackSlotUsage
                                 {
                                     DeviceId = g.Key, Used = g.Count(),
                                     Capacity = Math.Min(view.LocalCapacity, ledger?.PlaybackDeviceCapacity(self, g.Key) ?? view.LocalCapacity),
                                 }).ToList(),
            });
        }
        foreach (var node in view.Nodes)
        {
            usage.Add(new NodePlaybackSlotUsage
            {
                NodeId   = node.NodeId,
                Used     = node.Running,
                Capacity = node.Capacity,
                State    = node.State,
                Detail   = SourceDetail(node.NodeId),
                Devices  = node.Devices.Select(d => new DevicePlaybackSlotUsage
                {
                    DeviceId = d.Device, Used = d.Running, Capacity = d.Capacity, Encoder = EncoderLabel(_nodes.Nodes.FirstOrDefault(n => n.NodeId == node.NodeId)?.Advertisement, d.Device),
                }).ToList(),
            });
        }
        return usage;
    }

    /// <summary>
    ///     How the cluster dashboard names the playback encoder of <paramref name="device"/> on a node — the
    ///     family of each encoder it offers there (<c>VideoToolbox</c>, <c>NVENC (self-test passed)</c> for a GPU vendor's,
    ///     <c>libx264</c>), and on the cpu device the GPU vendor encoders the node does not offer with their self-test's reason
    ///     (<c>libx264 — NVENC failed its self-test: …</c>). Null when the node advertised no encoder there.
    /// </summary>
    /// <param name="advert"> The node's advertisement. </param>
    /// <param name="device"> The device id. </param>
    internal static string? EncoderLabel(NodePlaybackCapabilities? advert, string device)
    {
        var encoders = (advert?.Encoders ?? []).Where(e => e != null).ToList();
        string DeviceOf(NodePlaybackEncoder e) => string.IsNullOrEmpty(e.DeviceId) ? ClusterPlaybackProtocol.ClusterDeviceOf(e.Encoder) ?? "cpu" : e.DeviceId;
        var offered = encoders.Where(e => e.Usable && DeviceOf(e) == device)
                              .Select(e => PlaybackEncoders.FamilyName(e.Encoder) + (PlaybackEncoders.RequiresSelfTest(e.Encoder) ? " (self-test passed)" : ""))
                              .Distinct(StringComparer.Ordinal).ToList();
        if (offered.Count == 0) return null;
        var label = string.Join(", ", offered);
        if (device != "cpu") return label;
        var failed = encoders.Where(e => !e.Usable && PlaybackEncoders.RequiresSelfTest(e.Encoder) && !string.IsNullOrEmpty(e.Error))
                             .Select(e => PlaybackEncoders.FamilyName(e.Encoder) + " failed its self-test: " + e.Error)
                             .Distinct(StringComparer.Ordinal).ToList();
        return failed.Count == 0 ? label : label + " — " + string.Join("; ", failed);
    }

    /// <summary>
    ///     Why a node is kept off the token route, when its media-source reads were refused for their address:
    ///     <c>media source refused: connected from X, registered as Y</c>; null otherwise.
    /// </summary>
    private string? SourceDetail(string nodeId)
    {
        if (SourceMismatches is not { } mismatches) return null;
        var node = _nodes.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        if (node == null) return null;
        lock (_gate)
        {
            if (!ExcludedLocked(node, "token", Now)) return null;
        }
        return mismatches(nodeId)?.Describe();
    }

    /******************************************************************
     *  Session layer and admission
     ******************************************************************/

    /// <inheritdoc/>
    /// <remarks>
    ///     Decided by what the cluster is <b>configured</b> to offer, not by its state of the moment — any compatible
    ///     node that accepts playback chunks and is ready with a producer for the rung, or still self-testing an encoder of its codec
    ///     family; heartbeat age, an unreachable status, cool-downs and learned exclusions do not count. So a session opened
    ///     during a restart, a self-test or a node's brief outage still gets the open rung, and concurrent viewers of the same
    ///     content and quality share one key (and one cache) whatever the cluster's state when each opened. Admission
    ///     (<see cref="DevicesFor"/>) is stricter on purpose: it counts only producers placement could use now (cool-downs
    ///     included), so it never books throughput a cooling node does not have.
    /// </remarks>
    public bool MayMix(VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        if (!_settings().LocalEncodingEnabled) return true;
        var self = _host.Config.NodeId;
        foreach (var node in _nodes.Nodes)
        {
            var advert = node.Advertisement;
            if (!node.Compatible || node.NodeId == self || advert is not { AcceptsChunks: true }) continue;
            if (advert.State == NodePlaybackStates.Testing)
            {
                if ((advert.Encoders ?? []).Any(e => e != null && EmitsFamily(e.Encoder, rung))) return true;
                continue;
            }
            if (advert.State != NodePlaybackStates.Ready) continue;
            if (rung.BurnIn is { } burnIn && !ClusterPlaybackProtocol.BurnsIn(advert, burnIn)) continue;   // its format too
            if (rung.Deinterlace && !advert.Filters.Contains("bwdif")) continue;
            foreach (var encoder in advert.Encoders ?? [])
            {
                if (encoder == null || !encoder.Usable || string.IsNullOrEmpty(encoder.SignatureId) || !EmitsFamily(encoder.Encoder, rung)) continue;
                if (rung.Hdr && !encoder.Hdr10) continue;                    // an HDR rung needs an HDR-tested HEVC encoder
                if (rung.ToneMapper != ToneMapper.None && !MapsTones(advert, rung, encoder.Encoder)) continue;
                var device = string.IsNullOrEmpty(encoder.DeviceId) ? ClusterPlaybackProtocol.ClusterDeviceOf(encoder.Encoder) ?? "cpu" : encoder.DeviceId;
                if (ClusterCapacityAdvertised(advert, device) > 0) return true;
            }
        }
        return false;
    }

    /// <inheritdoc/>
    /// <remarks>
    ///     From the cluster's configuration, as <see cref="MayMix"/> — this host when it encodes, else a compatible node (not this
    ///     one) that accepts chunks, is <c>ready</c> or <c>testing</c> and advertises burning the rung's format
    ///     (<see cref="ClusterPlaybackProtocol.BurnsIn"/>); cool-downs, a suspect flag, heartbeat age and learned exclusions do not
    ///     count. Admission's devices (<see cref="DevicesFor"/>) count cool-downs: read from them, the only burn-capable node cooling
    ///     down for 30 s after a failed chunk would make an explicit VobSub request a permanent <c>422 subtitle_burnin_unavailable</c>
    ///     and drop a default track for the whole session.
    ///     <para>A node the cluster reports <c>Unreachable</c> or <c>Offline</c> does not count. <see cref="MayMix"/>
    ///     ignores reachability on purpose (it names the rung's cache key, which must not change with a node's brief outage); this
    ///     answer decides between a retryable <c>503</c> and a <c>422</c>, and an unreachable only burner would keep a session's
    ///     subtitle answering <c>503</c> until the cluster dropped the node (up to 5 minutes).</para>
    /// </remarks>
    public bool MayBurnIn(VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        if (rung.BurnIn is not { } burnIn || _settings().LocalEncodingEnabled) return true;
        var self = _host.Config.NodeId;
        foreach (var node in _nodes.Nodes)
        {
            var advert = node.Advertisement;
            if (!node.Compatible || node.NodeId == self || advert is not { AcceptsChunks: true }) continue;
            if (node.Status is NodeStatus.Unreachable or NodeStatus.Offline) continue;
            if (advert.State is not (NodePlaybackStates.Ready or NodePlaybackStates.Testing)) continue;
            if (ClusterPlaybackProtocol.BurnsIn(advert, burnIn)) return true;
        }
        return false;
    }

    /// <inheritdoc/>
    public IReadOnlyList<AdmissionDevice> DevicesFor(VideoTranscodeSpec rung, string sourceClass)
    {
        ArgumentNullException.ThrowIfNull(rung);
        var devices = new List<AdmissionDevice>();
        var settings = _settings();
        if (settings.LocalEncodingEnabled)
        {
            var local = LocalProducer(rung);
            devices.Add(new AdmissionDevice(local.DeviceKey, SpeedOf(local, sourceClass, rung)));
        }
        if (!MayMix(rung)) return devices;
        lock (_gate)
        {
            foreach (var producer in RemoteProducersLocked(rung, Now, ignoreCooldown: false))
            {
                if (devices.Any(d => d.Key == producer.DeviceKey)) continue;
                devices.Add(new AdmissionDevice(producer.DeviceKey, SpeedOf(producer, sourceClass, rung), Remote: true, SourceEgress: !producer.SharedPath,
                                                Producer: producer.Node!.Name));
            }
        }
        return devices;
    }

    /// <summary>
    ///     The nodes placement may use for <paramref name="rung"/> now, as players see them (session view <c>transcode.nodes</c>):
    ///     opaque labels (<see cref="ClusterPlaybackProtocol.NodeLabel"/>), never host names, so a player
    ///     profile learns how many machines help, not what the cluster's machines are called.
    /// </summary>
    /// <param name="rung"> The rung. </param>
    public IReadOnlyList<string> NodesFor(VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        lock (_gate)
            return RemoteProducersLocked(rung, Now, ignoreCooldown: false).Select(p => ClusterPlaybackProtocol.NodeLabel(p.Node!.NodeId))
                                                                          .Distinct(StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc/>
    public string? RemoteHevcEncoder()
    {
        if (_settings().LocalEncodingEnabled) return null;
        lock (_gate)
            return RemoteProducersLocked(PlainHevc, Now, ignoreCooldown: false).Count > 0 ? PlaybackEncoders.VideoToolboxHevc : null;
    }

    /// <summary>
    ///     An HEVC encoder for HDR rungs when this master has none of its own — only while local encoding is off
    ///     and a ready node advertises an HDR-tested HEVC encoder (as <see cref="RemoteHevcEncoder"/> for SDR HEVC).
    /// </summary>
    public string? RemoteHdrEncoder()
    {
        if (_settings().LocalEncodingEnabled) return null;
        lock (_gate)
            return RemoteProducersLocked(PlainHdrHevc, Now, ignoreCooldown: false).Count > 0 ? PlaybackEncoders.VideoToolboxHevc : null;
    }

    /// <summary> A plain 1080 PQ HEVC Main10 rung: what <see cref="RemoteHdrEncoder"/> asks producers for. </summary>
    private static readonly VideoTranscodeSpec PlainHdrHevc = new()
    {
        Encoder = PlaybackEncoders.VideoToolboxHevc, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0",
        Range = Playback.Playlists.VideoRange.Pq, ColorPrimaries = "bt2020", ColorTransfer = "smpte2084", ColorSpace = "bt2020nc",
    };

    /// <summary> A plain (no burn-in, tone map or deinterlace) 1080 HEVC rung: what <see cref="RemoteHevcEncoder"/> asks producers for. </summary>
    private static readonly VideoTranscodeSpec PlainHevc = new()
    {
        Encoder = PlaybackEncoders.VideoToolboxHevc, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0",
    };

    /// <summary> The host names of the nodes placement may use for <paramref name="rung"/> now (the admin view's <c>transcodeNodes</c>). </summary>
    /// <param name="rung"> The rung. </param>
    public IReadOnlyList<string> NodeNamesFor(VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        lock (_gate)
            return RemoteProducersLocked(rung, Now, ignoreCooldown: false).Select(p => string.IsNullOrEmpty(p.Node!.Name) ? p.Node.NodeId : p.Node.Name)
                                                                          .Distinct(StringComparer.Ordinal).ToList();
    }

    /******************************************************************
     *  Slots
     ******************************************************************/

    /// <summary> One placed chunk's slot: its ledger row (when booked) and this host's running count. </summary>
    private sealed class Slot(ClusterChunkPlacement owner, SlotLedger? ledger, string chunkId, bool local, string? unbookedDevice = null,
                              string? nodeId = null, string? device = null, string? fileName = null) : IDisposable
    {
        private int _disposed;
        private bool _idle;          // under owner._gate: a paced sequential run gave its local slot back
        private bool _rowReleased;   // … and its ledger row (a device without a session limit)

        /// <summary> See <see cref="IChunkPlacement.Idle"/>. </summary>
        public void Idle(bool idle)
        {
            if (!local) return;
            lock (owner._gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _idle == idle) return;
                _idle = idle;
                if (idle)
                {
                    owner._localRunning = Math.Max(0, owner._localRunning - 1);
                    if (ledger != null && nodeId != null && device != null && ledger.SessionLimit(nodeId, device) == null)
                    {
                        ledger.Release(chunkId, ReleaseReason.Completed);
                        _rowReleased = true;
                    }
                }
                else
                {
                    owner._localRunning++;
                    // Taken back even at the cap (one more chunk encodes for a moment); a row the ledger refuses now stays off it.
                    if (_rowReleased) _rowReleased = !ledger!.TryReserve(nodeId!, device!, chunkId, fileName, SlotClass.Playback);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            ledger?.Release(chunkId, ReleaseReason.Completed);
            if (unbookedDevice != null)
            {
                lock (owner._gate)
                {
                    var left = owner._unbooked.GetValueOrDefault(unbookedDevice) - 1;
                    if (left > 0) owner._unbooked[unbookedDevice] = left;
                    else owner._unbooked.Remove(unbookedDevice);
                }
            }
            if (!local) return;
            lock (owner._gate)
            {
                if (!_idle) owner._localRunning = Math.Max(0, owner._localRunning - 1);
            }
        }
    }
}

/******************************************************************
 *  Admin views
 ******************************************************************/

/// <summary>
///     The cluster's playback placement for the administration API (<c>GET /api/media-server/sessions</c> →
///     <c>cluster</c>; the "Now playing" node mix).
/// </summary>
public sealed record ClusterPlaybackView
{
    /// <summary> <c>PlaybackLocalEncodingEnabled</c>: this server encodes playback chunks too. </summary>
    public required bool LocalEncodingEnabled { get; init; }

    /// <summary> Playback transcode chunks running on this server now. </summary>
    public required int LocalRunning { get; init; }

    /// <summary> Playback transcode chunks this server may run at once (<c>PlaybackLocalMaxConcurrency</c>; 0 while local encoding is off). </summary>
    public required int LocalCapacity { get; init; }

    /// <summary> Chunks placed on this server since the media server started. </summary>
    public required long PlacedLocal { get; init; }

    /// <summary> Chunks placed on cluster nodes since the media server started. </summary>
    public required long PlacedRemote { get; init; }

    /// <summary> Transcode chunks the cluster may run at once now (this server's limit + every ready node's playback slots). </summary>
    public required int TranscodeSlots { get; init; }

    /// <summary> Playback rows in the cluster's slot ledger now (this server's booked chunks and every node's): 0 when nothing encodes. </summary>
    public required int PlaybackRows { get; init; }

    /// <summary> Live media-source tokens (nodes reading a source over HTTP); 0 when no chunk reads one. </summary>
    public int MediaSourceTokens { get; init; }

    /// <summary> Source bytes served to nodes through media-source tokens since the media server started. </summary>
    public long MediaSourceBytes { get; init; }

    /// <summary> Every node that advertises playback chunks, by node id. </summary>
    public required IReadOnlyList<ClusterPlaybackNodeView> Nodes { get; init; }
}

/// <summary> One node that advertises playback chunks, as placement sees it now. </summary>
public sealed record ClusterPlaybackNodeView
{
    /// <summary> The node's cluster id. </summary>
    public required string NodeId { get; init; }

    /// <summary> Its host name (what <c>transcode.nodes</c>, the producer mix and history name). </summary>
    public required string Name { get; init; }

    /// <summary>
    ///     <c>ready</c> (placeable), <c>testing</c>, <c>failed</c>, <c>incompatible</c> (another Snacks build), <c>stale</c> (no
    ///     recent heartbeat, unreachable or offline), <c>cooling</c> (a chunk just failed there: no new chunk for 30 s) or
    ///     <c>excluded</c> (its refusals left it no chunk: it cannot read the source, for 10 min, or runs another build or lost
    ///     every encoder signature, until it advertises anew).
    /// </summary>
    public required string State { get; init; }

    /// <summary> Whether it advertises this master's compatibility id. </summary>
    public required bool Compatible { get; init; }

    /// <summary> How it reads sources: <c>shared</c> (shared storage) or <c>token</c> (HTTP from this server). </summary>
    public required string SourceRoute { get; init; }

    /// <summary> Its measured per-chunk overhead (POST → first segment beyond its encode time, seconds); null until measured. </summary>
    public double? OverheadSeconds { get; init; }

    /// <summary> Its usable advertised playback encoders. </summary>
    public IReadOnlyList<string> Encoders { get; init; } = [];

    /// <summary> Playback chunks this master runs there now (its ledger rows). </summary>
    public required int Running { get; init; }

    /// <summary> Playback chunks it may run at once (its advertised caps of its encoder devices). </summary>
    public required int Capacity { get; init; }

    /// <summary> Per encoder device. </summary>
    public IReadOnlyList<ClusterPlaybackDeviceView> Devices { get; init; } = [];

    /// <summary> Source bytes it read through media-source tokens since the media server started. </summary>
    public long SourceBytes { get; init; }

    /// <summary> Its last heartbeat (UTC). </summary>
    public DateTime LastHeartbeat { get; init; }
}

/// <summary> Playback slots of one node device. </summary>
/// <param name="Device"> The device id (<c>apple</c>, <c>cpu</c> …). </param>
/// <param name="Running"> Chunks running there now. </param>
/// <param name="Capacity"> Chunks it may run at once. </param>
public sealed record ClusterPlaybackDeviceView(string Device, int Running, int Capacity);

