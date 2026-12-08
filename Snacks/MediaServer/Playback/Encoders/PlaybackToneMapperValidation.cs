using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Encoders;

/// <summary> One tone-mapper validation run: a mapper's graph into one consumer, on a PQ test pattern. </summary>
/// <param name="Mapper"> <see cref="ToneMappers.Name"/>. </param>
/// <param name="Consumer"> <c>software</c> (the graph ends in software frames) or <c>hw:{encoder}</c> (GPU frames into that encoder). </param>
/// <param name="Passed"> The graph ran and both patches landed in their bands. </param>
/// <param name="DarkLuma"> Mean output luma of the 10-nit patch. </param>
/// <param name="BrightLuma"> Mean output luma of the 203-nit (reference white) patch. </param>
/// <param name="Error"> Why it failed. </param>
/// <param name="ValidatedAt"> When (UTC). </param>
/// <param name="ElapsedMilliseconds"> Wall time of the run. </param>
/// <param name="Transient"> A failure that may pass on another try (the graph did not run, a timeout, an I/O error). </param>
public sealed record ToneMapperValidation(string Mapper, string Consumer, bool Passed, double? DarkLuma, double? BrightLuma, string? Error,
                                          DateTime ValidatedAt, long ElapsedMilliseconds, bool Transient = false);

/// <summary> What the validation found: the usable mappers (best first) and whether one handles Dolby Vision profile 5. </summary>
/// <param name="Mappers"> Validated mappers in preference order. </param>
/// <param name="DolbyVision"> A validated mapper that applies Dolby Vision (<see cref="ToneMapperSupport.DolbyVision"/>): profile 5 converts. </param>
public sealed record ToneMapperCapabilities(IReadOnlyList<ToneMapperSupport> Mappers, bool DolbyVision);

/// <summary>
///     Tone-mapper capability detection: a mapper whose filters are in the build is used only after a
///     real run of the exact chunk argv (<see cref="FfmpegPlaybackArgs.TranscodeChunk"/>) on this host tone-mapped a PQ test
///     pattern into the expected bands — the 10-nit patch dark, the 203-nit reference white bright. A plain 10 → 8-bit scale
///     (no tone mapping) puts reference white near luma 148 and fails; zscale gives ≈ 192 and VideoToolbox ≈ 229 (measured).
///     Results are cached per ffmpeg build (in this process and in <c>encoders.json</c>), so it runs once per install and
///     build, off the request path when the media server starts (the micro-benchmark), else on the first HDR session.
/// </summary>
public sealed partial class PlaybackEncoderRegistry
{
    /// <summary>
    ///     Version of the validation graph and pattern: results of another version are validated again. 2: every mapper is
    ///     also validated on an HLG pattern (results of version 1 never had one, so they are run again). 3: libplacebo's
    ///     reference-white patch may reach full white (<see cref="BrightBandOf"/>), so its earlier failures are run again.
    /// </summary>
    internal const int ToneMapperGraphVersion = 3;

    /// <summary> 10-bit limited-range PQ codes of the pattern: ≈ 10 nits (left half) and ≈ 203 nits, BT.2408 reference white (right). </summary>
    internal const int PatternDarkCode = 321, PatternBrightCode = 572;

    /// <summary>
    ///     10-bit limited-range HLG codes of the HLG pattern: ≈ 10 nits (left) and 75 % HLG, BT.2408 reference white (right).
    ///     VideoToolbox's <c>scale_vt</c> mapped 75 % HLG to luma 149–152 — darker than showing HLG unmapped (191) —
    ///     and desaturated colour to 0.44–0.63 of the reference, while zscale gave 192; the same bands as PQ keep it off HLG.
    /// </summary>
    internal const int HlgPatternDarkCode = 300, HlgPatternBrightCode = 721;

    /// <summary> Accepted mean output luma (8-bit) of the dark patch. </summary>
    public static (double Low, double High) DarkBand { get; } = (30, 110);

    /// <summary> Accepted mean output luma (8-bit) of the reference-white patch (untone-mapped ≈ 148 fails). </summary>
    public static (double Low, double High) BrightBand { get; } = (170, 245);

    /// <summary>
    ///     The reference-white band of <paramref name="mapper"/>: libplacebo maps BT.2408 reference white to SDR white by
    ///     design (measured on Apple silicon through MoltenVK: luma 234 limited range, 254 on the full-range readout, the dark
    ///     patch 61), so its ceiling is full white; the others keep the headroom they were measured with.
    /// </summary>
    /// <param name="mapper"> The mapper. </param>
    public static (double Low, double High) BrightBandOf(ToneMapper mapper) => mapper == ToneMapper.Libplacebo ? (BrightBand.Low, 255) : BrightBand;

    private static readonly ConcurrentDictionary<string, ToneMapperValidation> ProcessWideToneMappers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToneMapperValidation> _toneMapperResults = new(StringComparer.Ordinal);
    private Task<ToneMapperCapabilities>? _toneMapperTask;
    private string? _toneMapperBuild;
    private DateTime? _toneMapperRetryAt;

    /// <summary> Test hook: replaces the validation run of one (mapper, consumer). </summary>
    internal Func<ToneMapper, string, CancellationToken, Task<ToneMapperValidation>>? ToneMapperRunOverride { get; set; }

    /// <summary> Test hook: forgets the results this process validated (other registries then run their own). </summary>
    internal static void ForgetProcessWideToneMappers() => ProcessWideToneMappers.Clear();

    /// <summary>
    ///     Whether this registry reads the results other registries of this process validated: not with a
    ///     <see cref="ToneMapperRunOverride"/> (a stubbed registry would otherwise get a real run's result another test had just
    ///     validated, instead of its stub's — it neither reads nor writes the shared results).
    /// </summary>
    private bool SharesProcessResults => ToneMapperRunOverride == null;

    /// <summary>
    ///     The tone mappers validated on this host (single-flight; cached per build). Candidates are the mappers whose filters
    ///     the build has (VideoToolbox on macOS only); each is run into a software consumer (the H.264 encoder, or the burn-in
    ///     overlay when VideoToolbox frames would otherwise reach a VideoToolbox encoder) and, for VideoToolbox, into each
    ///     VideoToolbox encoder directly.
    /// </summary>
    /// <param name="cancellationToken"> Cancels this wait (a shared validation keeps running). </param>
    public async Task<ToneMapperCapabilities> ToneMappersAsync(CancellationToken cancellationToken)
    {
        var env = _env ??= await _environment(cancellationToken).ConfigureAwait(false);
        EnsureLoaded();
        Task<ToneMapperCapabilities> task;
        lock (_gate)
        {
            var stale = _toneMapperTask is { IsCompletedSuccessfully: true } && _toneMapperRetryAt is { } retry && retry <= DateTime.UtcNow;
            if (_toneMapperTask == null || _toneMapperBuild != env.BuildHash || _toneMapperTask.IsFaulted || _toneMapperTask.IsCanceled || stale)
            {
                _toneMapperRetryAt = null;
                var lifetime = _lifetime.Token;
                _toneMapperBuild = env.BuildHash;
                _toneMapperTask = Task.Run(() => ValidateToneMappersAsync(env, lifetime), CancellationToken.None);
            }
            task = _toneMapperTask;
        }
        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary> Every validation result known for this build (diagnostics, tests). </summary>
    public IReadOnlyList<ToneMapperValidation> ToneMapperResults
    {
        get
        {
            EnsureLoaded();
            var build = _env?.BuildHash ?? "";
            lock (_gate) return _toneMapperResults.Where(e => e.Key.StartsWith(build + "|", StringComparison.Ordinal)).Select(e => e.Value).ToList();
        }
    }

    /// <summary> The (mapper, consumer) runs a host with <paramref name="env"/> needs, in preference order. </summary>
    /// <param name="env"> The environment. </param>
    /// <param name="macOs"> Whether this host is macOS. </param>
    internal static IReadOnlyList<(ToneMapper Mapper, string Consumer)> ToneMapperRuns(PlaybackEnvironment env, bool macOs)
    {
        ArgumentNullException.ThrowIfNull(env);
        var runs = new List<(ToneMapper, string)>();
        if (env.Capabilities.H264Encoder is not { } h264) return runs;
        foreach (var mapper in ToneMappers.Preference)
        {
            if (!ToneMappers.RequiredFilters(mapper).All(env.Filters.Contains)) continue;
            if (mapper == ToneMapper.VideoToolbox && !macOs) continue;
            // The software path: through the overlay when the H.264 encoder would otherwise take VideoToolbox frames directly.
            if (!ToneMappers.KeepsHardwareFrames(mapper, h264, burnIn: false) || env.Filters.Contains("overlay")) runs.Add((mapper, "software"));
            if (mapper != ToneMapper.VideoToolbox) continue;
            foreach (var encoder in new[] { h264, env.Capabilities.HevcEncoder })
                if (encoder != null && ToneMappers.KeepsHardwareFrames(mapper, encoder, burnIn: false)) runs.Add((mapper, "hw:" + encoder));
        }
        return runs;
    }

    /// <summary>
    ///     The encoder a software-frames validation run encodes with: the H.264 rung encoder — but libx264 when that
    ///     is a GPU vendor's (offered only once its own self-test passes): the mapping happens in the graph, which hands every
    ///     encoder the same software frames, so a validated mapper serves the GPU encoder and its libx264 fallback alike.
    /// </summary>
    /// <param name="env"> The environment. </param>
    internal static string? SoftwareConsumer(PlaybackEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(env);
        return PlaybackEncoders.RequiresSelfTest(env.Capabilities.H264Encoder) && env.FallbackH264 is { } fallback ? fallback : env.Capabilities.H264Encoder;
    }

    private async Task<ToneMapperCapabilities> ValidateToneMappersAsync(PlaybackEnvironment env, CancellationToken lifetime)
    {
        var clock = Stopwatch.StartNew();
        var results = new Dictionary<(ToneMapper, string), ToneMapperValidation>();
        string? scratch = null;
        try
        {
            foreach (var (mapper, consumer) in ToneMapperRuns(env, OperatingSystem.IsMacOS()))
            {
                lifetime.ThrowIfCancellationRequested();
                var key = string.Join('|', env.BuildHash, ToneMappers.Name(mapper), consumer, "g" + ToneMapperGraphVersion.ToString(CultureInfo.InvariantCulture));
                ToneMapperValidation? known;
                lock (_gate) _toneMapperResults.TryGetValue(key, out known);
                if (known == null && SharesProcessResults && ProcessWideToneMappers.TryGetValue(Ffmpeg + "|" + key, out var shared)) known = shared;
                if (known is { Transient: true } && known.ValidatedAt + _options.TransientFailureLifetime <= DateTime.UtcNow) known = null;
                if (known == null)
                {
                    if (ToneMapperRunOverride is { } stub)
                    {
                        known = await stub(mapper, consumer, lifetime).ConfigureAwait(false);
                    }
                    else
                    {
                        scratch ??= Directory.CreateTempSubdirectory("snacks-tonemap-").FullName;
                        known = await RunToneMapperAsync(env, mapper, consumer, scratch, lifetime).ConfigureAwait(false);
                        ProcessWideToneMappers[Ffmpeg + "|" + key] = known;
                    }
                    if (known.Passed)
                        _logger?.LogInformation("Tone mapper {Mapper} ({Consumer}) validated: patches {Dark:0} / {Bright:0}", known.Mapper, consumer, known.DarkLuma, known.BrightLuma);
                    else
                        _logger?.LogInformation("Tone mapper {Mapper} ({Consumer}) is not used: {Error}", known.Mapper, consumer, known.Error);
                }
                lock (_gate)
                {
                    _toneMapperResults[key] = known;
                    if (known.Transient) _toneMapperRetryAt = known.ValidatedAt + _options.TransientFailureLifetime;
                }
                results[(mapper, consumer)] = known;
            }
        }
        finally
        {
            if (scratch != null) try { Directory.Delete(scratch, recursive: true); } catch { /* best effort */ }
            scratch = null;
            Save(force: true);
        }

        var mappers = new List<ToneMapperSupport>();
        try
        {
            foreach (var mapper in ToneMappers.Preference)
            {
                var software = results.TryGetValue((mapper, "software"), out var sw) && sw.Passed;
                var hardware = results.Where(r => r.Key.Item1 == mapper && r.Key.Item2.StartsWith("hw:", StringComparison.Ordinal) && r.Value.Passed)
                                      .Select(r => r.Key.Item2["hw:".Length..]).ToList();
                if (!software && hardware.Count == 0) continue;
                // The same mapper on the HLG pattern (one consumer: the mapping does not depend on it).
                var hlg = await ValidateHlgAsync(env, mapper, software ? "software" : "hw:" + hardware[0], lifetime, () => scratch ??= Directory.CreateTempSubdirectory("snacks-tonemap-").FullName).ConfigureAwait(false);
                mappers.Add(new ToneMapperSupport(mapper, software, hardware, hlg));
            }
        }
        finally
        {
            if (scratch != null) try { Directory.Delete(scratch, recursive: true); } catch { /* best effort */ }
            if (mappers.Count > 0) Save(force: true);
        }
        // The mappers that apply Dolby Vision RPUs, so profile 5 (no HDR10 base layer) converts with its real colours:
        // libplacebo (apply_dolbyvision) and Jellyfin's tonemapx (apply_dovi; the Docker image's CPU mapper, measured on
        // profile 5: correct colours, 4K → 1080p at 1.33× real time on 6 arm64 cores).
        for (var i = 0; i < mappers.Count; i++)
            if (mappers[i].SoftwareFrames && DolbyVisionOption(mappers[i].Mapper) is { } dv
                && await FilterHasOptionAsync(dv.Filter, dv.Option, lifetime).ConfigureAwait(false))
                mappers[i] = mappers[i] with { DolbyVision = true };
        var dolbyVision = mappers.Any(m => m.DolbyVision);
        // libplacebo is kept for what it alone converts on hosts without Jellyfin's tonemapx, Dolby Vision profile 5: ordinary
        // HDR keeps the mappers it was measured with (libplacebo is slower here, 41 against zscale's 68 fps on a 4K → 1080p
        // run on Apple silicon, and maps reference white to full white).
        var placebo = mappers.FindIndex(m => m.Mapper == ToneMapper.Libplacebo);
        if (placebo >= 0) mappers[placebo] = mappers[placebo] with { DolbyVisionOnly = true };
        _logger?.LogDebug("Tone mappers checked in {Elapsed} ms: {Mappers}", clock.ElapsedMilliseconds, string.Join(", ", mappers.Select(m => ToneMappers.Name(m.Mapper))));
        return new ToneMapperCapabilities(mappers, dolbyVision);
    }

    /// <summary>
    ///     Whether <paramref name="mapper"/> also maps HLG into the bands (cached like the PQ runs, under the
    ///     consumer name <c>{consumer}+hlg</c>).
    /// </summary>
    private async Task<bool> ValidateHlgAsync(PlaybackEnvironment env, ToneMapper mapper, string consumer, CancellationToken lifetime, Func<string> scratch)
    {
        var name = consumer + "+hlg";
        var key = string.Join('|', env.BuildHash, ToneMappers.Name(mapper), name, "g" + ToneMapperGraphVersion.ToString(CultureInfo.InvariantCulture));
        ToneMapperValidation? known;
        lock (_gate) _toneMapperResults.TryGetValue(key, out known);
        if (known == null && SharesProcessResults && ProcessWideToneMappers.TryGetValue(Ffmpeg + "|" + key, out var shared)) known = shared;
        if (known is { Transient: true } && known.ValidatedAt + _options.TransientFailureLifetime <= DateTime.UtcNow) known = null;
        if (known == null)
        {
            known = ToneMapperRunOverride is { } stub
                ? await stub(mapper, name, lifetime).ConfigureAwait(false)
                : await RunToneMapperAsync(env, mapper, consumer, scratch(), lifetime, hlg: true).ConfigureAwait(false);
            if (ToneMapperRunOverride == null) ProcessWideToneMappers[Ffmpeg + "|" + key] = known;
            if (known.Passed)
                _logger?.LogInformation("Tone mapper {Mapper} validated for HLG: patches {Dark:0} / {Bright:0}", known.Mapper, known.DarkLuma, known.BrightLuma);
            else
                _logger?.LogInformation("Tone mapper {Mapper} is not used for HLG: {Error}", known.Mapper, known.Error);
        }
        lock (_gate)
        {
            _toneMapperResults[key] = known;
            if (known.Transient) _toneMapperRetryAt = known.ValidatedAt + _options.TransientFailureLifetime;
        }
        return known.Passed;
    }

    /// <summary>
    ///     One validation: a 0.6 s HEVC Main10 PQ pattern (left half ≈ 10 nits, right half ≈ 203 nits) — or with
    ///     <paramref name="hlg"/> the HLG one (≈ 10 nits, 75 % HLG) — one chunk of the real argv at 320×180 into
    ///     <paramref name="consumer"/>, the output decoded and its patches measured.
    /// </summary>
    private async Task<ToneMapperValidation> RunToneMapperAsync(PlaybackEnvironment env, ToneMapper mapper, string consumer, string scratch, CancellationToken lifetime,
                                                                bool hlg = false)
    {
        var clock = Stopwatch.StartNew();
        ToneMapperValidation Result(bool passed, double? dark, double? bright, string? error, bool transient = false)
            => new(ToneMappers.Name(mapper), hlg ? consumer + "+hlg" : consumer, passed, dark, bright, error is null ? null : Tail(error), DateTime.UtcNow, clock.ElapsedMilliseconds,
                   !passed && transient);
        try
        {
            // VideoToolbox must hardware-decode its source (HEVC); the software mappers take any 10-bit PQ input.
            var pattern = await PatternAsync(scratch, hevc: mapper == ToneMapper.VideoToolbox, lifetime, hlg).ConfigureAwait(false);
            if (pattern == null) return Result(false, null, null, "no encoder could make the " + (hlg ? "HLG" : "PQ") + " test pattern");
            var encoder = consumer.StartsWith("hw:", StringComparison.Ordinal) ? consumer["hw:".Length..] : SoftwareConsumer(env)!;
            var burnIn  = consumer == "software" && ToneMappers.KeepsHardwareFrames(mapper, encoder, burnIn: false);
            var spec = new VideoTranscodeSpec
            {
                Encoder = encoder, Width = 320, Height = 180, Bitrate = 1_000_000, ToneMapper = mapper,
                Level   = PlaybackEncoders.IsHevc(encoder) ? VideoTranscodeSpec.HevcLevelFor(320, 180, 1_000_000) : "3.1",
                BurnIn  = burnIn ? new BurnInSubtitle { Id = "validation", StreamIndex = 0 } : null,
            };
            BurnInChunk? subtitles = null;
            if (burnIn)
            {
                var sup = Path.Combine(scratch, "clear.sup");
                await File.WriteAllBytesAsync(sup, PgsDisplaySets.Clear(320, 180, 0), lifetime).ConfigureAwait(false);
                subtitles = new BurnInChunk(sup, 0);
            }
            var plan = new SegmentPlan
            {
                Mode = SegmentPlanMode.Fixed, Duration = 0.6, Boundaries = [0], KeyframeAt = [0], ChunkStart = [true], CopyIndex = [0], FrameRate = 10,
            };
            var info  = new FileInfo(pattern);
            var input = new PlaybackInput(new SourceVersion(0, info.Length, info.LastWriteTimeUtc.Ticks), pattern);
            var run   = FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, spec, burnIn: subtitles);
            var sink  = new CaptureSink();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                timeout.CancelAfter(_options.RunTimeout);
                int? pid = null;
                try
                {
                    var outcome = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run with { Splitter = run.Splitter with { SpillDirectory = scratch } }, sink, timeout.Token,
                                                                      onStarted: id => { pid = id; _processes[id] = Process.GetProcessById(id); }).ConfigureAwait(false);
                    if (sink.Init == null || sink.Segments.Count == 0)
                        return Result(false, null, null, "the graph did not run: " + string.Join("; ", outcome.Primary.Issues.Select(i => i.Message).Append(outcome.StandardError.Trim()).Where(t => t.Length > 0)), transient: true);
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    return Result(false, null, null, "the graph took longer than " + _options.RunTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s", transient: true);
                }
                finally
                {
                    if (pid is { } id && _processes.TryRemove(id, out var process)) process.Dispose();
                }
            }
            var output = Path.Combine(scratch, "out-" + Guid.NewGuid().ToString("N")[..8] + ".mp4");
            await using (var file = File.Create(output))
            {
                await file.WriteAsync(sink.Init, lifetime).ConfigureAwait(false);
                foreach (var segment in sink.Segments) await file.WriteAsync(segment, lifetime).ConfigureAwait(false);
            }
            var decode = new FfmpegArgumentList().Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin")
                .Add("-i", PlaybackBinaries.FileUrl(output)).Add("-frames:v", "1").Add("-vf", "format=gray").Add("-f", "rawvideo").Add("pipe:1");
            var (code, pixels, error) = await RunToolAsync(decode, lifetime).ConfigureAwait(false);
            if (code != 0 || pixels.Length < 320 * 180) return Result(false, null, null, "the output did not decode: " + error);
            var dark   = Mean(pixels, 320, 16, 144, 40, 140);
            var bright = Mean(pixels, 320, 176, 304, 40, 140);
            var brightBand = BrightBandOf(mapper);
            var passed = dark >= DarkBand.Low && dark <= DarkBand.High && bright >= brightBand.Low && bright <= brightBand.High;
            return Result(passed, dark, bright, passed ? null : string.Create(CultureInfo.InvariantCulture, $"patches {dark:0} / {bright:0} outside the bands"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or UnauthorizedAccessException)
        {
            return Result(false, null, null, ex.Message, transient: true);
        }
    }

    /// <summary>
    ///     The PQ test pattern (made once per validation): HEVC Main10 through libx265, else VideoToolbox; for a software
    ///     mapper (<paramref name="hevc"/> false) lossless FFV1 when no HEVC encoder exists, so a build without libx265 still
    ///     validates zscale. Null when nothing encodes it.
    /// </summary>
    private async Task<string?> PatternAsync(string scratch, bool hevc, CancellationToken lifetime, bool hlg = false)
    {
        var (darkCode, brightCode, transfer) = hlg ? (HlgPatternDarkCode, HlgPatternBrightCode, "arib-std-b67") : (PatternDarkCode, PatternBrightCode, "smpte2084");
        var source = string.Create(CultureInfo.InvariantCulture,
            $"color=c=black:s=320x180:r=10:d=0.6,format=yuv420p10le,geq=lum='if(lt(X\\,160)\\,{darkCode}\\,{brightCode})':cb=512:cr=512,setparams=color_primaries=bt2020:color_trc={transfer}:colorspace=bt2020nc:range=tv");
        foreach (var encoder in hevc ? new[] { "libx265", "hevc_videotoolbox" } : ["libx265", "hevc_videotoolbox", "ffv1"])
        {
            var path = Path.Combine(scratch, "pattern-" + encoder + (hlg ? "-hlg" : "") + ".mkv");
            if (File.Exists(path)) return path;
            var args = new FfmpegArgumentList().Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y").Add("-f", "lavfi").Add("-i", source);
            if (encoder == "libx265")
                args.Add("-c:v", "libx265").Add("-preset", "ultrafast").Add("-x265-params", "log-level=error:keyint=6:colorprim=bt2020:transfer=" + transfer + ":colormatrix=bt2020nc")
                    .Add("-pix_fmt", "yuv420p10le");
            else if (encoder == "hevc_videotoolbox")
                args.Add("-vf", "format=p010le").Add("-c:v", "hevc_videotoolbox").Add("-profile:v", "main10").Add("-b:v", "2M");
            else
                args.Add("-c:v", "ffv1").Add("-pix_fmt", "yuv420p10le");
            args.Add("-color_primaries", "bt2020").Add("-color_trc", transfer).Add("-colorspace", "bt2020nc");
            if (encoder != "ffv1") args.Add("-tag:v", "hvc1");
            args.Add(PlaybackBinaries.FileUrl(path));
            var (code, _, _) = await RunToolAsync(args, lifetime).ConfigureAwait(false);
            if (code == 0 && File.Exists(path) && new FileInfo(path).Length > 0) return path;
            try { File.Delete(path); } catch { /* none */ }
        }
        return null;
    }

    /// <summary>
    ///     The option of <paramref name="mapper"/>'s filter that applies Dolby Vision RPUs, or null for a mapper without one
    ///     we have measured: libplacebo's <c>apply_dolbyvision</c>, Jellyfin's tonemapx <c>apply_dovi</c>. (Jellyfin's
    ///     tonemap_opencl has <c>apply_dovi</c> too; its graph here uploads the frames first and is not measured on profile 5.)
    /// </summary>
    internal static (string Filter, string Option)? DolbyVisionOption(ToneMapper mapper) => mapper switch
    {
        ToneMapper.Libplacebo => ("libplacebo", "apply_dolbyvision"),
        ToneMapper.Tonemapx   => ("tonemapx", "apply_dovi"),
        _                     => null,
    };

    /// <summary> Whether this build's <paramref name="filter"/> has the option <paramref name="option"/> (<c>ffmpeg -h filter=…</c>). </summary>
    private async Task<bool> FilterHasOptionAsync(string filter, string option, CancellationToken lifetime)
    {
        var (code, output, _) = await RunToolAsync(new FfmpegArgumentList().Add("-hide_banner").Add("-h", "filter=" + filter), lifetime).ConfigureAwait(false);
        return code == 0 && System.Text.Encoding.UTF8.GetString(output).Contains(option, StringComparison.Ordinal);
    }

    /// <summary> Runs ffmpeg (argv, tracked: module off kills it) bounded by <see cref="PlaybackEncoderOptions.RunTimeout"/>: exit code, stdout, stderr tail. </summary>
    private async Task<(int ExitCode, byte[] Output, string Error)> RunToolAsync(FfmpegArgumentList args, CancellationToken lifetime)
    {
        // One MediaProcess run, tracked (module off kills it), stdout captured, stderr tail 2 KiB.
        var output = new CapturedOutput();
        var run = await MediaProcess.RunAsync(new ProcessSpec
        {
            FileName = Ffmpeg, Arguments = args.Arguments, Timeout = _options.RunTimeout, StandardErrorLimit = 2048, ReadOutput = output.ReadAsync,
            Started = process => _processes[process.Id] = process,
            Ended = process => _processes.TryRemove(process.Id, out _),
        }, lifetime).ConfigureAwait(false);
        if (run.End != MediaProcessEnd.Exited)
        {
            lifetime.ThrowIfCancellationRequested();
            return (-1, [], "timed out");
        }
        return (run.ExitCode, output.Bytes, run.StandardError.Trim());
    }

    private static double Mean(byte[] pixels, int stride, int x0, int x1, int y0, int y1)
    {
        long sum = 0, count = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            sum += pixels[y * stride + x];
            count++;
        }
        return count == 0 ? 0 : (double)sum / count;
    }

    /// <summary> Keeps the init and every segment's bytes (validation outputs are a few KB). </summary>
    private sealed class CaptureSink : ISegmentSink
    {
        public byte[]? Init { get; private set; }

        public List<byte[]> Segments { get; } = [];

        public ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
        {
            Init ??= init;
            return ValueTask.FromResult(InitWriteOutcome.Written);
        }

        public async ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await segment.WriteToAsync(buffer, cancellationToken).ConfigureAwait(false);
            Segments.Add(buffer.ToArray());
        }
    }
}
