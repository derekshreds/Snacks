using System.ComponentModel;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary>
///     Reads the picture embedded in an audio file (<c>attached_pic</c>: ID3 APIC, FLAC PICTURE, MP4 <c>covr</c>) with
///     the transcoder's ffmpeg (<c>FFMPEG_PATH</c>, else <c>ffmpeg</c> on the path). The stream is <b>copied</b>
///     (<c>-c:v copy</c>), not re-encoded, so the bytes are exactly the embedded JPEG/PNG — the content key does not
///     depend on the ffmpeg build, and the artwork store validates them like any other input.
///     <list type="bullet">
///         <item>No temporary file: the picture comes back on stdout (<c>image2pipe</c>), at most
///         <see cref="ArtworkLimits.MaxBytes"/> (the process is killed beyond that).</item>
///         <item>Bounded: two extractions at a time, 20 s each; the process is killed on timeout or cancellation (<see cref="MediaProcess"/>).</item>
///         <item>Locked down: <c>-nostdin</c>, input forced through the <c>file:</c> protocol, protocol whitelist
///         <c>file,pipe</c>, arguments passed as a list (no shell).</item>
///         <item>A file without a picture, a failing ffmpeg or a missing binary → <see langword="null"/>.</item>
///     </list>
/// </summary>
public sealed class EmbeddedCoverExtractor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly IPlaybackBinaries _binaries;
    private readonly SemaphoreSlim _slots = new(2, 2);
    private int _missingLogged;

    /// <summary> Creates the extractor. </summary>
    /// <param name="binaries">
    ///     The ffmpeg to run — default <see cref="PlaybackBinaries.Default"/>,
    ///     <c>FFMPEG_PATH</c> (or <c>ffmpeg</c>) like every module spawner.
    /// </param>
    public EmbeddedCoverExtractor(IPlaybackBinaries? binaries = null)
        => _binaries = binaries ?? PlaybackBinaries.Default;

    /// <summary> The embedded picture's original bytes, or <see langword="null"/> when there is none or ffmpeg failed. </summary>
    /// <param name="audioPath"> Absolute path of the audio file. </param>
    /// <param name="cancellationToken"> Cancels the extraction (the process is killed). </param>
    public async Task<byte[]?> ExtractAsync(string audioPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !Path.IsPathFullyQualified(audioPath) || !File.Exists(audioPath)) return null;

        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One MediaProcess run — 20 s, the picture captured up to the artwork limit (more stops the run), stderr
            // read and dropped, the process killed and waited for (5 s) on every way out.
            var output = new CapturedOutput(ArtworkLimits.MaxBytes);
            MediaProcessResult run;
            try
            {
                run = await MediaProcess.RunAsync(new ProcessSpec
                {
                    FileName = _binaries.Ffmpeg,
                    Arguments =
                    [
                        "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                        "-protocol_whitelist", "file,pipe",
                        "-i", "file:" + audioPath,
                        "-map", "0:v:0", "-an", "-sn", "-dn",
                        "-frames:v", "1", "-c:v", "copy",
                        "-f", "image2pipe", "pipe:1",
                    ],
                    RedirectStandardInput = false, Timeout = Timeout, StandardErrorLimit = 4096, ReadOutput = output.ReadAsync,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Win32Exception ex)
            {
                if (Interlocked.Exchange(ref _missingLogged, 1) == 0)
                    Log.Warning("Media server: ffmpeg could not be started for embedded album covers ({Reason}); folder images still work", ex.Message);
                return null;
            }
            switch (run.End)
            {
                case MediaProcessEnd.Cancelled:
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                case MediaProcessEnd.TimedOut:
                    Log.Warning("Media server: reading the embedded cover of {Path} timed out", audioPath);
                    return null;
                case MediaProcessEnd.Stopped:
                    return null;                                       // larger than any accepted artwork
                default:
                    return run.ExitCode == 0 && output.Length > 0 ? output.Bytes : null;
            }
        }
        finally
        {
            _slots.Release();
        }
    }
}
