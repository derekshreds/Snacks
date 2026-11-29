using System.Globalization;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Playback.Sessions;

/// <summary> The budgets admission enforces, read on every decision (settings may change). </summary>
/// <param name="ThroughputShare"> Share of each encode device's time playback may reserve (<c>TranscodeThroughputPercent</c> / 100). </param>
/// <param name="EgressBitsPerSecond"> Total playback upload (<c>PlaybackEgressLimitMbps</c>); 0 = unlimited. </param>
/// <param name="CacheBytes"> Bytes the sessions' demand windows may pin (90 % of the transcode cache). </param>
/// <param name="WindowSeconds"> Length of one session's demand window (behind + ahead). </param>
public readonly record struct AdmissionBudget(double ThroughputShare, long EgressBitsPerSecond, long CacheBytes, double WindowSeconds);

/// <summary>
///     One encode device a session's top rung may be homed on (devices are (node, device)). This host's devices keep
///     their plain keys (<c>videotoolbox</c>, <c>cpu</c>); a cluster node's are <c>{nodeId}/{device}</c>.
/// </summary>
/// <param name="Key"> Budget key of the device. </param>
/// <param name="Speed"> Expected speed of the rung on it (× realtime, the device alone). </param>
/// <param name="Remote"> A cluster node's device: its segments come back over the master's NIC (ingress). </param>
/// <param name="SourceEgress"> The node reads the source through a media-source token (master egress ≈ the source's rate while it runs). </param>
/// <param name="Producer"> Display name of the node (diagnostics). </param>
public readonly record struct AdmissionDevice(string Key, double Speed, bool Remote = false, bool SourceEgress = false, string? Producer = null);

/// <summary> The encode devices a rung may run on across the cluster (<c>Realtime.ClusterChunkPlacement</c>). </summary>
public interface IPlaybackCapacitySource
{
    /// <summary> Every device a session's <paramref name="rung"/> could be homed on now (this host's when local encoding is on, and capable nodes'). </summary>
    /// <param name="rung"> The rung as decided. </param>
    /// <param name="sourceClass"> The session's source class (speed key). </param>
    IReadOnlyList<AdmissionDevice> DevicesFor(VideoTranscodeSpec rung, string sourceClass);

    /// <summary>
    ///     Whether some producer the cluster is <b>configured</b> to offer could burn
    ///     <paramref name="rung"/>'s subtitle in — this host when it encodes, or a compatible node that accepts chunks, is ready or
    ///     self-testing and burns that format — whatever its state of the moment (cool-downs, a suspect flag, heartbeat age do not
    ///     count), as <see cref="IRenditionProducers.MayMix"/> decides. <see cref="DevicesFor"/> counts only producers usable now:
    ///     none of them while such a node cools down after a failed chunk is a full budget (503, retried), not a format nobody burns.
    /// </summary>
    /// <param name="rung"> A burn-in rung as decided. </param>
    bool MayBurnIn(VideoTranscodeSpec rung);
}

/// <summary> What admission decided for one create or PATCH. </summary>
/// <param name="Admitted"> Whether the session may play. </param>
/// <param name="Decision"> The decision to play — the request's, or with fewer rungs when a budget is short. </param>
/// <param name="LimitedBy"> <c>encode</c>, <c>bandwidth</c> or <c>cache</c> when rungs were dropped or the session refused; else null. </param>
/// <param name="Reservation"> The admitted session's share of the budgets; dispose it when the playback ends. </param>
/// <param name="MaxBitrate">
///     Set when the version cannot fit the upload budget as decided (Direct Play or the copied Original): decide again with this
///     cap (bits per second) so a transcoded rung that fits is chosen.
/// </param>
public sealed record AdmissionResult(bool Admitted, PlaybackDecision Decision, string? LimitedBy, IDisposable? Reservation, long? MaxBitrate = null)
{
    /// <summary>
    ///     An HEVC rung of the decision has <b>no</b> device that could make it now (no live producer
    ///     of HEVC: every VideoToolbox node offline or cooling, this host not encoding) — not a budget trim. The session layer
    ///     decides once more without HEVC, so the 1080 class comes as H.264 instead of being dropped.
    /// </summary>
    public bool HevcUnplaceable { get; init; }

    /// <summary>
    ///     The decision burns a subtitle track in and <b>no</b> device could make any of its rungs now — no producer burns that
    ///     format (nodes of an earlier build advertise no VobSub or DVB burn-in, or no overlay filter) and this host does not
    ///     encode — not a budget trim. Answered like a full budget (<c>503 capacity</c> <c>reason: "busy"</c>, on every attempt),
    ///     a title whose default track is such a subtitle could not play at all; instead the session layer drops a default track
    ///     and decides again, and answers an explicitly selected one <c>422 subtitle_burnin_unavailable</c>.
    /// </summary>
    public bool BurnInUnplaceable { get; init; }
}

/// <summary>
///     Admission budgets of playback sessions: every create and PATCH reserves a share of
///     <list type="bullet">
///         <item><b>encode throughput</b> per device (VideoToolbox, CPU …): the time its top rung needs on that device,
///               <c>1 / speed</c> where speed (× realtime, the device alone) is keyed by encoder signature, source class, rung
///               class and pipeline (<see cref="PlaybackEncoderRegistry"/>: benchmark seeds, refined per chunk). Σ shares ≤
///               <c>TranscodeThroughputPercent</c> % of each device. A copied Original needs none.</item>
///         <item><b>upload</b> (<c>PlaybackEgressLimitMbps</c>, default unlimited): its top variant's average rate (a copied
///               Original: the copy's measured video average and its audio, not the file's rate).</item>
///         <item><b>cache</b>: what its demand window pins at that rate.</item>
///     </list>
///     A session that does not fit is offered a lower rung — its ladder shrinks from the top until the top fits (a version
///     over the upload budget is decided again under a bitrate cap) — else it is refused (<c>503 capacity</c>). A Direct
///     Stream session reserves its lowest rung's share only, and keeps its Original alone when even that
///     does not fit. Reservations of running sessions are never taken back: a new session
///     only gets what is left, so it can never starve them.
/// </summary>
public sealed class PlaybackAdmissionController
{
    private readonly object _gate = new();
    private readonly List<Reservation> _reservations = [];
    private readonly Func<AdmissionBudget> _budget;
    private readonly Func<VideoTranscodeSpec, string, IReadOnlyList<AdmissionDevice>> _devices;
    private readonly Func<VideoTranscodeSpec, bool> _mayBurnIn;                    // configured capability, not state

    /// <summary> Creates the controller (DI). </summary>
    /// <param name="settings"> Settings (throughput share, upload limit, cache size). </param>
    /// <param name="encoders"> Measured encode speeds. </param>
    /// <param name="engineOptions"> The engine's window lengths. </param>
    /// <param name="cluster">
    ///     The cluster's encode devices (this host's and the nodes'); null = this host's encoder only.
    /// </param>
    public PlaybackAdmissionController(MediaServerSettingsStore settings, PlaybackEncoderRegistry encoders, PlaybackEngineOptions engineOptions,
                                       IPlaybackCapacitySource? cluster = null)
        : this(() => new AdmissionBudget(
                   Math.Clamp(settings.Current.TranscodeThroughputPercent, 1, 100) / 100.0,
                   Math.Max(0, (long)settings.Current.PlaybackEgressLimitMbps) * 1_000_000,
                   (long)((engineOptions.CacheMaxBytesOverride ?? (long)Math.Max(1, settings.Current.TranscodeCacheMaxGb) << 30) * 0.9),
                   engineOptions.WindowBehindSeconds + engineOptions.WindowAheadSeconds),
               cluster == null ? LocalDevices(encoders.Speed) : cluster.DevicesFor, cluster == null ? null : cluster.MayBurnIn)
    {
    }

    /// <summary> Test constructor. </summary>
    /// <param name="budget"> Budgets. </param>
    /// <param name="speed"> Speed of (encoder, source class, rung). </param>
    internal PlaybackAdmissionController(Func<AdmissionBudget> budget, Func<string, string, VideoTranscodeSpec, double> speed)
        : this(budget, LocalDevices(speed))
    {
    }

    /// <summary> Test and simulation constructor: the devices each rung may be homed on. </summary>
    /// <param name="budget"> Budgets. </param>
    /// <param name="devices"> (rung, source class) → devices. </param>
    /// <param name="mayBurnIn">
    ///     Whether a configured producer could burn a rung's subtitle in
    ///     (<see cref="IPlaybackCapacitySource.MayBurnIn"/>); null = this host's encoder, which always can.
    /// </param>
    internal PlaybackAdmissionController(Func<AdmissionBudget> budget, Func<VideoTranscodeSpec, string, IReadOnlyList<AdmissionDevice>> devices,
                                         Func<VideoTranscodeSpec, bool>? mayBurnIn = null)
    {
        _budget    = budget;
        _devices   = devices;
        _mayBurnIn = mayBurnIn ?? (_ => true);
    }

    /// <summary> This host's encoder alone: one device per rung, <see cref="PlaybackEncoderRegistry.DeviceOf"/>. </summary>
    private static Func<VideoTranscodeSpec, string, IReadOnlyList<AdmissionDevice>> LocalDevices(Func<string, string, VideoTranscodeSpec, double> speed)
        => (rung, sourceClass) => [new AdmissionDevice(PlaybackEncoderRegistry.DeviceOf(rung.Encoder), speed(rung.Encoder, sourceClass, rung))];

    /// <summary>
    ///     Admits <paramref name="decision"/> for <paramref name="source"/>, reserving its share; <paramref name="replacing"/>
    ///     (a PATCH's current reservation) is not counted against it.
    /// </summary>
    /// <param name="decision"> The decider's verdict. </param>
    /// <param name="source"> The version. </param>
    /// <param name="replacing"> The session's current reservation, if any. </param>
    public AdmissionResult Admit(PlaybackDecision decision, PlaybackSource source, IDisposable? replacing = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(source);
        var budget = _budget();
        var sourceClass = PlaybackEncoderRegistry.SourceClassOf(source);
        var audio = decision.Audio.Where(a => a.Selected).Select(a => (long)a.Spec.Bitrate).DefaultIfEmpty(0).Max();
        // The devices each rung may be homed on (outside the lock: placement reads the cluster's registry).
        var devices = new Dictionary<VideoTranscodeSpec, IReadOnlyList<AdmissionDevice>>(ReferenceEqualityComparer.Instance);
        foreach (var variant in decision.Variants)
            if (variant.Transcode is { } rung && !devices.ContainsKey(rung)) devices[rung] = _devices(rung, sourceClass);
        var sourceRate = source.Bitrate ?? 0;
        // An HEVC rung no device could make now (none at all, not a budget trim) — the caller re-decides without HEVC.
        var hevcUnplaceable = devices.Any(d => d.Key.VideoCodec == "hevc" && d.Value.Count == 0);
        // A burned-in track no producer can burn (every burned rung without a device at all), and none the cluster is configured
        // to offer could — a burn-capable node that only cools down or is suspect leaves its rungs without a device now, which
        // is a full budget (503 busy, retried), not a refusal for the session (422).
        var burned = devices.Where(d => d.Key.BurnIn != null).ToList();
        var burnInUnplaceable = burned.Count > 0 && burned.All(d => d.Value.Count == 0 && !_mayBurnIn(d.Key));
        var result = AdmitLocked();
        if (burnInUnplaceable) result = result with { BurnInUnplaceable = true };
        return hevcUnplaceable ? result with { HevcUnplaceable = true } : result;

        AdmissionResult AdmitLocked()
        {
            lock (_gate)
            {
                var others = _reservations.Where(r => !ReferenceEquals(r, replacing)).ToList();
                var egressLeft = budget.EgressBitsPerSecond <= 0 ? long.MaxValue : budget.EgressBitsPerSecond - others.Sum(r => r.Egress);
                // Node → master segment ingest is budgeted with the same Mb/s (a full-duplex NIC) when a limit is set.
                var ingressLeft = budget.EgressBitsPerSecond <= 0 ? long.MaxValue : budget.EgressBitsPerSecond - others.Sum(r => r.Ingress);
                var cacheLeft  = budget.CacheBytes - others.Sum(r => r.Pinned);
                double DeviceUsed(string device) => others.Where(r => r.Device == device).Sum(r => r.Share);
                long Pinned(long bits) => (long)(budget.WindowSeconds * bits / 8);
                // The home device of a rung: the one with the most headroom left after its share (devices whose source reads or ingest
                // do not fit the NIC are passed over); null when none fits the throughput budget.
                (AdmissionDevice Device, double Share)? Home(VideoTranscodeSpec rung, long egress, bool nic, out bool bandwidth)
                {
                    bandwidth = false;
                    (AdmissionDevice, double)? best = null;
                    var headroom = double.MinValue;
                    foreach (var device in devices[rung])
                    {
                        var share = 1 / Math.Max(0.01, device.Speed);
                        var left = budget.ThroughputShare + 1e-9 - DeviceUsed(device.Key) - share;
                        if (left < 0) continue;
                        if (nic && (egress + (device.SourceEgress ? sourceRate : 0) > egressLeft || (device.Remote ? rung.Bitrate : 0) > ingressLeft))
                        {
                            bandwidth = true;
                            continue;
                        }
                        if (left > headroom + 1e-12)
                        {
                            headroom = left;
                            best = (device, share);
                        }
                    }
                    if (best != null) bandwidth = false;
                    return best;
                }

                switch (decision.Method)
                {
                    case PlaybackMethod.DirectPlay:
                    {
                        var rate = source.Bitrate ?? 0;
                        if (rate > egressLeft) return OverUpload(decision, egressLeft, audio);
                        return Reserve(decision, null, null, 0, rate, 0);
                    }
                    case PlaybackMethod.DirectStream:
                    {
                        // What the copy sends: the Original's video (its measured average once the plan is known — the file's
                        // bitrate would reserve every interleaved audio track too, 12.9 Mb/s for a 5.3 Mb/s copy) and the audio.
                        var copied = decision.Variants.FirstOrDefault(v => v.IsOriginal)?.Bitrate ?? source.Bitrate ?? 0;
                        var original = copied + audio;
                        if (original > egressLeft) return OverUpload(decision, egressLeft, audio);
                        if (Pinned(original) > cacheLeft) return Refused(decision, "cache");
                        // The Original is a copy (no encode). The session reserves only its lowest rung — the down-switch that
                        // keeps a slow link playing — not its top one: reserving the top one, four idle Direct Stream sessions would
                        // take VideoToolbox's whole budget (0.70) and refuse every transcode while one copy runs, and on a libx264
                        // host one of them would refuse the next user's 480p. Its higher rungs stay in the ladder as a soft
                        // overbook (used only while that client's bandwidth falls between the Original and the floor).
                        var rungs = decision.Variants.Where(v => !v.IsOriginal).ToList();
                        if (rungs.Count > 0)
                        {
                            // The floor is a down-switch the client may never make: it reserves the encode share only (its source
                            // reads and ingest, if a node made it, are a soft overbook like its higher rungs).
                            var floor = rungs[^1].Transcode!;
                            if (Home(floor, 0, nic: false, out _) is { } home)
                                return Reserve(decision, null, home.Device.Key, home.Share, original, Pinned(original));
                        }
                        var originalOnly = decision with { Variants = decision.Variants.Where(v => v.IsOriginal).ToList() };
                        return Reserve(originalOnly, rungs.Count > 0 ? "encode" : null, null, 0, original, Pinned(original));
                    }
                    default:
                    {
                        // Transcode: the ladder shrinks from the top until its top rung fits every budget.
                        string? limit = null;
                        for (var k = 0; k < decision.Variants.Count; k++)
                        {
                            var top = decision.Variants[k].Transcode!;
                            var rate = top.Bitrate + audio;
                            // Encode first, then upload, then cache (the order of limitedBy): a device that fits the throughput
                            // budget but not the NIC (client egress + its source reads + its ingest) is "bandwidth".
                            if (Home(top, rate, nic: true, out var bandwidth) is not { } home) { limit ??= bandwidth ? "bandwidth" : "encode"; continue; }
                            if (Pinned(rate) > cacheLeft) { limit ??= "cache"; continue; }
                            var egress = rate + (home.Device.SourceEgress ? sourceRate : 0);
                            return Reserve(decision with { Variants = decision.Variants.Skip(k).ToList() }, k > 0 ? limit : null, home.Device.Key, home.Share, egress,
                                           Pinned(rate), home.Device.Remote ? top.Bitrate : 0);
                        }
                        return Refused(decision, limit ?? "encode");
                    }
                }
            }
        }
    }

    /// <summary> What is reserved now (admin metrics, tests): per device share, upload and cache. </summary>
    public AdmissionSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new AdmissionSnapshot(
                _reservations.Count,
                _reservations.Where(r => r.Device != null).GroupBy(r => r.Device!).ToDictionary(g => g.Key, g => Math.Round(g.Sum(r => r.Share), 4), StringComparer.Ordinal),
                _reservations.Sum(r => r.Egress),
                _reservations.Sum(r => r.Pinned)) { IngressBitsPerSecond = _reservations.Sum(r => r.Ingress) };
        }
    }

    /// <summary> The budgets as configured now (admin metrics). </summary>
    public AdmissionBudget Budget => _budget();

    /// <summary>
    ///     What one admitted playback holds (admin "Now playing"): its encode device and share of it, its upload and its cache
    ///     pins; null when <paramref name="reservation"/> is not one of this controller's (or was released).
    /// </summary>
    /// <param name="reservation"> A reservation from <see cref="Admit"/>. </param>
    public AdmissionShare? Describe(IDisposable? reservation)
    {
        if (reservation is not Reservation r) return null;
        lock (_gate)
        {
            if (!_reservations.Contains(r)) return null;
            return new AdmissionShare(r.Device, Math.Round(r.Share, 4), r.Egress, r.Pinned) { IngressBitsPerSecond = r.Ingress };
        }
    }

    private AdmissionResult Reserve(PlaybackDecision decision, string? limitedBy, string? device, double share, long egress, long pinned, long ingress = 0)
    {
        var reservation = new Reservation(this, device, share, egress, pinned) { Ingress = ingress };
        _reservations.Add(reservation);
        return new AdmissionResult(true, decision, limitedBy, reservation);
    }

    private static AdmissionResult Refused(PlaybackDecision decision, string limitedBy) => new(false, decision, limitedBy, null);

    /// <summary> Over the upload budget as decided: a cap that leaves room for the audio, or a refusal when even that is gone. </summary>
    private static AdmissionResult OverUpload(PlaybackDecision decision, long egressLeft, long audio)
    {
        var video = egressLeft - audio;
        return video >= TranscodeRungPlanner.MinimumBitrate
            ? new AdmissionResult(false, decision, "bandwidth", null, MaxBitrate: egressLeft)
            : Refused(decision, "bandwidth");
    }

    private void Release(Reservation reservation)
    {
        lock (_gate) _reservations.Remove(reservation);
    }

    /// <summary> One admitted playback's share. </summary>
    private sealed class Reservation(PlaybackAdmissionController owner, string? device, double share, long egress, long pinned) : IDisposable
    {
        private int _disposed;

        public string? Device { get; } = device;
        public double Share { get; } = share;
        public long Egress { get; } = egress;
        public long Pinned { get; } = pinned;

        /// <summary> Node → master segment ingest this playback reserved (its top rung's rate when a node is its home). </summary>
        public long Ingress { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(this);
        }

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Device}:{Share:0.###}/{Egress}/{Pinned}");
    }
}

/// <summary> One admitted playback's share of the budgets. </summary>
/// <param name="Device"> Encode device it reserved (<c>videotoolbox</c>, <c>cpu</c> …); null for a copy or Direct Play. </param>
/// <param name="Share"> Its share of that device (0–1: 1 / the top kept rung's speed). </param>
/// <param name="EgressBitsPerSecond"> Upload it reserved (its top variant's average rate). </param>
/// <param name="PinnedBytes"> Cache its demand window pins at that rate. </param>
public sealed record AdmissionShare(string? Device, double Share, long EgressBitsPerSecond, long PinnedBytes)
{
    /// <summary> Node → master segment ingest it reserved (0 when this host encodes it). </summary>
    public long IngressBitsPerSecond { get; init; }
}

/// <summary> Reserved budgets right now. </summary>
/// <param name="Sessions"> Admitted playbacks. </param>
/// <param name="DeviceShares"> Reserved share of each encode device (0–1). </param>
/// <param name="EgressBitsPerSecond"> Reserved upload. </param>
/// <param name="PinnedBytes"> Reserved cache. </param>
public sealed record AdmissionSnapshot(int Sessions, IReadOnlyDictionary<string, double> DeviceShares, long EgressBitsPerSecond, long PinnedBytes)
{
    /// <summary> Reserved node → master segment ingest. </summary>
    public long IngressBitsPerSecond { get; init; }
}
