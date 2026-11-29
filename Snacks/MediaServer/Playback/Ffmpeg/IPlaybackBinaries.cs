namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary>
///     The ffmpeg and ffprobe executables every module spawner runs — one injected seam instead of a path
///     override per options class and direct reads of <see cref="PlaybackBinaries.FfmpegPath"/>. The registered instance is
///     <see cref="PlaybackBinaries.Default"/>, the transcoder's own resolution read at every use; a test hands a service its own.
/// </summary>
public interface IPlaybackBinaries
{
    /// <summary> The ffmpeg executable. </summary>
    string Ffmpeg { get; }

    /// <summary> The ffprobe executable. </summary>
    string Ffprobe { get; }
}
