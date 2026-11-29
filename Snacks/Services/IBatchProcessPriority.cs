using System.Diagnostics;

namespace Snacks.Services;

/// <summary>
///     Transcoder-side hook for the priority of batch encodes: the transcoder hands every batch ffmpeg process it starts to
///     <see cref="Track"/> and disposes the returned scope when the process has exited. The optional media server uses it to
///     run batch encodes at a lower priority while playback is active (playback ffmpeg above batch ffmpeg),
///     and back at the normal one when playback ends. It changes when the operating system schedules the process, never
///     what the process writes.
/// </summary>
/// <remarks>
///     Owned by the transcoder so it has no dependency on the media server. The default
///     <see cref="NullBatchProcessPriority"/> does nothing at all (no system call, no log line); the media server replaces
///     the registration. Implementations never throw and never block.
/// </remarks>
public interface IBatchProcessPriority
{
    /// <summary> Starts tracking a batch ffmpeg process that has just started. </summary>
    /// <param name="process"> The started process. </param>
    /// <returns> A scope the transcoder disposes once the process has exited. </returns>
    IDisposable Track(Process process);
}

/// <summary> Default <see cref="IBatchProcessPriority"/> for installs without playback: batch encodes keep their priority. </summary>
public sealed class NullBatchProcessPriority : IBatchProcessPriority
{
    /// <summary> The shared instance. </summary>
    public static NullBatchProcessPriority Instance { get; } = new();

    /// <inheritdoc/>
    public IDisposable Track(Process process) => Scope.Instance;

    private sealed class Scope : IDisposable
    {
        public static readonly Scope Instance = new();

        public void Dispose() { }
    }
}
