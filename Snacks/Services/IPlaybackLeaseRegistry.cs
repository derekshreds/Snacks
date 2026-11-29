namespace Snacks.Services;

/// <summary>
///     Transcoder-side view of files that are currently being played. Before the transcoder
///     swaps or deletes a source it asks this registry whether a playback lease holds the path
///     and, if so, defers the placement for a bounded time. When the wait times out it proceeds
///     anyway; the lease holder (the optional media server) then ends the affected sessions
///     with <c>source_changed</c>.
/// </summary>
/// <remarks>
///     Owned by the transcoder so it has no dependency on the media server. The default
///     <see cref="NullPlaybackLeaseRegistry"/> never reports a lease; the media server replaces
///     the registration with its own lease table. Paths are passed exactly as the transcoder
///     knows them; implementations normalize them (case/Unicode) before comparing.
/// </remarks>
public interface IPlaybackLeaseRegistry
{
    /// <summary> Whether any active playback lease currently holds <paramref name="path"/>. </summary>
    /// <param name="path"> The file the transcoder is about to replace or delete. </param>
    bool IsLeased(string path);

    /// <summary>
    ///     Waits until no lease holds <paramref name="path"/> or <paramref name="timeout"/> elapses.
    ///     Completes immediately with <see langword="true"/> when the path is not leased. An
    ///     implementation may wait less than <paramref name="timeout"/> (the media server bounds it
    ///     by its own setting); it never waits longer.
    /// </summary>
    /// <param name="path"> The file the transcoder is about to replace or delete. </param>
    /// <param name="timeout"> Upper bound on the wait; the transcoder proceeds afterwards either way. </param>
    /// <param name="cancellationToken"> Cancels the wait (for example on shutdown or job cancel). </param>
    /// <returns>
    ///     <see langword="true"/> when the path was (or became) free; <see langword="false"/> when the
    ///     wait timed out with a lease still held — the caller proceeds and the lease holder is
    ///     expected to end its sessions with <c>source_changed</c>.
    /// </returns>
    Task<bool> WaitForReleaseAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Takes a lease on one version of a file — <paramref name="path"/> with its
    ///     <paramref name="size"/> and <paramref name="mtime"/> (UTC ticks) as the reader saw them —
    ///     for as long as a playback reads it. Several leases may hold the same path; it stays leased
    ///     until every one is disposed. Disposing a lease twice is harmless.
    /// </summary>
    /// <param name="path"> The source file being read. </param>
    /// <param name="size"> Its size in bytes. </param>
    /// <param name="mtime"> Its last-write time (UTC ticks). </param>
    /// <returns> The lease; dispose it when the playback stops reading the file. </returns>
    IDisposable Acquire(string path, long size, long mtime);
}

/// <summary> Bounds the transcoder applies to playback-lease waits. </summary>
public static class PlaybackLeaseWait
{
    /// <summary>
    ///     The longest the transcoder ever defers a replace or delete for a playback. The media server
    ///     shortens it with its own setting (default 120 s); this ceiling only guarantees that no
    ///     registry can stall a transcode indefinitely.
    /// </summary>
    public static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(30);
}

/// <summary>
///     Default <see cref="IPlaybackLeaseRegistry"/> for installs without playback: nothing is ever
///     leased, so the transcoder never waits.
/// </summary>
public sealed class NullPlaybackLeaseRegistry : IPlaybackLeaseRegistry
{
    /// <inheritdoc/>
    public bool IsLeased(string path) => false;

    /// <inheritdoc/>
    public Task<bool> WaitForReleaseAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    /// <inheritdoc/>
    public IDisposable Acquire(string path, long size, long mtime) => NoLease.Instance;

    /// <summary> The lease of a registry that tracks nothing. </summary>
    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();

        public void Dispose() { }
    }
}
