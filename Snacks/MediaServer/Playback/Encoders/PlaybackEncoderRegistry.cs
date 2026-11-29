using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Playback.Encoders;

/******************************************************************
 *  Options and records
 ******************************************************************/

/// <summary> Tunables of <see cref="PlaybackEncoderRegistry"/>. </summary>
public sealed class PlaybackEncoderOptions
{
    /// <summary> Overrides the metadata folder (results live in <c>{metadata}/playback/encoders.json</c>). </summary>
    public string? MetadataPathOverride { get; set; }

    /// <summary> Longest one self-test or benchmark run may take. </summary>
    public TimeSpan RunTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary> Longest the whole startup micro-benchmark may take (≤ 15 s). </summary>
    public TimeSpan BenchmarkBudget { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary> Seconds of synthetic 1920×1080 video each benchmark run encodes. </summary>
    public double BenchmarkSeconds { get; set; } = 3;

    /// <summary> Weight of a new measurement in a speed's exponentially weighted moving average. </summary>
    public double SpeedEwmaWeight { get; set; } = 0.3;

    /// <summary> Run the micro-benchmark when the media server turns on (off in tests). </summary>
    public bool BenchmarkWhenEnabled { get; set; } = true;

    /// <summary>
    ///     How long a self-test or tone-mapper validation that failed for a reason that may
    ///     pass (the encoder did not run, a timeout, an I/O error — VideoToolbox busy with a batch encode, a start before login)
    ///     is trusted; then, and at every media server start, it runs again. Passes and deterministic failures are kept per build.
    /// </summary>
    public TimeSpan TransientFailureLifetime { get; set; } = TimeSpan.FromHours(1);
}

/// <summary> What the forced-IDR self-test found for one encoder signature. </summary>
/// <param name="SignatureId"> <see cref="EncoderSignature.Id"/>. </param>
/// <param name="Encoder"> Encoder name. </param>
/// <param name="Usable"> The encoder ran and produced decodable fragmented MP4. </param>
/// <param name="ForcedIdrReliable"> Every forced IDR landed on its requested frame; false → 1-segment chunks. </param>
/// <param name="InitStable"> A run starting elsewhere produced byte-identical init (otherwise its rungs need per-segment inits). </param>
/// <param name="Codec"> The RFC 6381 codec string of the 640×360 test init. </param>
/// <param name="Error"> Why it failed, if it did. </param>
/// <param name="TestedAt"> When (UTC). </param>
/// <param name="ElapsedMilliseconds"> Wall time of the test. </param>
/// <param name="Transient">
///     The failure may pass on another try (the encoder did not run, a timeout, an I/O error) — trusted only for
///     <see cref="PlaybackEncoderOptions.TransientFailureLifetime"/> and until the next media server start.
/// </param>
public sealed record EncoderSelfTest(string SignatureId, string Encoder, bool Usable, bool ForcedIdrReliable, bool InitStable, string? Codec, string? Error,
                                     DateTime TestedAt, long ElapsedMilliseconds, bool Transient = false);

/// <summary>
///     The key of a measured encode speed (admission): encoder signature, source class (resolution × codec ×
///     range), rung class and pipeline.
/// </summary>
/// <param name="SignatureId"> <see cref="EncoderSignature.Id"/>. </param>
/// <param name="SourceClass"> <see cref="PlaybackEncoderRegistry.SourceClassOf"/>, or <c>synthetic</c> for benchmark seeds. </param>
/// <param name="RungClass"> <see cref="PlaybackEncoderRegistry.RungClassOf"/> (<c>1080-hevc</c>, <c>720-h264</c> …). </param>
/// <param name="Pipeline"> <c>plain</c>, <c>tonemap</c> or <c>burnin</c>. </param>
public readonly record struct SpeedKey(string SignatureId, string SourceClass, string RungClass, string Pipeline)
{
    /// <summary> Persisted form. </summary>
    public override string ToString() => SignatureId + "|" + SourceClass + "|" + RungClass + "|" + Pipeline;
}

/// <summary> One measured speed (media seconds per wall second on a device alone). </summary>
/// <param name="Speed"> EWMA of the samples. </param>
/// <param name="Samples"> How many samples it averages. </param>
/// <param name="UpdatedAt"> Last update (UTC). </param>
public sealed record SpeedEntry(double Speed, int Samples, DateTime UpdatedAt);

/// <summary> An expected encode speed and where it comes from (admission, admin "Now playing"). </summary>
/// <param name="Speed"> Media seconds per wall second, the device alone. </param>
/// <param name="Basis">
///     <c>measured</c> (chunks of exactly this encoder, source class, rung class and pipeline), <c>benchmark</c> (the startup
///     micro-benchmark's plain seed for the rung class × the pipeline's factor) or <c>default</c> (nothing measured yet).
/// </param>
/// <param name="Samples"> Chunks averaged into a <c>measured</c> speed (benchmark seeds count their runs); 0 for <c>default</c>. </param>
public readonly record struct SpeedEstimate(double Speed, string Basis, int Samples);

/// <summary> What the scheduler needs to know about an encoder. </summary>
/// <param name="ForcedIdrReliable"> False → transcode chunks of its rungs cover one segment each. </param>
/// <param name="InitStable"> False → its rungs get per-segment inits in their playlists. </param>
public readonly record struct EncoderTraits(bool ForcedIdrReliable, bool InitStable);

/******************************************************************
 *  Registry
 ******************************************************************/

/// <summary>
///     Encoder signatures, forced-IDR self-tests and measured encode speeds of this host:
///     <list type="bullet">
///         <item><b>Self-test</b> per <see cref="EncoderSignature"/> — lazy on first use (<see cref="EnsureTested"/>), then
///               cached in memory and in <c>{metadata}/playback/encoders.json</c> across restarts. It encodes a synthetic
///               clip with IDRs forced at irregular frame times, checks every one landed there (the splitter's sync-sample
///               check), and that a run starting elsewhere writes the same init. An unreliable encoder gets 1-segment
///               chunks; an init-unstable one gets per-segment inits; an unusable one is not offered.</item>
///         <item><b>Speeds</b> per <see cref="SpeedKey"/>: seeded by a micro-benchmark when the media server turns on (≤ 15 s
///               in total, off the request path, skipped when cached for this build), refined by every finished chunk
///               (EWMA). Admission budgets read them.</item>
///     </list>
///     Nothing runs while the media server is off; turning it off stops the benchmark and kills its processes.
/// </summary>
public sealed partial class PlaybackEncoderRegistry : IAsyncDisposable
{
    private readonly PlaybackEncoderOptions _options;
    private readonly Func<string> _metadataRoot;
    private readonly Func<CancellationToken, Task<PlaybackEnvironment>> _environment;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly IPlaybackBinaries _binaries;
    private readonly MediaServerFeature? _feature;
    private readonly object _gate = new();
    private readonly Dictionary<string, EncoderSelfTest> _tests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EncoderSelfTest> _nodeTests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpeedEntry> _speeds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<EncoderSelfTest>> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Process> _processes = new();
    private CancellationTokenSource _lifetime = new();
    private PlaybackEnvironment? _env;
    private bool _loaded;
    private DateTime _lastSave = DateTime.MinValue;
    private Task? _benchmark;
    private int _disposed;

    /// <summary> Creates the registry (DI). </summary>
    /// <param name="paths"> Media server paths (metadata folder). </param>
    /// <param name="settings"> Settings. </param>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="probe"> The ffmpeg environment (build hash, chosen encoders). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="binaries"> The ffmpeg self-tests and benchmarks run (default <see cref="PlaybackBinaries.Default"/>). </param>
    public PlaybackEncoderRegistry(MediaServerPaths paths, MediaServerSettingsStore settings, MediaServerFeature feature, PlaybackCapabilityProbe probe,
                                   PlaybackEncoderOptions options, ILogger<PlaybackEncoderRegistry> logger, IPlaybackBinaries? binaries = null)
        : this(options, () => options.MetadataPathOverride ?? paths.ResolveMetadataPath(settings.Current), ct => probe.GetAsync(cancellationToken: ct), logger, binaries)
    {
        _feature = feature;
        feature.StateChanged += OnFeatureStateChanged;
        if (feature.IsEnabled) StartBenchmark();
    }

    /// <summary> Test constructor. </summary>
    /// <param name="options"> Tunables. </param>
    /// <param name="metadataRoot"> Metadata folder. </param>
    /// <param name="environment"> The ffmpeg environment. </param>
    /// <param name="logger"> Optional logger. </param>
    /// <param name="binaries"> The ffmpeg to run (default <see cref="PlaybackBinaries.Default"/>). </param>
    internal PlaybackEncoderRegistry(PlaybackEncoderOptions options, Func<string> metadataRoot, Func<CancellationToken, Task<PlaybackEnvironment>> environment,
                                     Microsoft.Extensions.Logging.ILogger? logger = null, IPlaybackBinaries? binaries = null)
    {
        _options      = options;
        _metadataRoot = metadataRoot;
        _environment  = environment;
        _logger       = logger;
        _binaries     = binaries ?? PlaybackBinaries.Default;
    }

    private string FilePath => Path.Combine(_metadataRoot(), "playback", "encoders.json");

    private string Ffmpeg => _binaries.Ffmpeg;

    /// <summary> Processes of running self-tests and benchmarks (tests and diagnostics). </summary>
    internal IReadOnlyCollection<int> RunningProcessIds => _processes.Keys.ToArray();

    /// <summary> Whether the startup micro-benchmark is running. </summary>
    public bool Benchmarking => _benchmark is { IsCompleted: false };

    /******************************************************************
     *  Self-tests
     ******************************************************************/

    /// <summary> The cached self-test of <paramref name="encoder"/> on this build, or null when not known yet. </summary>
    /// <param name="encoder"> Encoder name. </param>
    public EncoderSelfTest? Result(string encoder)
    {
        if (_env is not { } env) return null;
        EnsureLoaded();
        EncoderSelfTest? result;
        lock (_gate) result = _tests.GetValueOrDefault(env.SignatureOf(encoder).Id);
        // A transient failure expires, so one busy moment never switches VideoToolbox to libx264 for good.
        return result is { Transient: true } && result.TestedAt + _options.TransientFailureLifetime <= DateTime.UtcNow ? null : result;
    }

    /// <summary>
    ///     Forgets the self-tests and tone-mapper validations of this build — every one
    ///     with <paramref name="all"/> (the admin's "re-test encoders"), else the transient failures (each media server start) —
    ///     so they run again.
    /// </summary>
    /// <param name="all"> Forget passes and deterministic failures too. </param>
    /// <returns> How many results were forgotten. </returns>
    public int ForgetResults(bool all)
    {
        EnsureLoaded();
        int forgotten;
        lock (_gate)
        {
            var tests = _tests.Where(e => all || e.Value.Transient).Select(e => e.Key).ToList();
            foreach (var key in tests) _tests.Remove(key);
            var mappers = _toneMapperResults.Where(e => all || (!e.Value.Passed && e.Value.Transient)).Select(e => e.Key).ToList();
            foreach (var key in mappers) _toneMapperResults.Remove(key);
            // Only this ffmpeg's shared results (they are keyed by it) — never those of a registry using another.
            var own = Ffmpeg + "|";
            foreach (var key in ProcessWideToneMappers.Where(e => e.Key.StartsWith(own, StringComparison.Ordinal) && (all || (!e.Value.Passed && e.Value.Transient)))
                                                      .Select(e => e.Key).ToList())
                ProcessWideToneMappers.TryRemove(key, out _);
            if (all || mappers.Count > 0) _toneMapperTask = null;
            forgotten = tests.Count + mappers.Count;
        }
        if (forgotten > 0) Save(force: true);
        return forgotten;
    }

    /// <summary>
    ///     The admin's "re-test encoders": forgets every result of this build and runs the self-tests,
    ///     tone-mapper validations and the micro-benchmark again in the background (off the request path).
    /// </summary>
    /// <returns> How many results were forgotten. </returns>
    public int Retest()
    {
        var forgotten = ForgetResults(all: true);
        StartBenchmark();
        return forgotten;
    }

    /// <summary> The traits the scheduler and session layer use; null while not tested (assumed reliable and stable). </summary>
    /// <param name="encoder"> Encoder name. </param>
    public EncoderTraits? Traits(string encoder) => Result(encoder) is { } r ? new EncoderTraits(r.ForcedIdrReliable && r.Usable, r.InitStable) : null;

    /// <summary>
    ///     Whether <paramref name="encoder"/> may be offered now. A GPU vendor's encoder
    ///     (<see cref="PlaybackEncoders.RequiresSelfTest"/>) only once its self-test passed — usable, forced IDRs on every boundary
    ///     and fast enough (<see cref="MinimumGpuSpeed"/>) — so an untested or failing driver never reaches a player. Every other
    ///     encoder unless its self-test found it unusable (VideoToolbox and libx264 need no passed self-test first).
    /// </summary>
    /// <param name="encoder"> Encoder name. </param>
    public bool Offers(string encoder)
        => PlaybackEncoders.RequiresSelfTest(encoder) ? Result(encoder) is { Usable: true, ForcedIdrReliable: true } : Result(encoder) is not { Usable: false };

    /// <summary>
    ///     <paramref name="capabilities"/> with only encoders this host offers now (<see cref="Offers"/>): an
    ///     H.264 encoder that is not offered falls back to libx264 (<paramref name="fallbackH264"/>, or libx264 itself for
    ///     VideoToolbox, as before), an HEVC one to none. Starts the self-test of every encoder not tested yet (in the background).
    /// </summary>
    /// <param name="capabilities"> The probed capabilities. </param>
    /// <param name="fallbackH264"> <see cref="PlaybackEnvironment.FallbackH264"/>. </param>
    /// <param name="startTests"> Start the missing self-tests (false: the admin report, which starts nothing). </param>
    public PlaybackCapabilities Offered(PlaybackCapabilities capabilities, string? fallbackH264, bool startTests = true)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var caps = capabilities;
        if (startTests)
            foreach (var encoder in new[] { caps.H264Encoder, caps.HevcEncoder, fallbackH264 })
                if (encoder != null) EnsureTested(encoder);
        if (caps.HevcEncoder is { } hevc && !Offers(hevc)) caps = caps with { HevcEncoder = null };
        if (caps.H264Encoder is { } h264 && h264 != PlaybackEncoders.Libx264 && !Offers(h264))
            caps = caps with { H264Encoder = PlaybackEncoders.RequiresSelfTest(h264) ? fallbackH264 : PlaybackEncoders.Libx264 };
        // HDR rungs only from an offered HEVC encoder that also passed the HDR self-test (tested once it is offered).
        var hdr = caps.HevcEncoder is { } offered && OffersHdr(offered) ? offered : null;
        if (startTests && caps.HevcEncoder is { } tested && hdr == null) EnsureHdrTested(tested);
        if (caps.HdrEncoder != hdr) caps = caps with { HdrEncoder = hdr };
        return caps;
    }

    /******************************************************************
     *  HDR self-test
     ******************************************************************/

    /// <summary> Suffix of an HDR self-test's id: the encoder's signature id + this (kept beside its plain self-test). </summary>
    internal const string HdrTestSuffix = "|hdr10";

    /// <summary>
    ///     The cached HDR self-test of HEVC encoder <paramref name="encoder"/> on this build (Main10 with BT.2020 PQ
    ///     tags from 10-bit frames, forced IDRs on every boundary, init stability), or null when not known yet. Transient failures
    ///     expire like a plain self-test's.
    /// </summary>
    /// <param name="encoder"> An HEVC encoder name. </param>
    public EncoderSelfTest? HdrResult(string encoder)
    {
        if (_env is not { } env) return null;
        EnsureLoaded();
        EncoderSelfTest? result;
        lock (_gate) result = _tests.GetValueOrDefault(env.SignatureOf(encoder).Id + HdrTestSuffix);
        return result is { Transient: true } && result.TestedAt + _options.TransientFailureLifetime <= DateTime.UtcNow ? null : result;
    }

    /// <summary> Whether HDR rungs may use <paramref name="encoder"/>: an offered HEVC encoder whose HDR self-test passed. </summary>
    /// <param name="encoder"> An encoder name. </param>
    public bool OffersHdr(string encoder)
        => PlaybackEncoders.IsHevc(encoder) && Offers(encoder) && HdrResult(encoder) is { Usable: true, ForcedIdrReliable: true };

    /// <summary> Starts the HDR self-test of <paramref name="encoder"/> in the background unless it is known or running. </summary>
    /// <param name="encoder"> An HEVC encoder name. </param>
    public void EnsureHdrTested(string encoder)
    {
        if (!PlaybackEncoders.IsHevc(encoder) || Volatile.Read(ref _disposed) != 0 || (_feature != null && !_feature.IsEnabled)) return;
        if (HdrResult(encoder) != null) return;
        _ = HdrSelfTestAsync(encoder, CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    /// <summary> The HDR self-test of HEVC encoder <paramref name="encoder"/>: cached, joined when running, else run now. </summary>
    /// <param name="encoder"> An HEVC encoder name. </param>
    /// <param name="cancellationToken"> Cancels the wait. </param>
    public async Task<EncoderSelfTest> HdrSelfTestAsync(string encoder, CancellationToken cancellationToken)
    {
        var env = _env ??= await _environment(cancellationToken).ConfigureAwait(false);
        if (HdrResult(encoder) is { } known) return known;
        var signature = env.SignatureOf(encoder);
        var lifetime = _lifetime.Token;
        var task = _running.GetOrAdd(signature.Id + HdrTestSuffix, _ => Task.Run(() => RunHdrSelfTestAsync(signature, lifetime), CancellationToken.None));
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (task.IsCompleted) _running.TryRemove(new KeyValuePair<string, Task<EncoderSelfTest>>(signature.Id + HdrTestSuffix, task));
        }
    }

    /// <summary> The rung an HDR self-test encodes: 640×360 PQ HEVC Main10 at 1 Mb/s. </summary>
    /// <param name="encoder"> An HEVC encoder name. </param>
    internal static VideoTranscodeSpec HdrTestRung(string encoder) => new()
    {
        Encoder = encoder, Width = 640, Height = 360, Bitrate = 1_000_000, Level = VideoTranscodeSpec.HevcLevelFor(640, 360, 1_000_000),
        Range = Playlists.VideoRange.Pq, ColorPrimaries = "bt2020", ColorTransfer = "smpte2084", ColorSpace = "bt2020nc",
    };

    /// <summary>
    ///     Whether an HDR self-test's init says HEVC Main10 (RFC 6381 <c>hvc1.2.…</c>: general_profile_idc 2) —
    ///     an encoder that silently wrote 8-bit Main from the 10-bit frames is not offered for HDR.
    /// </summary>
    /// <param name="codec"> The init's codec string. </param>
    internal static bool IsMain10(string? codec)
        => codec != null && (codec.StartsWith("hvc1.2.", StringComparison.Ordinal) || codec.StartsWith("hev1.2.", StringComparison.Ordinal));

    private async Task<EncoderSelfTest> RunHdrSelfTestAsync(EncoderSignature signature, CancellationToken lifetime)
    {
        var clock = Stopwatch.StartNew();
        var id = signature.Id + HdrTestSuffix;
        var spec = HdrTestRung(signature.Encoder);
        var plan = SelfTestPlan();
        var device = await DeviceAsync(signature.Encoder, lifetime).ConfigureAwait(false);
        EncoderSelfTest result;
        try
        {
            var whole = await RunCapturedAsync(FfmpegPlaybackArgs.SelfTestRun(spec, plan, 0, encoderDevice: device), lifetime).ConfigureAwait(false);
            if (whole.Init == null)
            {
                var why = string.Join("; ", whole.Result.Primary.Issues.Select(i => i.Kind + ": " + i.Message).Append(whole.Result.StandardError.Trim()).Where(t => t.Length > 0));
                result = new EncoderSelfTest(id, signature.Encoder, false, false, false, null,
                                             Tail("the 10-bit HDR encode did not run (exit " + whole.Result.ExitCode.ToString(CultureInfo.InvariantCulture) + "): " + why),
                                             DateTime.UtcNow, clock.ElapsedMilliseconds, Transient: true);
            }
            else
            {
                var codec    = whole.Result.Primary.Track?.Codec;
                var main10   = IsMain10(codec);
                var issues   = whole.Result.Primary.Issues;
                var reliable = main10 && issues.Count == 0 && whole.Result.Primary.Segments.Count == plan.Count && whole.Result.Primary.Segments.All(s => s.SyncFirst);
                var later    = await RunCapturedAsync(FfmpegPlaybackArgs.SelfTestRun(spec, plan, 2, encoderDevice: device), lifetime).ConfigureAwait(false);
                var stable   = later.Init != null && later.Init.AsSpan().SequenceEqual(whole.Init);
                var error    = !main10 ? "the stream is not HEVC Main10 (" + (codec ?? "no codec") + ")"
                             : reliable ? null : Tail(string.Join("; ", issues.Select(i => i.Kind + ": " + i.Message)));
                result = new EncoderSelfTest(id, signature.Encoder, main10, reliable, stable, codec, error, DateTime.UtcNow, clock.ElapsedMilliseconds);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or TimeoutException)
        {
            result = new EncoderSelfTest(id, signature.Encoder, false, false, false, null, Tail(ex.Message), DateTime.UtcNow, clock.ElapsedMilliseconds, Transient: true);
        }
        lock (_gate) _tests[id] = result;
        Save(force: true);
        if (result is { Usable: true, ForcedIdrReliable: true })
            _logger?.LogInformation("Playback encoder {Encoder} passed its HDR (Main10 PQ) self-test in {Elapsed} ms", signature.Encoder, result.ElapsedMilliseconds);
        else
            _logger?.LogWarning("Playback encoder {Encoder} HDR self-test: usable {Usable}, forced IDRs reliable {Reliable} ({Error}); HDR sessions play the Original only",
                                signature.Encoder, result.Usable, result.ForcedIdrReliable, result.Error);
        return result;
    }

    /// <summary>
    ///     The slowest a GPU vendor's encoder may be (× realtime, plain synthetic 1080p, the device alone) and
    ///     still be offered; one that cannot keep up with one viewer is no better than libx264 for playback.
    /// </summary>
    public const double MinimumGpuSpeed = 1.5;

    /// <summary> Starts the self-test of <paramref name="encoder"/> in the background unless it is known or running. </summary>
    /// <param name="encoder"> Encoder name. </param>
    public void EnsureTested(string encoder)
    {
        if (Volatile.Read(ref _disposed) != 0 || (_feature != null && !_feature.IsEnabled)) return;
        if (Result(encoder) != null) return;
        _ = SelfTestAsync(encoder, CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    /// <summary> The self-test of <paramref name="encoder"/>: cached, joined when running, else run now. </summary>
    /// <param name="encoder"> Encoder name. </param>
    /// <param name="cancellationToken"> Cancels the wait. </param>
    public async Task<EncoderSelfTest> SelfTestAsync(string encoder, CancellationToken cancellationToken)
    {
        var env = _env ??= await _environment(cancellationToken).ConfigureAwait(false);
        if (Result(encoder) is { } known) return known;
        var signature = env.SignatureOf(encoder);
        var lifetime = _lifetime.Token;
        var task = _running.GetOrAdd(signature.Id, _ => Task.Run(() => RunSelfTestAsync(signature, lifetime), CancellationToken.None));
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (task.IsCompleted) _running.TryRemove(new KeyValuePair<string, Task<EncoderSelfTest>>(signature.Id, task));
        }
    }

    /// <summary> Records a result of this host's own encoders (tests; nodes' results go through <see cref="RecordNode"/>). </summary>
    /// <param name="result"> The result. </param>
    internal void Record(EncoderSelfTest result)
    {
        EnsureLoaded();
        lock (_gate) _tests[result.SignatureId] = result;
        Save(force: true);
    }

    /******************************************************************
     *  Cluster nodes' self-tests
     ******************************************************************/

    /// <summary>
    ///     Records a cluster node's self-test of one of its encoder signatures, as the node advertised it. Kept per
    ///     (node, signature) — never in this host's own per-signature table: two nodes with the same ffmpeg build share signature
    ///     ids but not hardware — and in memory only (the node advertises it again on every heartbeat, also after a restart here).
    /// </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    /// <param name="result"> Its result (<see cref="EncoderSelfTest.SignatureId"/> = the node's signature id). </param>
    /// <returns>
    ///     Whether this changed what is known about that producer: its encoder, usability, forced-IDR reliability, init
    ///     stability, codec string or transience (not its test time or duration — the same result re-read from
    ///     another copy of the advertisement is no news). The latest result is kept either way.
    /// </returns>
    public bool RecordNode(string nodeId, EncoderSelfTest result)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrEmpty(result.SignatureId);
        var key = NodeKey(nodeId, result.SignatureId);
        lock (_gate)
        {
            var changed = !_nodeTests.TryGetValue(key, out var known) || !SameVerdict(known, result);
            _nodeTests[key] = result;
            return changed;
        }
    }

    /// <summary> Whether two self-test results of one signature say the same about it (everything but when and how long). </summary>
    private static bool SameVerdict(EncoderSelfTest a, EncoderSelfTest b)
        => a.Encoder == b.Encoder && a.Usable == b.Usable && a.ForcedIdrReliable == b.ForcedIdrReliable && a.InitStable == b.InitStable
           && string.Equals(a.Codec, b.Codec, StringComparison.Ordinal) && a.Transient == b.Transient;

    /// <summary> What node <paramref name="nodeId"/> reported for its signature <paramref name="signatureId"/>, or null. </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    /// <param name="signatureId"> The node's encoder signature id. </param>
    public EncoderSelfTest? NodeResult(string nodeId, string signatureId)
    {
        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(signatureId)) return null;
        lock (_gate) return _nodeTests.GetValueOrDefault(NodeKey(nodeId, signatureId));
    }

    /// <summary> <see cref="Traits"/> of a node's signature (null while the node reported nothing for it). </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    /// <param name="signatureId"> The node's encoder signature id. </param>
    public EncoderTraits? NodeTraits(string nodeId, string signatureId)
        => NodeResult(nodeId, signatureId) is { } r ? new EncoderTraits(r.ForcedIdrReliable && r.Usable, r.InitStable) : null;

    /// <summary> Forgets every result of <paramref name="nodeId"/> (it left the cluster or stopped accepting chunks). </summary>
    /// <param name="nodeId"> The node's cluster id. </param>
    /// <returns> How many results were forgotten. </returns>
    public int ForgetNode(string nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return 0;
        var prefix = nodeId + "\n";
        lock (_gate)
        {
            var keys = _nodeTests.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in keys) _nodeTests.Remove(key);
            return keys.Count;
        }
    }

    /// <summary> Node ids with recorded results (diagnostics, tests). </summary>
    internal IReadOnlyCollection<string> NodesWithResults
    {
        get
        {
            lock (_gate) return _nodeTests.Keys.Select(k => k[..k.IndexOf('\n', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal).ToList();
        }
    }

    private static string NodeKey(string nodeId, string signatureId) => nodeId + "\n" + signatureId;

    /// <summary> Sets the environment without probing (tests). </summary>
    /// <param name="env"> The environment. </param>
    internal void UseEnvironment(PlaybackEnvironment env) => _env = env;

    /// <summary> Boundaries the self-test forces IDRs at: irregular frame times (22, 44 and 60 frames at 23.976 fps). </summary>
    internal static SegmentPlan SelfTestPlan()
    {
        double Frame(int n) => Math.Round(n * 1001.0 / 24000, 6);
        double[] bounds = [0, Frame(22), Frame(44), Frame(60)];
        return new SegmentPlan
        {
            Mode = SegmentPlanMode.Fixed, Duration = Frame(72), Boundaries = bounds, KeyframeAt = bounds,
            ChunkStart = [true, true, true, true], CopyIndex = [0, 1, 2, 3], FrameRate = 24000.0 / 1001,
        };
    }

    private async Task<EncoderSelfTest> RunSelfTestAsync(EncoderSignature signature, CancellationToken lifetime)
    {
        var clock = Stopwatch.StartNew();
        var spec = new VideoTranscodeSpec
        {
            Encoder = signature.Encoder, Width = 640, Height = 360, Bitrate = 1_000_000,
            Level   = PlaybackEncoders.IsHevc(signature.Encoder) ? VideoTranscodeSpec.HevcLevelFor(640, 360, 1_000_000) : "3.1",
        };
        var plan = SelfTestPlan();
        var device = await DeviceAsync(signature.Encoder, lifetime).ConfigureAwait(false);
        EncoderSelfTest result;
        try
        {
            var whole = await RunCapturedAsync(FfmpegPlaybackArgs.SelfTestRun(spec, plan, 0, encoderDevice: device), lifetime).ConfigureAwait(false);
            if (whole.Init == null)
            {
                var why = string.Join("; ", whole.Result.Primary.Issues.Select(i => i.Kind + ": " + i.Message).Append(whole.Result.StandardError.Trim()).Where(t => t.Length > 0));
                result = new EncoderSelfTest(signature.Id, signature.Encoder, false, false, false, null,
                                             Tail("the encoder did not run (exit " + whole.Result.ExitCode.ToString(CultureInfo.InvariantCulture) + "): " + why), DateTime.UtcNow, clock.ElapsedMilliseconds,
                                             Transient: true);
            }
            else
            {
                var issues   = whole.Result.Primary.Issues;
                var reliable = issues.Count == 0 && whole.Result.Primary.Segments.Count == plan.Count && whole.Result.Primary.Segments.All(s => s.SyncFirst);
                var later    = await RunCapturedAsync(FfmpegPlaybackArgs.SelfTestRun(spec, plan, 2, encoderDevice: device), lifetime).ConfigureAwait(false);
                var stable   = later.Init != null && later.Init.AsSpan().SequenceEqual(whole.Init);
                result = new EncoderSelfTest(signature.Id, signature.Encoder, true, reliable, stable, whole.Result.Primary.Track?.Codec,
                                             reliable ? null : Tail(string.Join("; ", issues.Select(i => i.Kind + ": " + i.Message))), DateTime.UtcNow, clock.ElapsedMilliseconds);
                if (reliable && PlaybackEncoders.RequiresSelfTest(signature.Encoder)) result = await SpeedGateAsync(signature, result, lifetime).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or TimeoutException)
        {
            result = new EncoderSelfTest(signature.Id, signature.Encoder, false, false, false, null, Tail(ex.Message), DateTime.UtcNow, clock.ElapsedMilliseconds, Transient: true);
        }
        lock (_gate) _tests[signature.Id] = result;
        Save(force: true);
        if (!result.Usable || !result.ForcedIdrReliable || !result.InitStable)
            _logger?.LogWarning("Playback encoder {Encoder} self-test: usable {Usable}, forced IDRs reliable {Reliable}, init stable {Stable} ({Error})",
                                signature.Encoder, result.Usable, result.ForcedIdrReliable, result.InitStable, result.Error);
        else
            _logger?.LogInformation("Playback encoder {Encoder} passed its forced-IDR self-test in {Elapsed} ms", signature.Encoder, result.ElapsedMilliseconds);
        return result;
    }

    private static string Tail(string text) => text.Length <= 300 ? text.Trim() : text[^300..].Trim();

    /// <summary> This host's device of <paramref name="encoder"/> from the current environment (it may have been probed again). </summary>
    private async Task<PlaybackEncoderDevice?> DeviceAsync(string encoder, CancellationToken cancellationToken)
    {
        if (!PlaybackEncoders.RequiresSelfTest(encoder)) return null;
        try
        {
            return (await _environment(cancellationToken).ConfigureAwait(false)).DeviceOf(encoder);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return _env?.DeviceOf(encoder);
        }
    }

    /// <summary>
    ///     The speed part of a GPU vendor's self-test — a plain synthetic 1080p H.264/HEVC encode
    ///     (<see cref="MeasureAsync"/>); below <see cref="MinimumGpuSpeed"/> the encoder is not offered. The measurement seeds its
    ///     1080-class benchmark speed.
    /// </summary>
    private async Task<EncoderSelfTest> SpeedGateAsync(EncoderSignature signature, EncoderSelfTest passed, CancellationToken lifetime)
    {
        var hevc = PlaybackEncoders.IsHevc(signature.Encoder);
        var bitrate = TranscodeRungPlanner.BitrateFor(1920, 1080);
        var rung = new VideoTranscodeSpec
        {
            Encoder = signature.Encoder, Width = 1920, Height = 1080, Bitrate = bitrate,
            Level   = hevc ? VideoTranscodeSpec.HevcLevelFor(1920, 1080, bitrate) : TranscodeRungPlanner.LevelFor(1920, 1080, 24, bitrate * 11 / 10) ?? "4.0",
        };
        double? speed;
        try { speed = await MeasureAsync(rung, lifetime).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or TimeoutException)
        {
            return passed with { Usable = false, Error = Tail("the 1080p speed run failed: " + ex.Message), Transient = true };
        }
        if (speed is { } measured) RecordSpeed(new SpeedKey(signature.Id, "synthetic", RungClassOf(rung), "plain"), measured);
        return SpeedVerdict(passed, speed);
    }

    /// <summary>
    ///     A passed GPU vendor self-test after its 1080p speed run (× realtime; null = the run did not finish):
    ///     unchanged at or above <see cref="MinimumGpuSpeed"/>, else not usable — transient when the run did not finish.
    /// </summary>
    /// <param name="passed"> The self-test so far (usable, forced IDRs reliable). </param>
    /// <param name="speed"> The measured speed. </param>
    internal static EncoderSelfTest SpeedVerdict(EncoderSelfTest passed, double? speed)
    {
        ArgumentNullException.ThrowIfNull(passed);
        if (speed is not { } measured || !double.IsFinite(measured))
            return passed with { Usable = false, Error = "the 1080p speed run did not finish", Transient = true };
        if (measured < MinimumGpuSpeed)
            return passed with
            {
                Usable = false,
                Error  = string.Create(CultureInfo.InvariantCulture, $"{measured:0.0}× realtime at 1080p, below the {MinimumGpuSpeed:0.0}× a playback encoder needs"),
            };
        return passed;
    }

    /// <summary> Runs one self-test/benchmark ffmpeg into memory, killed after <see cref="PlaybackEncoderOptions.RunTimeout"/>. </summary>
    private async Task<(PlaybackRunResult Result, byte[]? Init)> RunCapturedAsync(PlaybackRun run, CancellationToken lifetime)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(_options.RunTimeout);
        var sink = new MemorySink();
        int? pid = null;
        try
        {
            var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run with { Splitter = run.Splitter with { SpillDirectory = Path.GetTempPath() } }, sink, timeout.Token,
                                                            onStarted: id => { pid = id; _processes[id] = Process.GetProcessById(id); }).ConfigureAwait(false);
            return (result, sink.Init);
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("the run took longer than " + _options.RunTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s");
        }
        finally
        {
            if (pid is { } id && _processes.TryRemove(id, out var process)) process.Dispose();
        }
    }

    /// <summary> Keeps the init and counts segments in memory (self-test and benchmark outputs are small). </summary>
    private sealed class MemorySink : ISegmentSink
    {
        public byte[]? Init { get; private set; }

        public ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
        {
            Init ??= init;
            return ValueTask.FromResult(InitWriteOutcome.Written);
        }

        public ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    /******************************************************************
     *  Speeds
     ******************************************************************/

    /// <summary> <c>{class}-{codec}-{sdr|hdr}</c> of a source (class = 480/720/1080/1440/2160 by its height). </summary>
    /// <param name="source"> The file. </param>
    public static string SourceClassOf(PlaybackSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var height = source.Height ?? 0;
        var size = height <= 480 ? 480 : height <= 720 ? 720 : height <= 1080 ? 1080 : height <= 1440 ? 1440 : 2160;
        var codec = PlaybackDecider.Normalize(source.VideoCodec) switch { "h264" => "h264", "hevc" => "hevc", "av1" => "av1", "vp9" => "vp9", "mpeg2video" => "mpeg2", _ => "other" };
        var range = PlaybackDecider.RangeOf(source) == Playlists.VideoRange.Sdr ? "sdr" : "hdr";
        return string.Create(CultureInfo.InvariantCulture, $"{size}-{codec}-{range}");
    }

    /// <summary> <c>{class}-{codec}</c> of a rung (<see cref="TranscodeRungPlanner.ClassOf"/>). </summary>
    /// <param name="rung"> The rung. </param>
    public static string RungClassOf(VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        return string.Create(CultureInfo.InvariantCulture, $"{TranscodeRungPlanner.ClassOf(rung.Width, rung.Height)}-{rung.VideoCodec}");
    }

    /// <summary>
    ///     The rung's pipeline (the speed key's part): <c>plain</c>, <c>tonemap-{mapper}</c> (each mapper has its own speed:
    ///     VideoToolbox runs on the GPU, zscale on the CPU), with <c>+burnin</c> when an image subtitle is overlaid
    ///     (<c>burnin</c> alone on an SDR source).
    /// </summary>
    /// <param name="rung"> The rung. </param>
    /// <remarks>
    ///     An HDR rung is <c>hdr</c> (10-bit software frames: the source decoded and scaled on the CPU) or
    ///     <c>hdr-videotoolbox</c> (decoded and scaled on the GPU), never seeded from the 8-bit plain benchmark as is.
    /// </remarks>
    public static string PipelineOf(VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        if (rung.Hdr) return rung.KeepsVideoToolboxFrames ? "hdr-videotoolbox" : "hdr";
        var mapped = rung.ToneMapper == ToneMapper.None ? "plain" : "tonemap-" + ToneMappers.Name(rung.ToneMapper);
        if (rung.BurnIn == null) return mapped;
        return mapped == "plain" ? "burnin" : mapped + "+burnin";
    }

    /// <summary>
    ///     The admission device of an encoder: one hardware engine for every VideoToolbox encoder, the CPU for software, and
    ///     one engine per GPU vendor too (<c>nvidia</c>, <c>intel</c> for Quick Sync, <c>amd</c> for AMF, <c>vaapi</c>), so a
    ///     GPU's H.264 and HEVC encodes share its budget.
    /// </summary>
    /// <param name="encoder"> Encoder name. </param>
    public static string DeviceOf(string encoder)
    {
        if (encoder.EndsWith("_videotoolbox", StringComparison.Ordinal)) return "videotoolbox";
        if (encoder == PlaybackEncoders.Libx264) return "cpu";
        if (encoder.EndsWith("_nvenc", StringComparison.Ordinal)) return "nvidia";
        if (encoder.EndsWith("_qsv", StringComparison.Ordinal)) return "intel";
        if (encoder.EndsWith("_amf", StringComparison.Ordinal)) return "amd";
        if (encoder.EndsWith("_vaapi", StringComparison.Ordinal)) return "vaapi";
        return encoder;
    }

    /// <summary> Conservative speeds (× realtime) by rung class before anything was measured. </summary>
    private static double DefaultSpeed(string rungClass) => rungClass.StartsWith("1080", StringComparison.Ordinal) ? 2.0 : rungClass.StartsWith("720", StringComparison.Ordinal) ? 4.0 : 6.0;

    /// <summary>
    ///     How much slower a pipeline is than a plain encode when only plain speeds are known (measured ratios: zscale ≈ 0.45
    ///     of a plain 4K → 1080p encode, scale_vt ≈ 0.8; a PGS overlay ≈ 0.8), until a chunk measures it.
    /// </summary>
    internal static double PipelineFactor(string pipeline)
    {
        var burnIn = pipeline.EndsWith("burnin", StringComparison.Ordinal);
        var mapped = burnIn ? pipeline.Replace("+burnin", "", StringComparison.Ordinal).Replace("burnin", "plain", StringComparison.Ordinal) : pipeline;
        var factor = mapped switch
        {
            "plain"                => 1.0,
            "tonemap-videotoolbox" => 0.8,
            "tonemap-zscale"       => 0.45,
            "hdr-videotoolbox"     => 0.8,                                 // GPU decode + scale, like the VideoToolbox mapper
            "hdr"                  => 0.45,                                // 10-bit software decode + scale (4K HEVC Main10 measured ≈ 4.4×, 4 cores)
            _                      => 0.6,
        };
        return burnIn ? factor * 0.8 : factor;
    }

    /// <summary>
    ///     The speed (media seconds per wall second, the device alone) of a rung of <paramref name="encoder"/> from a source of
    ///     <paramref name="sourceClass"/>: measured for exactly that, else the benchmark seed for the rung class (scaled for
    ///     the pipeline), else a conservative default.
    /// </summary>
    /// <param name="encoder"> Encoder name. </param>
    /// <param name="sourceClass"> <see cref="SourceClassOf"/>. </param>
    /// <param name="rung"> The rung. </param>
    public double Speed(string encoder, string sourceClass, VideoTranscodeSpec rung) => Estimate(encoder, sourceClass, rung).Speed;

    /// <summary> <see cref="Speed"/> with where it comes from (measured, benchmark seed or default). </summary>
    /// <param name="encoder"> Encoder name. </param>
    /// <param name="sourceClass"> <see cref="SourceClassOf"/>. </param>
    /// <param name="rung"> The rung. </param>
    public SpeedEstimate Estimate(string encoder, string sourceClass, VideoTranscodeSpec rung)
    {
        ArgumentNullException.ThrowIfNull(rung);
        EnsureLoaded();
        var rungClass = RungClassOf(rung);
        var pipeline = PipelineOf(rung);
        if (_env is { } env)
        {
            var id = env.SignatureOf(encoder).Id;
            lock (_gate)
            {
                if (_speeds.TryGetValue(new SpeedKey(id, sourceClass, rungClass, pipeline).ToString(), out var exact)) return new SpeedEstimate(exact.Speed, "measured", exact.Samples);
                if (_speeds.TryGetValue(new SpeedKey(id, "synthetic", rungClass, "plain").ToString(), out var seed)) return new SpeedEstimate(seed.Speed * PipelineFactor(pipeline), "benchmark", seed.Samples);
            }
        }
        return new SpeedEstimate(DefaultSpeed(rungClass) * PipelineFactor(pipeline), "default", 0);
    }

    /// <summary> Folds a measured speed into the table (EWMA); persisted at most once a minute. </summary>
    /// <param name="key"> What was measured. </param>
    /// <param name="speed"> Media seconds per wall second, normalized to the device alone. </param>
    public void RecordSpeed(SpeedKey key, double speed)
    {
        if (!(speed > 0) || !double.IsFinite(speed)) return;
        EnsureLoaded();
        var text = key.ToString();
        lock (_gate)
        {
            var weight = Math.Clamp(_options.SpeedEwmaWeight, 0.01, 1);
            _speeds[text] = _speeds.TryGetValue(text, out var old)
                ? new SpeedEntry(old.Speed * (1 - weight) + speed * weight, old.Samples + 1, DateTime.UtcNow)
                : new SpeedEntry(speed, 1, DateTime.UtcNow);
        }
        Save(force: false);
    }

    /// <summary> Records a finished chunk's speed (the engine's hook): normalized by how many encodes shared its device. </summary>
    /// <param name="rung"> The rung it encoded. </param>
    /// <param name="sourceClass"> Its source's class. </param>
    /// <param name="speed"> Media seconds per wall second it achieved. </param>
    /// <param name="sharing"> Mean number of transcode chunks on the same device over the chunk's life, itself included (≥ 1; time-weighted). </param>
    /// <param name="producerId">
    ///     The producer's speed-table id when a cluster node ran the chunk (<c>ClusterPlaybackProtocol.ProducerId</c>), so
    ///     its speeds stay its own; null for this host's encoder (its own signature key).
    /// </param>
    public void RecordChunk(VideoTranscodeSpec rung, string? sourceClass, double speed, double sharing, string? producerId = null)
    {
        ArgumentNullException.ThrowIfNull(rung);
        if (sourceClass == null || !double.IsFinite(sharing)) return;
        if (producerId != null)
        {
            RecordSpeed(new SpeedKey(producerId, sourceClass, RungClassOf(rung), PipelineOf(rung)), speed * Math.Max(1, sharing));
            return;
        }
        if (_env is not { } env) return;
        RecordSpeed(new SpeedKey(env.SignatureOf(rung.Encoder).Id, sourceClass, RungClassOf(rung), PipelineOf(rung)), speed * Math.Max(1, sharing));
    }

    /// <summary>
    ///     The expected speed of a cluster node's producer (<paramref name="producerId"/>) for a rung: measured on it for
    ///     exactly this source class, rung class and pipeline, else its advertised plain benchmark seed for the rung class
    ///     (<paramref name="seeds"/>: rung class → × realtime) scaled for the pipeline, else the conservative default.
    /// </summary>
    /// <param name="producerId"> <c>ClusterPlaybackProtocol.ProducerId(node, signature)</c>. </param>
    /// <param name="seeds"> The node's advertised speeds of that encoder. </param>
    /// <param name="sourceClass"> <see cref="SourceClassOf"/>. </param>
    /// <param name="rung"> The rung. </param>
    public SpeedEstimate EstimateProducer(string producerId, IReadOnlyDictionary<string, double>? seeds, string? sourceClass, VideoTranscodeSpec rung)
    {
        ArgumentException.ThrowIfNullOrEmpty(producerId);
        ArgumentNullException.ThrowIfNull(rung);
        EnsureLoaded();
        var rungClass = RungClassOf(rung);
        var pipeline = PipelineOf(rung);
        if (sourceClass != null)
            lock (_gate)
                if (_speeds.TryGetValue(new SpeedKey(producerId, sourceClass, rungClass, pipeline).ToString(), out var exact))
                    return new SpeedEstimate(exact.Speed, "measured", exact.Samples);
        if (seeds != null && seeds.TryGetValue(rungClass, out var seed) && seed > 0 && double.IsFinite(seed))
            return new SpeedEstimate(seed * PipelineFactor(pipeline), "benchmark", 1);
        return new SpeedEstimate(DefaultSpeed(rungClass) * PipelineFactor(pipeline), "default", 0);
    }

    /// <summary> Snapshot of every speed (admin metrics, tests). </summary>
    public IReadOnlyDictionary<string, SpeedEntry> Speeds
    {
        get
        {
            EnsureLoaded();
            lock (_gate) return new Dictionary<string, SpeedEntry>(_speeds, StringComparer.Ordinal);
        }
    }

    /******************************************************************
     *  Startup micro-benchmark
     ******************************************************************/

    /// <summary>
    ///     Self-tests the encoders this host would use and seeds the plain-pipeline speed of each rung class with a short
    ///     synthetic 1080p encode, within <see cref="PlaybackEncoderOptions.BenchmarkBudget"/> in total. Classes already
    ///     cached for this build are skipped.
    /// </summary>
    /// <param name="cancellationToken"> Stops it (its processes are killed). </param>
    public async Task BenchmarkAsync(CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var env = _env ??= await _environment(cancellationToken).ConfigureAwait(false);
        EnsureLoaded();
        // With a GPU vendor's H.264 encoder, libx264 (its fallback) is tested and measured too.
        var encoders = new[] { env.Capabilities.H264Encoder, env.Capabilities.HevcEncoder, env.FallbackH264 }.Where(e => e != null).Select(e => e!).Distinct().ToList();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        budget.CancelAfter(_options.BenchmarkBudget);
        try
        {
            foreach (var encoder in encoders) await SelfTestAsync(encoder, budget.Token).ConfigureAwait(false);
            // The HEVC encoder's HDR self-test (≈ 1 s), so the first HDR session need not wait for it.
            if (env.Capabilities.HevcEncoder is { } hevcEncoder && Offers(hevcEncoder)) await HdrSelfTestAsync(hevcEncoder, budget.Token).ConfigureAwait(false);
            // The tone mappers this build has, validated once (≈ 1–2 s), so the first HDR session need not wait.
            await ToneMappersAsync(budget.Token).ConfigureAwait(false);
            foreach (var encoder in encoders)
            {
                if (Result(encoder) is not { Usable: true }) continue;
                if (PlaybackEncoders.RequiresSelfTest(encoder) && !Offers(encoder)) continue;
                foreach (var (w, h) in PlaybackEncoders.IsHevc(encoder) ? new[] { (1920, 1080) } : new[] { (1920, 1080), (1280, 720), (854, 480) })
                {
                    var rung = new VideoTranscodeSpec
                    {
                        Encoder = encoder, Width = w, Height = h, Bitrate = TranscodeRungPlanner.BitrateFor(w, h),
                        Level = PlaybackEncoders.IsHevc(encoder) ? VideoTranscodeSpec.HevcLevelFor(w, h, TranscodeRungPlanner.BitrateFor(w, h)) : TranscodeRungPlanner.LevelFor(w, h, 24, TranscodeRungPlanner.BitrateFor(w, h) * 11 / 10) ?? "4.0",
                    };
                    var key = new SpeedKey(env.SignatureOf(encoder).Id, "synthetic", RungClassOf(rung), "plain");
                    lock (_gate) if (_speeds.ContainsKey(key.ToString())) continue;
                    var speed = await MeasureAsync(rung, budget.Token).ConfigureAwait(false);
                    if (speed is { } s) RecordSpeed(key, s);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogInformation("Playback encoder benchmark stopped after {Seconds:0.0} s (its budget or the media server stopped)", clock.Elapsed.TotalSeconds);
        }
        finally
        {
            // A self-test it was waiting for may still be killing its process: return only once every one is gone.
            try { await Task.WhenAll(_running.Values.ToArray()).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* their outcomes are recorded (or cancelled) by themselves */ }
        }
        Save(force: true);
        _logger?.LogInformation("Playback encoder benchmark finished in {Seconds:0.0} s", clock.Elapsed.TotalSeconds);
    }

    /// <summary> Encodes <see cref="PlaybackEncoderOptions.BenchmarkSeconds"/> of synthetic 1080p into <paramref name="rung"/>; media s / wall s. </summary>
    private async Task<double?> MeasureAsync(VideoTranscodeSpec rung, CancellationToken cancellationToken)
    {
        var seconds = _options.BenchmarkSeconds;
        var plan = new SegmentPlan
        {
            Mode = SegmentPlanMode.Fixed, Duration = seconds, Boundaries = [0], KeyframeAt = [0], ChunkStart = [true], CopyIndex = [0], FrameRate = 24,
        };
        var run = FfmpegPlaybackArgs.SelfTestRun(rung, plan, 0, "1920x1080", "24", await DeviceAsync(rung.Encoder, cancellationToken).ConfigureAwait(false));
        var clock = Stopwatch.StartNew();
        var (result, _) = await RunCapturedAsync(run, cancellationToken).ConfigureAwait(false);
        var wall = clock.Elapsed.TotalSeconds;
        if (result.ExitCode != 0 || wall <= 0) return null;
        return seconds / wall;
    }

    /******************************************************************
     *  Persistence
     ******************************************************************/

    private sealed record Stored(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("selfTests")] Dictionary<string, EncoderSelfTest> SelfTests,
        [property: JsonPropertyName("speeds")] Dictionary<string, SpeedEntry> Speeds,
        [property: JsonPropertyName("toneMappers")] Dictionary<string, ToneMapperValidation>? ToneMappers = null);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var path = FilePath;
                if (!File.Exists(path)) return;
                var info = new FileInfo(path);
                if (info.Length > 4 << 20) return;                       // never read an unreasonable file
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path), Json);
                if (stored is not { Version: 1 }) return;
                foreach (var (id, test) in stored.SelfTests ?? []) if (test != null && id == test.SignatureId) _tests[id] = test;
                foreach (var (key, speed) in stored.Speeds ?? []) if (speed is { Speed: > 0 } && double.IsFinite(speed.Speed)) _speeds[key] = speed;
                foreach (var (key, mapper) in stored.ToneMappers ?? []) if (mapper != null) _toneMapperResults[key] = mapper;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                _logger?.LogDebug(ex, "Playback encoder results unreadable; they are measured again");
            }
        }
    }

    private void Save(bool force)
    {
        // Never after disposal — work that ended late would write into a folder its owner may have deleted meanwhile.
        if (Volatile.Read(ref _disposed) != 0) return;
        Stored snapshot;
        lock (_gate)
        {
            if (!force && DateTime.UtcNow - _lastSave < TimeSpan.FromMinutes(1)) return;
            _lastSave = DateTime.UtcNow;
            snapshot = new Stored(1, new Dictionary<string, EncoderSelfTest>(_tests), new Dictionary<string, SpeedEntry>(_speeds),
                                  new Dictionary<string, ToneMapperValidation>(_toneMapperResults));
        }
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".partial");
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Saving playback encoder results failed");
        }
    }

    /******************************************************************
     *  Lifecycle
     ******************************************************************/

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        if (e.Current == MediaServerState.On)
        {
            ForgetResults(all: false);                             // transient failures run again at every start
            StartBenchmark();
            return;
        }
        Stop();
    }

    /// <summary> Starts the micro-benchmark in the background (media server on; skipped when one runs or it is off). </summary>
    private void StartBenchmark()
    {
        if (!_options.BenchmarkWhenEnabled || Benchmarking || Volatile.Read(ref _disposed) != 0) return;
        var token = _lifetime.Token;
        _benchmark = Task.Run(async () =>
        {
            try { await BenchmarkAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* module off */ }
            catch (Exception ex) { _logger?.LogWarning(ex, "Playback encoder benchmark failed"); }
        }, CancellationToken.None);
    }

    /// <summary> Whether the registry was disposed (it saves nothing from then on; tests). </summary>
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary> Stops self-tests and the benchmark and kills their processes (module off, disposal). </summary>
    internal void Stop()
    {
        var old = Interlocked.Exchange(ref _lifetime, new CancellationTokenSource());
        try { old.Cancel(); } catch (ObjectDisposedException) { /* disposed */ }
        foreach (var process in _processes.Values) MediaProcess.TryKill(process);
    }

    /// <summary>
    ///     Stops everything, and waits (at most 10 s) for the benchmark, self-tests and tone-mapper validation it stopped, so
    ///     nothing of this registry runs — or writes: <c>Save</c> is a no-op from now on — after it returns.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_feature != null) _feature.StateChanged -= OnFeatureStateChanged;
        Stop();
        List<Task> pending;
        lock (_gate) pending = [.. new[] { _benchmark, _toneMapperTask }.OfType<Task>(), .. _running.Values];
        pending.RemoveAll(task => task.IsCompleted);
        if (pending.Count == 0) return;
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (Exception) { /* stopping: cancelled, failed or timed out — their outcome no longer matters */ }
    }
}
