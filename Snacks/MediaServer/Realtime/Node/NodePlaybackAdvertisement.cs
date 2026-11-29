using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Models;
using Snacks.Services;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary> Run state of a node's playback self-tests (<see cref="NodePlaybackCapabilities.State"/>). </summary>
public static class NodePlaybackStates
{
    /// <summary> The self-tests are running; nothing may be placed yet. </summary>
    public const string Testing = "testing";

    /// <summary> At least one advertised encoder is usable. </summary>
    public const string Ready = "ready";

    /// <summary> The self-tests finished and no encoder is usable (or the environment could not be probed). </summary>
    public const string Failed = "failed";
}

/// <summary>
///     Builds the <see cref="NodePlaybackCapabilities"/> a node advertises from what its runtime knows. Pure: the
///     same inputs give an equal advertisement; every call returns a new instance (published snapshots are never mutated).
/// </summary>
public static class NodePlaybackAdvertisementBuilder
{
    /// <summary> Everything the advertisement is made of. </summary>
    /// <param name="Config"> The node's cluster configuration (playback device settings, encoder preference). </param>
    /// <param name="Devices"> The node's detected devices. </param>
    /// <param name="State"> <see cref="NodePlaybackStates"/>. </param>
    /// <param name="Environment"> The node's playback environment (null before it was probed). </param>
    /// <param name="HwAccels"> <c>ffmpeg -hwaccels</c>. </param>
    /// <param name="SelfTests"> Self-test results of the environment's encoders (any order; matched by signature id). </param>
    /// <param name="Speeds"> The node registry's speed table (<see cref="PlaybackEncoderRegistry.Speeds"/>). </param>
    /// <param name="ToneMappers"> Validated tone mappers (null = not validated yet). </param>
    /// <param name="TestedAt"> When the self-tests finished (null while testing). </param>
    public sealed record Input(
        ClusterConfig Config,
        IReadOnlyList<HardwareDevice> Devices,
        string State,
        PlaybackEnvironment? Environment = null,
        IReadOnlyList<string>? HwAccels = null,
        IReadOnlyCollection<EncoderSelfTest>? SelfTests = null,
        IReadOnlyDictionary<string, SpeedEntry>? Speeds = null,
        ToneMapperCapabilities? ToneMappers = null,
        DateTime? TestedAt = null);

    /// <summary>
    ///     The encoders a node with <paramref name="environment"/> offers: its H.264 and HEVC rung encoders — and
    ///     libx264 beside a GPU vendor's H.264 encoder (<see cref="PlaybackEnvironment.FallbackH264"/>), so a GPU whose self-test
    ///     fails still leaves the node its CPU.
    /// </summary>
    /// <param name="environment"> The node's environment. </param>
    public static IReadOnlyList<string> OfferedEncoders(PlaybackEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return new[] { environment.Capabilities.H264Encoder, environment.FallbackH264, environment.Capabilities.HevcEncoder }
            .Where(e => !string.IsNullOrEmpty(e)).Select(e => e!).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    ///     Whether a self-test result lets the node offer <paramref name="encoder"/> — usable, and for a GPU
    ///     vendor's encoder also forced IDRs on every boundary (the speed check folds into usable), as on the master
    ///     (<c>PlaybackEncoderRegistry.Offers</c>).
    /// </summary>
    /// <param name="encoder"> The encoder. </param>
    /// <param name="test"> Its self-test, or null while untested. </param>
    public static bool Offers(string encoder, EncoderSelfTest? test)
        => test is { Usable: true } && (!PlaybackEncoders.RequiresSelfTest(encoder) || test.ForcedIdrReliable);

    /// <summary> Builds the advertisement. </summary>
    /// <param name="input"> What it is made of. </param>
    public static NodePlaybackCapabilities Build(Input input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Config);
        var env = input.Environment;
        var advert = new NodePlaybackCapabilities
        {
            ProtocolVersion   = ClusterPlaybackProtocol.Version,
            CompatibilityId   = ClusterPlaybackProtocol.CompatibilityId,
            AcceptsChunks     = true,
            State             = input.State,
            EncoderPreference = input.Config.EffectivePlaybackEncoder,
            HwAccels          = (input.HwAccels ?? []).ToList(),
            TestedAt          = input.TestedAt is { } testedAt ? WholeSeconds(testedAt) : null,
        };

        if (env != null)
        {
            advert.FfmpegVersion   = env.FfmpegSignature;
            advert.FfmpegBuildHash = env.BuildHash.Length > 0 ? env.BuildHash : null;
            advert.Filters         = ClusterPlaybackProtocol.AdvertisedFilters.Where(env.Filters.Contains).ToList();
            advert.Overlay         = env.Capabilities.Overlay;
            // VobSub and DVB chunks come as trimmed Matroska copies; a node of an older build takes PGS only.
            advert.BurnInFormats   = env.Capabilities.Overlay ? [.. ClusterPlaybackProtocol.BurnInFormats] : [];
            var tests = (input.SelfTests ?? []).Where(t => t != null).GroupBy(t => t.SignatureId, StringComparer.Ordinal)
                                                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
            foreach (var encoder in OfferedEncoders(env))
            {
                var signature = env.SignatureOf(encoder);
                tests.TryGetValue(signature.Id, out var test);
                advert.Encoders.Add(new NodePlaybackEncoder
                {
                    SignatureId       = signature.Id,
                    Encoder           = encoder,
                    Codec             = PlaybackEncoders.IsHevc(encoder) ? "hevc" : "h264",
                    // The detected device that runs it (an AMD GPU's VAAPI encoders are on amd).
                    DeviceId          = ClusterPlaybackProtocol.ClusterDeviceOf(encoder, input.Devices) ?? "cpu",
                    Usable            = Offers(encoder, test),
                    // Why a GPU vendor's encoder is not offered (the cluster dashboard says it); omitted otherwise.
                    Error             = PlaybackEncoders.RequiresSelfTest(encoder) && test != null && !Offers(encoder, test) ? test.Error ?? "its forced keyframes did not land" : null,
                    // Its HDR self-test passed too (kept under its signature id + "|hdr10").
                    Hdr10             = PlaybackEncoders.IsHevc(encoder) && Offers(encoder, test)
                                        && tests.TryGetValue(signature.Id + PlaybackEncoderRegistry.HdrTestSuffix, out var hdr) && hdr is { Usable: true, ForcedIdrReliable: true },
                    ForcedIdrReliable = test is { Usable: true, ForcedIdrReliable: true },
                    InitStable        = test is { Usable: true, InitStable: true },
                    CodecString       = test?.Codec,
                    // Not tested (yet, or the budget ran out): a failure that may pass next time.
                    Transient         = test == null || test.Transient,
                    TestedAt          = test == null ? default : WholeSeconds(test.TestedAt),
                    Speeds            = SeedsOf(input.Speeds, signature.Id),
                });
            }
        }

        if (input.ToneMappers is { } mappers)
        {
            advert.DolbyVision = mappers.DolbyVision;
            foreach (var mapper in mappers.Mappers)
                advert.ToneMappers.Add(new NodePlaybackToneMapper
                {
                    Mapper           = ToneMappers.Name(mapper.Mapper),
                    SoftwareFrames   = mapper.SoftwareFrames,
                    HardwareEncoders = mapper.HardwareEncoders.ToList(),
                    Hlg              = mapper.Hlg,
                });
        }

        foreach (var device in input.Devices ?? [])
        {
            if (device == null || string.IsNullOrEmpty(device.DeviceId) || device.DeviceId == "music") continue;
            if (advert.Devices.Any(d => d.DeviceId == device.DeviceId)) continue;
            advert.Devices.Add(new NodePlaybackDevice
            {
                DeviceId       = device.DeviceId,
                MaxConcurrency = ClusterCapacityPolicy.PlaybackDeviceCapacity(device, input.Config.PlaybackDevices),
                MaxSessions    = ClusterCapacityPolicy.PlaybackSessionLimit(input.Config.PlaybackDevices, device.DeviceId),
            });
        }
        // The encoders' devices count even when hardware detection has not reported them (yet).
        foreach (var deviceId in advert.Encoders.Select(e => e.DeviceId).Distinct(StringComparer.Ordinal))
        {
            if (advert.Devices.Any(d => d.DeviceId == deviceId)) continue;
            var device = new HardwareDevice { DeviceId = deviceId };
            advert.Devices.Add(new NodePlaybackDevice
            {
                DeviceId       = deviceId,
                MaxConcurrency = ClusterCapacityPolicy.PlaybackDeviceCapacity(device, input.Config.PlaybackDevices),
                MaxSessions    = ClusterCapacityPolicy.PlaybackSessionLimit(input.Config.PlaybackDevices, deviceId),
            });
        }
        var encoderDevices = advert.Encoders.Select(e => e.DeviceId).ToHashSet(StringComparer.Ordinal);
        advert.MaxConcurrentChunks = advert.Devices.Where(d => encoderDevices.Contains(d.DeviceId)).Sum(d => d.MaxConcurrency);
        return advert;
    }

    /// <summary>
    ///     <paramref name="value"/> as UTC, truncated to whole seconds. The master receives the advertisement both
    ///     through the heartbeat reply (MVC's converter writes milliseconds) and through the handshake body (the discovery
    ///     serializer writes 100 ns ticks); whole seconds read back identically from either, so an unchanged advertisement never
    ///     looks new on the master (placement exclusions, the directory's log lines).
    /// </summary>
    /// <param name="value"> A time stamp. </param>
    public static DateTime WholeSeconds(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    /// <summary> The plain synthetic benchmark seeds of <paramref name="signatureId"/>: rung class → speed. </summary>
    private static Dictionary<string, double> SeedsOf(IReadOnlyDictionary<string, SpeedEntry>? speeds, string signatureId)
    {
        var seeds = new Dictionary<string, double>(StringComparer.Ordinal);
        if (speeds == null) return seeds;
        var prefix = signatureId + "|synthetic|";
        foreach (var (key, entry) in speeds)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || !key.EndsWith("|plain", StringComparison.Ordinal)) continue;
            var rungClass = key[prefix.Length..^"|plain".Length];
            if (rungClass.Length == 0 || entry is not { Speed: > 0 } || !double.IsFinite(entry.Speed)) continue;
            seeds[rungClass] = Math.Round(entry.Speed, 3);
        }
        return seeds;
    }
}
