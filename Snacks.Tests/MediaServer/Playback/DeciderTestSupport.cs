using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary> Device profile, capabilities and sources shared by the pure decider, ladder, admission and session-rule tables. </summary>
internal static class DeciderTestSupport
{
    /// <summary> An Electron-like client without Direct Play: H.264 (level 5.2) and HEVC through MSE, AAC, stereo. </summary>
    public static DeviceProfile Profile()
        => DeviceProfile.Normalize(new DeviceProfileRequest
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = [], VideoCodecs = [], AudioCodecs = [] },
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 10 }], AudioCodecs = ["aac"] },
            Hdr = [], MaxWidth = 7680, MaxHeight = 4320, MaxAudioChannels = 2, AudioTrackSwitching = true,
        }, out _)!;

    /// <summary> This Mac: VideoToolbox H.264 and HEVC. </summary>
    public static readonly PlaybackCapabilities MacHevc = new() { H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, ZscaleToneMap = true };

    /// <summary> An H.264 Matroska file of <paramref name="width"/>×<paramref name="height"/> at <paramref name="bitrate"/> with AC-3 (never direct-played). </summary>
    public static PlaybackSource H264(int width, int height, long bitrate, int level = 51) => new()
    {
        FileId = 1, Container = "matroska", DurationSeconds = 600, Bitrate = bitrate, VideoCodec = "h264", VideoProfile = "High", VideoLevel = level,
        Width = width, Height = height, SarNum = 1, SarDen = 1, BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24,
        Audio = [new StoredAudioStream { Index = 1, Codec = "ac3", Channels = 2, Default = true }],
    };

    /// <summary> <c>orig 720:1280x720@4000k/avc1.64001F …</c>. </summary>
    public static string Ladder(PlaybackDecision decision)
        => string.Join(" ", decision.Variants.Select(v => v.IsOriginal ? "orig"
            : FormattableString.Invariant($"{v.Id}:{v.Width}x{v.Height}@{v.Bitrate / 1000}k/{v.Transcode!.Codec}")));

    /// <summary> The decision for <paramref name="source"/> on <see cref="Profile"/> and <see cref="MacHevc"/> with <paramref name="options"/>. </summary>
    public static PlaybackDecision DecideCopyRate(PlaybackSource source, PlaybackOptions options)
        => PlaybackDecider.Decide(source, Profile(), options, MacHevc);
}
