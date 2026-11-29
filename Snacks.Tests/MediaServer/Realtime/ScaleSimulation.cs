using System.Collections.Concurrent;
using System.Globalization;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Models;
using Snacks.Services.Slots;

namespace Snacks.Tests.MediaServer.Realtime;

/******************************************************************
 *  Scenario and results
 ******************************************************************/

/// <summary> One run of the 100-stream scale model: what the cluster is and what the viewers do. </summary>
internal sealed record ScaleScenario
{
    /// <summary> Apple Silicon nodes (one VideoToolbox engine each, 3 playback slots). </summary>
    public int Nodes { get; init; } = 20;

    /// <summary> Viewers that arrive (one every <see cref="ArrivalSpacing"/> s). </summary>
    public int Sessions { get; init; } = 100;

    /// <summary> Seconds between two arrivals. </summary>
    public double ArrivalSpacing { get; init; } = 0.5;

    /// <summary> Seconds each admitted viewer watches. </summary>
    public double WatchSeconds { get; init; } = 600;

    /// <summary> <c>TranscodeThroughputPercent</c> / 100. </summary>
    public double ThroughputShare { get; init; } = 0.9;

    /// <summary> A node's VideoToolbox throughput for plain 1080p (media s per wall s, shared by its chunks; one session alone ≈ 7×). </summary>
    public double EngineSpeed { get; init; } = 7;

    /// <summary> Real cost of a 4K HDR → 1080p VideoToolbox tone-mapped chunk relative to a plain 1080p one (measured: 5 sessions vs 6 ≈ 7 / 5.5). </summary>
    public double ToneMapCost { get; init; } = 7 / 5.5;

    /// <summary> Real cost of a 720p chunk relative to a 1080p one. </summary>
    public double Cost720 { get; init; } = 1 / 1.8;

    /// <summary> A remote chunk's overhead before its first segment (POST, source open, ffmpeg start, first fetch: measured 0.36–0.67 s). </summary>
    public double RemoteOverhead { get; init; } = 0.8;

    /// <summary> Node that dies (kill -9) at <see cref="FailAt"/>, or null. </summary>
    public int? FailNode { get; init; } = 7;

    /// <summary> When <see cref="FailNode"/> dies (simulated seconds). </summary>
    public double FailAt { get; init; } = 300;

    /// <summary> How long the master takes to see a dead node's chunk fail (connection refused × 3 retries ≈ 1.5 s). </summary>
    public double DetectSeconds { get; init; } = 1.5;

    /// <summary> Share of viewers that seek far once. </summary>
    public double SeekShare { get; init; } = 0.25;

    /// <summary> Share of viewers that switch down to 720p once. </summary>
    public double SwitchShare { get; init; } = 0.2;

    /// <summary> Simulation step (s). </summary>
    public double Step { get; init; } = 0.25;

    /// <summary> Share of 4K HDR → 1080p tone-mapped sessions (the rest is plain 1080p, or 720p-only devices). </summary>
    public double ToneMapShare { get; init; } = 0.25;

    /// <summary> Share of 720p-only devices. </summary>
    public double Only720Share { get; init; } = 0.15;

    /// <summary> Random seed (viewer behaviour). </summary>
    public int Seed { get; init; } = 20261031;
}

/// <summary> What one simulation run measured (simulated time). </summary>
internal sealed record ScaleResult
{
    public int Arrived { get; init; }
    public int Admitted { get; init; }
    public int Refused { get; init; }
    public int AdmittedAtTop { get; init; }
    public double ModeledCapacity { get; init; }
    public double ReservedShare { get; init; }
    public int Stalls { get; init; }
    public double StallSeconds { get; init; }
    public IReadOnlyList<double> StartupSeconds { get; init; } = [];
    public IReadOnlyList<double> SeekSeconds { get; init; } = [];
    public int Seeks { get; init; }
    public int Switches { get; init; }
    public long SegmentsServed { get; init; }
    public long ChunksPlaced { get; init; }
    public long ChunksRequeued { get; init; }
    public long JobsFailed { get; init; }
    public long ChunksOnDeadNodeLost { get; init; }
    public int MaxPlaybackRows { get; init; }
    public int RowsLeft { get; init; }
    public int ReservationsLeft { get; init; }
    public int ActiveChunksLeft { get; init; }
    public double ClientEgressMbps { get; init; }
    public double IngestMbps { get; init; }
    public double SourceEgressTokenMbps { get; init; }
    public double MeanNodeUtilization { get; init; }
    public double SimulatedSeconds { get; init; }
    public double WallSeconds { get; init; }
    public IReadOnlyList<string> StallEvents { get; init; } = [];

    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    public string Summary() => string.Create(CultureInfo.InvariantCulture,
        $"arrived {Arrived}, admitted {Admitted} ({AdmittedAtTop} at their top rung), refused {Refused}; reserved share {ReservedShare:0.00} of modeled {ModeledCapacity:0.00}; " +
        $"stalls {Stalls} ({StallSeconds:0.0} s); startup p50 {Percentile(StartupSeconds, 0.5):0.00} p95 {Percentile(StartupSeconds, 0.95):0.00} max {Percentile(StartupSeconds, 1):0.00} s; " +
        $"seeks {Seeks} p95 {Percentile(SeekSeconds, 0.95):0.00} max {Percentile(SeekSeconds, 1):0.00} s; switches {Switches}; segments {SegmentsServed}; chunks {ChunksPlaced}, requeued {ChunksRequeued}, " +
        $"failed {JobsFailed}; max playback rows {MaxPlaybackRows}; left: rows {RowsLeft}, reservations {ReservationsLeft}, chunks {ActiveChunksLeft}; " +
        $"NIC: client {ClientEgressMbps:0} Mb/s, ingest {IngestMbps:0} Mb/s, token-source {SourceEgressTokenMbps:0} Mb/s; node utilization {MeanNodeUtilization:P0}; " +
        $"{SimulatedSeconds:0} s simulated in {WallSeconds:0.0} s");
}

/******************************************************************
 *  Simulation
 ******************************************************************/

/// <summary>
///     The seeded (near-deterministic) 100-stream scale model: the real <see cref="PlaybackScheduler"/>
///     (its own clock, ticked by the simulation), the real <see cref="ClusterChunkPlacement"/> and <see cref="SlotLedger"/>, the real
///     <see cref="PlaybackAdmissionController"/> over the decider's real ladders — and modeled nodes (a processor-shared
///     VideoToolbox engine each, at measured speeds) and viewers (hls.js-like: start, buffer ahead 90 s, report progress,
///     seek far, switch down). What it models and what it does not is stated in the report.
/// </summary>
internal sealed class ScaleSimulation
{
    private static readonly DateTime Epoch = new(2026, 10, 31, 22, 0, 0, DateTimeKind.Utc);

    private readonly ScaleScenario _scenario;
    private readonly string _work;
    private readonly FakeNodeSource _nodes = new();
    private readonly FakeClusterPlaybackHost _host;
    private readonly SlotLedger _ledger;
    private readonly ClusterChunkPlacement _placement;
    private readonly PlaybackEncoderRegistry _registry;
    private readonly PlaybackScheduler _scheduler;
    private readonly PlaybackAdmissionController _admission;
    private readonly SimExecutor _executor;
    private readonly Random _random;
    private readonly HashSet<string> _dead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _busySeconds = new(StringComparer.Ordinal);
    private double _now;

    private ScaleSimulation(ScaleScenario scenario, string work)
    {
        _scenario = scenario;
        _work     = work;
        _random   = new Random(scenario.Seed);
        _host     = new FakeClusterPlaybackHost(work);
        _host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "sim-master", NodeName = "sim-master", SharedSecret = "synthetic-secret" });
        _host.Devices.Clear();
        _ledger = new SlotLedger((_, _) => 0, (node, device) => _nodes.Nodes.FirstOrDefault(n => n.NodeId == node)?.Advertisement.Devices
                                     .FirstOrDefault(d => d.DeviceId == device)?.MaxConcurrency ?? 0, (_, _) => null, _ => { });
        _registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(work, "meta"),
                                                _ => Task.FromResult(NodePlaybackFakes.VideoToolbox));
        _registry.UseEnvironment(NodePlaybackFakes.VideoToolbox);
        _placement = new ClusterChunkPlacement(_host, _nodes, _registry, () => _ledger, () => new ClusterPlacementSettings(false),
                                               new ClusterChunkPlacementOptions { Clock = () => Epoch + TimeSpan.FromSeconds(_now) });
        var options = new PlaybackEngineOptions
        {
            Clock = () => _now, SegmentWaitTimeout = TimeSpan.FromHours(1), SingleDemuxDirectStream = false, RetryDelay = TimeSpan.FromMilliseconds(250),
        };
        var cache = new TranscodeCache(Path.Combine(work, "cache"), () => 64L << 30);
        cache.Initialize();
        _executor = new SimExecutor();
        _scheduler = new PlaybackScheduler(options, _executor, cache, () => new SchedulerLimits(2, 8), null)
        {
            Placement  = _placement,
            ChunkSpeed = _registry.RecordChunk,
        };
        _admission = new PlaybackAdmissionController(() => new AdmissionBudget(scenario.ThroughputShare, 0, 1L << 40, 160), _placement.DevicesFor);
        for (var i = 0; i < scenario.Nodes; i++) AddNode(NodeId(i));
    }

    private static string NodeId(int i) => "node-" + i.ToString("00", CultureInfo.InvariantCulture);

    private void AddNode(string id)
    {
        var seeds = new Dictionary<string, double>
        {
            ["1080-h264"] = _scenario.EngineSpeed, ["720-h264"] = _scenario.EngineSpeed / _scenario.Cost720, ["480-h264"] = _scenario.EngineSpeed / _scenario.Cost720 * 2,
        };
        var advert = new NodePlaybackCapabilities
        {
            ProtocolVersion = ClusterPlaybackProtocol.Version, CompatibilityId = ClusterPlaybackProtocol.CompatibilityId, AcceptsChunks = true, State = "ready",
            Overlay = true, Filters = ["overlay", "scale_vt", "hwdownload", "bwdif", "zscale", "tonemap"], TestedAt = Epoch,
            Encoders =
            [
                new NodePlaybackEncoder
                {
                    SignatureId = "sig-vt-h264", Encoder = PlaybackEncoders.VideoToolboxH264, Codec = "h264", DeviceId = "apple", Usable = true,
                    ForcedIdrReliable = true, InitStable = true, TestedAt = Epoch, Speeds = seeds,
                },
            ],
            ToneMappers = [new NodePlaybackToneMapper { Mapper = "videotoolbox", SoftwareFrames = true, HardwareEncoders = [PlaybackEncoders.VideoToolboxH264] }],
            Devices = [new NodePlaybackDevice { DeviceId = "apple", MaxConcurrency = 3 }],
            MaxConcurrentChunks = 3,
        };
        _nodes.Set(new ClusterPlaybackNode(id, id + "-host", advert, true, Epoch, "10.0.0." + (10 + int.Parse(id[^2..], CultureInfo.InvariantCulture)), 6767));
    }

    /// <summary> Runs <paramref name="scenario"/> in <paramref name="work"/> (a fresh folder). </summary>
    public static async Task<ScaleResult> RunAsync(ScaleScenario scenario, string work, Action<string>? log = null)
    {
        var sim = new ScaleSimulation(scenario, work);
        return await sim.RunAsync(log);
    }

    /******************************************************************
     *  Viewers
     ******************************************************************/

    private enum Kind { Plain1080, ToneMapped, Only720 }

    private sealed class Viewer
    {
        public required int Index { get; init; }
        public required Kind Kind { get; init; }
        public required double ArriveAt { get; init; }
        public double? SeekAt { get; init; }
        public double? SwitchAt { get; init; }
        public PlaybackStreamSet? Set { get; set; }
        public RenditionHandle? Current { get; set; }
        public RenditionHandle? Lower { get; set; }
        public IDisposable? Reservation { get; set; }
        public PlaybackDecision? Decision { get; set; }
        public PlaybackSource? Source { get; set; }
        public double Playhead { get; set; }
        public double BufferEnd { get; set; }
        public int Next { get; set; }
        public Task<PlaybackFileResult>? Pending { get; set; }
        public int PendingIndex { get; set; }
        public RenditionHandle? PendingHandle { get; set; }
        public CancellationTokenSource? PendingCancel { get; set; }
        public bool Started { get; set; }
        public double StartRequestedAt { get; set; }
        public bool Seeking { get; set; }
        public double SeekRequestedAt { get; set; }
        public double Watched { get; set; }
        public double LastReport { get; set; } = double.MinValue;
        public bool Done { get; set; }
        public bool Seeked { get; set; }
        public bool Switched { get; set; }
        public bool Stalling { get; set; }
        public Task? Closing { get; set; }
    }

    private static DeviceProfile Profile() => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
        Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
        Hdr = [], MaxWidth = 1920, MaxHeight = 1080, MaxAudioChannels = 2, AudioTrackSwitching = true,
    }, out _)!;

    private static DeviceProfile Profile720() => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
        Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
        Hdr = [], MaxWidth = 1280, MaxHeight = 720, MaxAudioChannels = 2, AudioTrackSwitching = true,
    }, out _)!;

    private static readonly PlaybackCapabilities MasterCaps = new()
    {
        H264Encoder = PlaybackEncoders.VideoToolboxH264, Overlay = true,
        ToneMappers = [new ToneMapperSupport(ToneMapper.VideoToolbox, true, [PlaybackEncoders.VideoToolboxH264])],
    };

    private static PlaybackSource SourceOf(Kind kind, int index) => kind == Kind.ToneMapped
        ? new PlaybackSource
        {
            FileId = 5000 + index, Container = "matroska", DurationSeconds = 7200, Bitrate = 40_000_000, VideoCodec = "hevc", VideoProfile = "Main 10",
            Width = 3840, Height = 2160, BitDepth = 10, PixelFormat = "yuv420p10le", FrameRate = 24000.0 / 1001, ColorPrimaries = "bt2020",
            ColorTransfer = "smpte2084", ColorSpace = "bt2020nc", Hdr = HdrFormat.Hdr10,
            Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Profile = "LC", Channels = 2, Default = true, Language = "eng" }],
        }
        : new PlaybackSource
        {
            FileId = 5000 + index, Container = "matroska", DurationSeconds = 7200, Bitrate = 20_000_000, VideoCodec = "mpeg2video", Width = 1920, Height = 1080,
            BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24,
            Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Channels = 2, Default = true, Profile = "LC" }],
        };

    private List<Viewer> Viewers()
    {
        var viewers = new List<Viewer>();
        for (var i = 0; i < _scenario.Sessions; i++)
        {
            var roll = _random.NextDouble();
            var kind = roll < _scenario.ToneMapShare ? Kind.ToneMapped : roll < _scenario.ToneMapShare + _scenario.Only720Share ? Kind.Only720 : Kind.Plain1080;
            var arrive = i * _scenario.ArrivalSpacing;
            double? seek = _random.NextDouble() < _scenario.SeekShare ? arrive + 60 + _random.NextDouble() * (_scenario.WatchSeconds - 120) : null;
            double? change = kind != Kind.Only720 && _random.NextDouble() < _scenario.SwitchShare ? arrive + 60 + _random.NextDouble() * (_scenario.WatchSeconds - 120) : null;
            viewers.Add(new Viewer { Index = i, Kind = kind, ArriveAt = arrive, SeekAt = seek, SwitchAt = change });
        }
        return viewers;
    }

    private static readonly SegmentPlan TwoHours = PlacementCluster.Plan(1800, 4);

    /******************************************************************
     *  Loop
     ******************************************************************/

    private async Task<ScaleResult> RunAsync(Action<string>? log)
    {
        var wall = System.Diagnostics.Stopwatch.StartNew();
        var viewers = Viewers();
        var startup = new List<double>();
        var seeks = new List<double>();
        int stalls = 0, admitted = 0, refused = 0, atTop = 0, maxRows = 0, switches = 0;
        double stallSeconds = 0;
        long served = 0;
        var end = viewers.Max(v => v.ArriveAt) + _scenario.WatchSeconds + 30;
        var dt = _scenario.Step;
        double egress = 0, ingest = 0, sourceEgress = 0;
        var nextHeartbeat = 0.0;
        while (_now < end)
        {
            _now += dt;

            // Node heartbeats every 10 s (the master's directory refresh); a dead node stops them and is forgotten after a minute.
            if (_now >= nextHeartbeat)
            {
                nextHeartbeat = _now + 10;
                foreach (var node in _nodes.Nodes)
                {
                    if (_dead.Contains(node.NodeId))
                    {
                        if ((Epoch + TimeSpan.FromSeconds(_now) - node.LastHeartbeat).TotalSeconds > 60) _nodes.Remove(node.NodeId);
                        continue;
                    }
                    _nodes.Set(node with { LastHeartbeat = Epoch + TimeSpan.FromSeconds(_now) });
                }
            }
            if (_scenario.FailNode is { } fail && _now >= _scenario.FailAt && _dead.Add(NodeId(fail))) log?.Invoke($"t={_now:0} s: {NodeId(fail)} dies");

            await AdvanceNodesAsync(dt);
            await QuiesceAsync(viewers);

            // Viewers.
            foreach (var viewer in viewers)
            {
                if (viewer.Done || _now < viewer.ArriveAt) continue;
                if (viewer.Set == null)
                {
                    if (!Arrive(viewer)) { refused++; viewer.Done = true; continue; }
                    admitted++;
                    if (viewer.Decision!.Variants[0].Height >= (viewer.Kind == Kind.Only720 ? 720 : 1080)) atTop++;
                }
                served += StepViewer(viewer, dt, startup, seeks, ref stalls, ref stallSeconds, ref switches);
                if (viewer.Watched >= _scenario.WatchSeconds && !viewer.Done)
                {
                    viewer.Done = true;
                    viewer.PendingCancel?.Cancel();
                    viewer.Reservation?.Dispose();
                    viewer.Closing = _scheduler.CloseAsync(viewer.Set!);
                }
            }

            // What the master's NIC carries now (modeled from the rungs being watched; the nodes' segments come back once each).
            double clientBits = 0, sourceBits = 0;
            foreach (var viewer in viewers)
            {
                if (viewer.Set == null || viewer.Done || viewer.Current?.Descriptor.Transcode is not { } rung) continue;
                clientBits += rung.Bitrate + 160_000;
                sourceBits += viewer.Source!.Bitrate ?? 0;
            }
            egress = Math.Max(egress, clientBits / 1e6);
            ingest = Math.Max(ingest, (clientBits - viewers.Count(v => v.Set != null && !v.Done) * 160_000.0) / 1e6);
            sourceEgress = Math.Max(sourceEgress, sourceBits / 1e6);

            _scheduler.Tick();
            await QuiesceAsync(viewers);
            maxRows = Math.Max(maxRows, _ledger.EnumerateAll().Count(r => r.Class == SlotClass.Playback));
        }
        // Whoever is still watching (a viewer who stalled watched less) leaves now.
        foreach (var viewer in viewers.Where(v => v.Set != null && !v.Done))
        {
            viewer.Done = true;
            viewer.PendingCancel?.Cancel();
            viewer.Reservation?.Dispose();
            viewer.Closing = _scheduler.CloseAsync(viewer.Set!);
        }
        // Everyone left: the closes finish as the nodes stop their chunks.
        for (var i = 0; i < 400 && viewers.Any(v => v.Closing is { IsCompleted: false }); i++)
        {
            _now += dt;
            await AdvanceNodesAsync(dt);
            await QuiesceAsync();
            _scheduler.Tick();
        }
        foreach (var viewer in viewers) if (viewer.Closing != null) await viewer.Closing;
        await QuiesceAsync();
        var counters = _scheduler.Metrics().Counters;
        var placed = _placement.Placed;
        return new ScaleResult
        {
            Arrived = viewers.Count, Admitted = admitted, Refused = refused, AdmittedAtTop = atTop,
            ModeledCapacity = _scenario.Nodes * _scenario.ThroughputShare,
            ReservedShare = _maxReserved,
            Stalls = stalls, StallSeconds = stallSeconds, StartupSeconds = startup, SeekSeconds = seeks, Seeks = seeks.Count, Switches = switches,
            SegmentsServed = served, ChunksPlaced = placed.Local + placed.Remote, ChunksRequeued = counters.ChunksRequeued, JobsFailed = counters.JobsFailed,
            ChunksOnDeadNodeLost = _executor.Lost, MaxPlaybackRows = maxRows,
            RowsLeft = _ledger.EnumerateAll().Count(r => r.Class == SlotClass.Playback), ReservationsLeft = _admission.Snapshot().Sessions,
            ActiveChunksLeft = _executor.Active.Count + _executor.Started.Count,
            ClientEgressMbps = egress, IngestMbps = ingest, SourceEgressTokenMbps = sourceEgress,
            MeanNodeUtilization = _busySeconds.Count == 0 ? 0 : _busySeconds.Values.Average() / _now,
            SimulatedSeconds = _now, WallSeconds = wall.Elapsed.TotalSeconds, StallEvents = _stallEvents,
        };
    }

    private double _maxReserved;
    private readonly List<string> _stallEvents = [];

    /// <summary> Admits a viewer (the real admission over the decider's ladder) and opens its stream set; false when refused. </summary>
    private bool Arrive(Viewer viewer)
    {
        var source = SourceOf(viewer.Kind, viewer.Index);
        var decision = PlaybackDecider.Decide(source, viewer.Kind == Kind.Only720 ? Profile720() : Profile(), new PlaybackOptions(), MasterCaps);
        if (decision.Method != PlaybackMethod.Transcode) throw new InvalidOperationException("the scenario's sources always transcode (got " + decision.Method + ")");
        var result = _admission.Admit(decision, source);
        if (!result.Admitted) return false;
        _maxReserved = Math.Max(_maxReserved, _admission.Snapshot().DeviceShares.Values.Sum());
        viewer.Decision = result.Decision;
        viewer.Source = source;
        viewer.Reservation = result.Reservation;
        var set = _scheduler.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_sim_" + viewer.Index.ToString(CultureInfo.InvariantCulture),
            Input = new PlaybackInput(new SourceVersion(source.FileId, 1_000_000, 1), "/sim/source-" + viewer.Index.ToString(CultureInfo.InvariantCulture) + ".mkv"),
            Plan = TwoHours, FfmpegSignature = "ffmpeg sim",
            Video = result.Decision.Variants.Select(v => new VideoRenditionRequest(v.Id, Transcode: v.Transcode, Open: true)).ToList(),
            SourceClass = PlaybackEncoderRegistry.SourceClassOf(source),
            StartSeconds = 0,
        });
        viewer.Set = set;
        viewer.Current = set.Video[0];
        viewer.Lower = set.Video.Count > 1 ? set.Video[1] : null;
        viewer.StartRequestedAt = _now;
        Request(viewer, 0);
        return true;
    }

    private void Request(Viewer viewer, int n)
    {
        viewer.PendingCancel = new CancellationTokenSource();
        viewer.PendingIndex  = n;
        viewer.PendingHandle = viewer.Current;
        viewer.Pending       = _scheduler.WaitForAsync(viewer.Set!, viewer.Current!, n, viewer.PendingCancel.Token);
    }

    /// <summary> One step of a hls.js-like viewer: take what arrived, play, fetch the next segment, report, seek or switch. Returns segments taken. </summary>
    private long StepViewer(Viewer viewer, double dt, List<double> startup, List<double> seeks, ref int stalls, ref double stallSeconds, ref int switches)
    {
        long taken = 0;
        if (viewer.Pending is { IsCompleted: true } done)
        {
            viewer.Pending = null;
            if (done.IsCompletedSuccessfully && done.Result is { } result)
            {
                using (result)
                {
                    if (result.Outcome == SegmentWaitOutcome.Ready)
                    {
                        taken++;
                        var descriptor = viewer.PendingHandle!.Descriptor;
                        if (!viewer.Started) { viewer.Started = true; startup.Add(_now - viewer.StartRequestedAt); viewer.Playhead = descriptor.StartOf(viewer.PendingIndex); }
                        if (viewer.Seeking) { viewer.Seeking = false; seeks.Add(_now - viewer.SeekRequestedAt); viewer.Playhead = descriptor.StartOf(viewer.PendingIndex); }
                        viewer.BufferEnd = descriptor.EndOf(viewer.PendingIndex);
                        viewer.Next = viewer.PendingIndex + 1;
                    }
                    else
                    {
                        Request(viewer, viewer.PendingIndex);      // 503 capacity / closed: ask again (hls.js retries)
                    }
                }
            }
        }

        // Play.
        if (viewer.Started && !viewer.Seeking)
        {
            if (viewer.Playhead + dt <= viewer.BufferEnd + 1e-9)
            {
                viewer.Playhead += dt;
                viewer.Watched  += dt;
                viewer.Stalling  = false;
            }
            else
            {
                if (!viewer.Stalling)
                {
                    stalls++;
                    if (_stallEvents.Count < 40)
                    {
                        var state = viewer.Pending != null && viewer.PendingHandle != null ? _scheduler.StateOf(viewer.Set!, viewer.PendingHandle, viewer.PendingIndex).ToString() : "none";
                        _stallEvents.Add(string.Create(CultureInfo.InvariantCulture,
                            $"t={_now:0.00} viewer {viewer.Index} {viewer.Kind} started {viewer.StartRequestedAt:0.0} playhead {viewer.Playhead:0.0} buffer {viewer.BufferEnd:0.0} pending {viewer.PendingIndex}@{viewer.PendingHandle?.VariantId} {state} switched {viewer.Switched} seeked {viewer.Seeked} running {_scheduler.RunningTranscodeCount}"));
                    }
                }
                viewer.Stalling = true;
                stallSeconds += dt;
                viewer.Playhead = Math.Max(viewer.Playhead, viewer.BufferEnd);
            }
        }

        // Seek far once; switch down once (hls.js fetches the new level from its buffer's end).
        if (viewer.SeekAt is { } seekAt && !viewer.Seeked && _now >= seekAt && viewer.Started && !viewer.Seeking)
        {
            viewer.Seeked = true;
            viewer.PendingCancel?.Cancel();
            viewer.Pending = null;
            var target = Math.Min(TwoHours.Duration - _scenario.WatchSeconds - 10, viewer.Playhead + 1800);
            viewer.Playhead = target;
            viewer.BufferEnd = target;
            viewer.Seeking = true;
            viewer.SeekRequestedAt = _now;
            _scheduler.Seek(viewer.Set!, target);
            Request(viewer, TwoHours.SegmentAt(target));
        }
        if (viewer.SwitchAt is { } switchAt && !viewer.Switched && _now >= switchAt && viewer.Lower != null && viewer.Started)
        {
            viewer.Switched = true;
            viewer.Current = viewer.Lower;
            switches++;
        }

        // Fetch the next segment while less than 90 s are buffered (one request at a time, like hls.js's fragment loader).
        if (viewer.Pending == null && !viewer.Seeking && viewer.Started && viewer.BufferEnd - viewer.Playhead < 90 && viewer.Next < TwoHours.Count)
            Request(viewer, viewer.Next);

        // Progress every 10 s.
        if (_now - viewer.LastReport >= 10 && viewer.Started)
        {
            viewer.LastReport = _now;
            _scheduler.ReportProgress(viewer.Set!, viewer.Playhead, viewer.Stalling || viewer.Seeking ? PlaybackClientState.Buffering : PlaybackClientState.Playing);
        }
        return taken;
    }

    /******************************************************************
     *  Nodes
     ******************************************************************/

    /// <summary> Moves every running chunk forward by <paramref name="dt"/> on its node's processor-shared engine and writes the segments it finished. </summary>
    private async Task AdvanceNodesAsync(double dt)
    {
        while (_executor.Started.TryDequeue(out var chunk))
        {
            chunk.StartedAt = _now;
            chunk.Overhead  = chunk.Work.Placement is { Remote: true, SharedPath: var shared } ? _scenario.RemoteOverhead + (shared ? 0 : 0.3) : 0.1;
            chunk.Cost      = CostOf(chunk.Work.Primary.Transcode!);
            _executor.Active.Add(chunk);
        }
        var writes = new List<Task>();
        foreach (var group in _executor.Active.Where(c => !c.Ended).GroupBy(c => c.Work.Placement?.DeviceKey ?? "local").ToList())
        {
            var node = group.First().Work.Placement?.NodeId;
            var dead = node != null && _dead.Contains(node);
            var working = group.Count(c => c.Overhead <= 0);
            if (working > 0 && !dead) _busySeconds[group.Key] = _busySeconds.GetValueOrDefault(group.Key) + dt;
            foreach (var chunk in group)
            {
                if (chunk.Token.IsCancellationRequested) { chunk.End(ChunkOutcome.Stopped(1)); continue; }
                if (dead)
                {
                    // kill -9: the connection is refused; the master sees it after its retries and produces the rest elsewhere.
                    chunk.DeadFor += dt;
                    if (chunk.DeadFor >= _scenario.DetectSeconds)
                    {
                        _placement.Report(chunk.Work.Placement!, RemoteChunkVerdict.NodeFailed);
                        _executor.Lost++;
                        chunk.End(ChunkOutcome.Failure("the node did not answer (simulated kill -9)", 1) with { RetryElsewhere = true });
                    }
                    continue;
                }
                if (chunk.Overhead > 0) { chunk.Overhead -= dt; continue; }
                chunk.Media += _scenario.EngineSpeed / Math.Max(1, working) / chunk.Cost * dt;
                writes.Add(chunk.WriteDueAsync());
            }
        }
        await Task.WhenAll(writes);
        _executor.Active.RemoveAll(c => c.Ended);
    }

    private double CostOf(VideoTranscodeSpec rung)
    {
        var cost = rung.Height >= 1080 ? 1.0 : rung.Height >= 720 ? _scenario.Cost720 : _scenario.Cost720 / 2;
        return rung.ToneMapper == ToneMapper.None ? cost : cost * _scenario.ToneMapCost;
    }

    /// <summary>
    ///     Waits (real time) until the scheduler saw every finished chunk, every started one reached the executor, and every
    ///     request whose segment is Ready now has its answer — so simulated time never runs ahead of the engine.
    /// </summary>
    private async Task QuiesceAsync(IReadOnlyList<Viewer>? viewers = null)
    {
        for (var spins = 0; spins < 400_000; spins++)
        {
            var running = _scheduler.RunningTranscodeCount;
            if (running == _executor.Active.Count(c => !c.Ended) + _executor.Started.Count && (viewers == null || viewers.All(Answered))) return;
            await Task.Yield();
            if (spins % 1000 == 999) await Task.Delay(1);
        }
        throw new TimeoutException("the simulation did not settle");
    }

    /// <summary> Whether a viewer's request is answered, or still legitimately waiting (its segment is not Ready). </summary>
    private bool Answered(Viewer viewer)
    {
        if (viewer.Pending is not { IsCompleted: false } || viewer.Set is not { IsClosed: false } set || viewer.PendingHandle is not { } handle) return true;
        return _scheduler.StateOf(set, handle, viewer.PendingIndex) != SegmentState.Ready;
    }

    /******************************************************************
     *  Executor
     ******************************************************************/

    /// <summary> The modeled nodes: every chunk is registered and moved forward by the simulation, through the scheduler's real sinks. </summary>
    private sealed class SimExecutor : IChunkExecutor
    {
        public ConcurrentQueue<SimChunk> Started { get; } = new();
        public List<SimChunk> Active { get; } = [];
        public long Lost { get; set; }
        public string Name => "sim";

        public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
        {
            var chunk = new SimChunk(work, primary, cancellationToken);
            Started.Enqueue(chunk);
            return chunk.Outcome.Task;
        }
    }

    private sealed class SimChunk(ChunkWork work, ISegmentSink sink, CancellationToken token)
    {
        public ChunkWork Work { get; } = work;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<ChunkOutcome> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public double StartedAt { get; set; }
        public double Overhead { get; set; }
        public double Cost { get; set; } = 1;
        public double Media { get; set; }
        public double DeadFor { get; set; }
        public int Next { get; set; } = work.Start;
        public bool Ended { get; private set; }
        public bool Finished => !Ended || Outcome.Task.IsCompleted;

        public void End(ChunkOutcome outcome)
        {
            Ended = true;
            Outcome.TrySetResult(outcome);
        }

        /// <summary> Writes every segment whose media the chunk has encoded by now; completes it after its last one. </summary>
        public async Task WriteDueAsync()
        {
            var descriptor = Work.Primary;
            while (Next < Work.End && descriptor.EndOf(Next) - descriptor.StartOf(Work.Start) <= Media + 1e-9)
            {
                var n = Next++;
                var info = new SplitSegmentInfo(n, 1000, 96, descriptor.StartOf(n), descriptor.EndOf(n) - descriptor.StartOf(n), descriptor.StartOf(n), true, 1, 0);
                try
                {
                    await sink.WriteSegmentAsync(new SegmentWrite(n, 1000, info, (stream, ct) => stream.WriteAsync(new byte[1000], ct).AsTask()), Token);
                }
                catch (OperationCanceledException)
                {
                    End(ChunkOutcome.Stopped(1));
                    return;
                }
                if (Token.IsCancellationRequested) { End(ChunkOutcome.Stopped(1)); return; }
            }
            if (Next >= Work.End) End(new ChunkOutcome(ChunkOutcomeKind.Completed, null, [], 0, "", 1));
        }
    }
}
