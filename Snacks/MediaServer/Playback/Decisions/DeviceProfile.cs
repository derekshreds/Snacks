using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Playback.Decisions;

/******************************************************************
 *  Wire shape (POST /playback/sessions "profile")
 ******************************************************************/

/// <summary> The <c>profile</c> member of a session request, exactly as the client sends it. </summary>
public sealed record DeviceProfileRequest
{
    /// <summary> What <c>&lt;video src&gt;</c> plays (from <c>canPlayType</c>). </summary>
    public DirectPlayProfileRequest? DirectPlay { get; init; }

    /// <summary> What Media Source Extensions play (from <c>MediaSource.isTypeSupported</c>). </summary>
    public MseProfileRequest? Mse { get; init; }

    /// <summary> HDR formats the display shows (<c>hdr10</c>, <c>hlg</c>, <c>hdr10plus</c>); empty for SDR. </summary>
    public List<string>? Hdr { get; init; }

    /// <summary> Largest decodable width. </summary>
    public int? MaxWidth { get; init; }

    /// <summary> Largest decodable height. </summary>
    public int? MaxHeight { get; init; }

    /// <summary> Output channels (2, 6 or 8). </summary>
    public int? MaxAudioChannels { get; init; }

    /// <summary> Whether <c>HTMLMediaElement.audioTracks</c> exists (Direct Play of a non-default audio track). </summary>
    public bool? AudioTrackSwitching { get; init; }

    /// <summary>
    ///     Dolby Vision profiles (<c>5</c>, <c>7</c>, <c>8</c> …) the device decodes and its display shows as Dolby Vision. Such
    ///     a stream is sent as it is, with its Dolby Vision kept. Absent or empty: Dolby Vision is played from its base layer.
    /// </summary>
    public List<int>? DolbyVision { get; init; }

    /// <summary>
    ///     The codec lists name exactly what the device decodes or passes through (its own decoders, not a browser's
    ///     <c>canPlayType</c> answers), so no browser rule overrides them: AC-3, E-AC-3, DTS and TrueHD play directly where listed.
    /// </summary>
    public bool? ExactCodecs { get; init; }
}

/// <summary> <c>profile.directPlay</c>. </summary>
public sealed record DirectPlayProfileRequest
{
    /// <summary> Containers (<c>mp4</c>, <c>mov</c>, <c>matroska</c>, <c>webm</c>). </summary>
    public List<string>? Containers { get; init; }

    /// <summary> Video codecs (<c>h264</c>, <c>hevc</c>, <c>av1</c>, <c>vp9</c>). </summary>
    public List<string>? VideoCodecs { get; init; }

    /// <summary> Audio codecs (<c>aac</c>, <c>mp3</c>, <c>opus</c>, <c>flac</c>). </summary>
    public List<string>? AudioCodecs { get; init; }
}

/// <summary> <c>profile.mse</c>. </summary>
public sealed record MseProfileRequest
{
    /// <summary> Video codecs with their limits. </summary>
    public List<MseVideoCodecRequest>? VideoCodecs { get; init; }

    /// <summary> Audio codecs. </summary>
    public List<string>? AudioCodecs { get; init; }
}

/// <summary> One <c>profile.mse.videoCodecs</c> entry. </summary>
public sealed record MseVideoCodecRequest
{
    /// <summary> Codec name. </summary>
    public string? Codec { get; init; }

    /// <summary> H.264: highest <c>level_idc</c> (52 = 5.2). </summary>
    public int? MaxLevel { get; init; }

    /// <summary> HEVC/AV1/VP9: highest bit depth. </summary>
    public int? MaxBitDepth { get; init; }
}

/******************************************************************
 *  Validated profile
 ******************************************************************/

/// <summary> MSE limits of one video codec. </summary>
/// <param name="Codec"> Codec name. </param>
/// <param name="MaxLevel"> Highest level (H.264 <c>level_idc</c>), null = unknown. </param>
/// <param name="MaxBitDepth"> Highest bit depth (8 when unknown). </param>
public sealed record MseVideoCodec(string Codec, int? MaxLevel, int MaxBitDepth);

/// <summary>
///     A validated, bounded device profile. Names are lower-case <c>[a-z0-9]{1,16}</c>; lists hold at most
///     <see cref="MaxListLength"/> entries; numbers are range-checked; missing members take conservative defaults.
/// </summary>
public sealed partial record DeviceProfile
{
    /// <summary> Most entries any list may hold. </summary>
    public const int MaxListLength = 16;

    /// <summary> Containers <c>&lt;video src&gt;</c> plays. </summary>
    public required IReadOnlySet<string> DirectPlayContainers { get; init; }

    /// <summary> Video codecs <c>&lt;video src&gt;</c> plays. </summary>
    public required IReadOnlySet<string> DirectPlayVideoCodecs { get; init; }

    /// <summary> Audio codecs <c>&lt;video src&gt;</c> plays with sound. </summary>
    public required IReadOnlySet<string> DirectPlayAudioCodecs { get; init; }

    /// <summary> MSE video codecs by name. </summary>
    public required IReadOnlyDictionary<string, MseVideoCodec> MseVideoCodecs { get; init; }

    /// <summary> MSE audio codecs. </summary>
    public required IReadOnlySet<string> MseAudioCodecs { get; init; }

    /// <summary> HDR formats the display shows. </summary>
    public required IReadOnlySet<string> Hdr { get; init; }

    /// <summary> Largest decodable width. </summary>
    public int MaxWidth { get; init; } = 1920;

    /// <summary> Largest decodable height. </summary>
    public int MaxHeight { get; init; } = 1080;

    /// <summary> Output channels. </summary>
    public int MaxAudioChannels { get; init; } = 2;

    /// <summary> Whether a non-default audio track can be selected during Direct Play. </summary>
    public bool AudioTrackSwitching { get; init; }

    /// <summary> Dolby Vision profiles the device decodes and shows as Dolby Vision (empty: none). </summary>
    public IReadOnlySet<int> DolbyVisionProfiles { get; init; } = new HashSet<int>();

    /// <summary> Whether the codec lists are exactly what the device plays (see <see cref="DeviceProfileRequest.ExactCodecs"/>). </summary>
    public bool ExactCodecs { get; init; }

    /// <summary> Highest Dolby Vision profile number a request may name. </summary>
    public const int MaxDolbyVisionProfile = 20;

    /// <summary>
    ///     Validates and normalizes <paramref name="request"/>. Returns the profile, or <see langword="null"/> with one
    ///     human-readable error per offending member (the caller answers <c>400 bad_request</c>).
    /// </summary>
    /// <param name="request"> The client's profile. </param>
    /// <param name="errors"> Problems, empty on success. </param>
    public static DeviceProfile? Normalize(DeviceProfileRequest? request, out IReadOnlyList<string> errors)
    {
        var problems = new List<string>();
        errors = problems;
        if (request == null)
        {
            problems.Add("profile is required.");
            return null;
        }

        var containers  = Names(request.DirectPlay?.Containers, "profile.directPlay.containers", problems);
        var videoCodecs = Names(request.DirectPlay?.VideoCodecs, "profile.directPlay.videoCodecs", problems);
        var audioCodecs = Names(request.DirectPlay?.AudioCodecs, "profile.directPlay.audioCodecs", problems);
        var mseAudio    = Names(request.Mse?.AudioCodecs, "profile.mse.audioCodecs", problems);
        var hdr         = Names(request.Hdr, "profile.hdr", problems);

        var mseVideo = new Dictionary<string, MseVideoCodec>(StringComparer.Ordinal);
        var entries  = request.Mse?.VideoCodecs ?? [];
        if (entries.Count > MaxListLength) problems.Add($"profile.mse.videoCodecs may hold at most {MaxListLength} entries.");
        foreach (var entry in entries.Take(MaxListLength))
        {
            var name = entry?.Codec?.Trim().ToLowerInvariant();
            if (name == null || !NameGrammar().IsMatch(name)) { problems.Add("profile.mse.videoCodecs[].codec must be a codec name."); continue; }
            if (entry!.MaxLevel is { } level && (level < 1 || level > 99)) { problems.Add("profile.mse.videoCodecs[].maxLevel must be between 1 and 99."); continue; }
            if (entry.MaxBitDepth is { } depth && (depth < 8 || depth > 16)) { problems.Add("profile.mse.videoCodecs[].maxBitDepth must be between 8 and 16."); continue; }
            mseVideo.TryAdd(name, new MseVideoCodec(name, entry.MaxLevel, entry.MaxBitDepth ?? 8));
        }

        var maxWidth  = Range(request.MaxWidth, 1920, 16, 16_384, "profile.maxWidth", problems);
        var maxHeight = Range(request.MaxHeight, 1080, 16, 16_384, "profile.maxHeight", problems);
        var channels  = Range(request.MaxAudioChannels, 2, 1, 32, "profile.maxAudioChannels", problems);
        var dolbyVision = new HashSet<int>();
        if (request.DolbyVision is { } dvProfiles)
        {
            if (dvProfiles.Count > MaxListLength) problems.Add($"profile.dolbyVision may hold at most {MaxListLength} entries.");
            else if (dvProfiles.Any(p => p < 0 || p > MaxDolbyVisionProfile)) problems.Add($"profile.dolbyVision entries must be between 0 and {MaxDolbyVisionProfile}.");
            else dolbyVision.UnionWith(dvProfiles);
        }
        if (problems.Count > 0) return null;

        return new DeviceProfile
        {
            DirectPlayContainers  = containers,
            DirectPlayVideoCodecs = videoCodecs,
            DirectPlayAudioCodecs = audioCodecs,
            MseVideoCodecs        = mseVideo,
            MseAudioCodecs        = mseAudio,
            Hdr                   = hdr,
            MaxWidth              = maxWidth,
            MaxHeight             = maxHeight,
            MaxAudioChannels      = channels,
            AudioTrackSwitching   = request.AudioTrackSwitching == true,
            DolbyVisionProfiles   = dolbyVision,
            ExactCodecs           = request.ExactCodecs == true,
        };
    }

    private static HashSet<string> Names(List<string>? values, string member, List<string> problems)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (values == null) return set;
        if (values.Count > MaxListLength)
        {
            problems.Add($"{member} may hold at most {MaxListLength} entries.");
            return set;
        }
        foreach (var value in values)
        {
            var name = value?.Trim().ToLowerInvariant();
            if (name == null || !NameGrammar().IsMatch(name))
            {
                problems.Add($"{member} entries must be lower-case names of 1–16 letters or digits.");
                return set;
            }
            set.Add(name);
        }
        return set;
    }

    private static int Range(int? value, int fallback, int min, int max, string member, List<string> problems)
    {
        if (value == null) return fallback;
        if (value < min || value > max)
        {
            problems.Add($"{member} must be between {min} and {max}.");
            return fallback;
        }
        return value.Value;
    }

    [GeneratedRegex("^[a-z0-9]{1,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex NameGrammar();
}
