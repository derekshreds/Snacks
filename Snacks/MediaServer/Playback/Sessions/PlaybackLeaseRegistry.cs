using Snacks.MediaServer.Library.Classification;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Sessions;

/// <summary>
///     The media server's <see cref="IPlaybackLeaseRegistry"/> (replaces the transcoder's no-op in
///     <c>AddMediaPlayback</c>): an in-memory table of the files playbacks read. A playback session holds one lease per open
///     source for its whole life, <c>GET /items/{id}/stream</c> one for the duration of its response (and a music transcode
///     one while it encodes).
///     <list type="bullet">
///         <item>Leases are keyed by (path, size, mtime); the transcoder asks by path only, so any version of a path counts.
///               Paths are compared through <see cref="PathKeys"/> (NFC; case-folded on macOS/Windows).</item>
///         <item>While the media server is off nothing is leased (<see cref="IsLeased"/> is <see langword="false"/> and a
///               wait completes at once), so the transcoder behaves exactly as without the module.</item>
///         <item><see cref="WaitForReleaseAsync"/> is signalled (no polling): it completes the moment the last lease of the
///               path is disposed, or after the shorter of the caller's bound and
///               <see cref="MediaServerSettings.PlaybackLeaseWaitSeconds"/>. On a timeout it raises
///               <see cref="Overridden"/> so the session layer ends the sessions reading the path with
///               <c>source_changed</c>, and the transcoder proceeds.</item>
///         <item>Background readers nobody watches — the keyframe packet scan, the open-GOP probe, subtitle extraction —
///               take <see cref="AcquireReader"/> leases instead: a wait revokes them as it starts (and any taken while it
///               waits), the reader's process is killed and its lease released, so a replace or delete with nothing playing
///               proceeds at once instead of after the whole bound with ffprobe still reading the file.</item>
///     </list>
/// </summary>
public sealed class PlaybackLeaseRegistry : IPlaybackLeaseRegistry
{
    private readonly MediaServerSettingsStore _settings;
    private readonly MediaServerFeature       _feature;
    private readonly object                   _sync    = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int>   _waits   = new(StringComparer.Ordinal);   // transcoder waits in progress per path

    /// <summary> Creates the registry. </summary>
    /// <param name="settings"> Media server settings (the wait bound). </param>
    /// <param name="feature"> The media server switch (nothing is leased while it is off). </param>
    public PlaybackLeaseRegistry(MediaServerSettingsStore settings, MediaServerFeature feature)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(feature);
        _settings = settings;
        _feature  = feature;
    }

    /// <summary>
    ///     Raised (on the waiting transcoder's thread, outside the registry's lock) with the normalized path key when a
    ///     replace or delete stopped waiting for a lease that is still held. Handlers must not block.
    /// </summary>
    public event Action<string>? Overridden;

    /// <summary> Paths currently leased (diagnostics, tests). </summary>
    internal int LeasedPaths
    {
        get { lock (_sync) return _entries.Count; }
    }

    /// <summary>
    ///     How long a timed-out wait still gives the sessions it ends to let go of the file (their ffmpeg killed) before
    ///     the transcoder proceeds: on Windows a file another process has open cannot be moved.
    /// </summary>
    public TimeSpan OverrideGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     The comparison key of <paramref name="path"/> (what <see cref="Overridden"/> reports). Never throws: a path that
    ///     cannot be normalized (an unpaired UTF-16 surrogate, which NTFS allows) is compared as it is.
    /// </summary>
    /// <param name="path"> A file path. </param>
    public static string KeyOf(string path)
    {
        try
        {
            return PathKeys.Create(path);
        }
        catch (ArgumentException)
        {
            return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? path.ToUpperInvariant() : path;
        }
    }

    /******************************************************************
     *  IPlaybackLeaseRegistry
     ******************************************************************/

    /// <inheritdoc/>
    /// <remarks> Never throws (the transcoder calls it outside any guard). </remarks>
    public bool IsLeased(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !_feature.IsEnabled) return false;
            var key = KeyOf(path);
            lock (_sync) return _entries.ContainsKey(key);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning(ex, "Media server: checking a playback lease failed; the transcoder proceeds");
            return false;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    ///     Never throws except for <paramref name="cancellationToken"/>. A lease taken on the path while the transcoder
    ///     waits (a new session started meanwhile) keeps it waiting, within the same bound. When the bound
    ///     passes, <see cref="Overridden"/> ends the sessions and the wait gives their processes up to
    ///     <see cref="OverrideGrace"/> to let go of the file before it returns.
    /// </remarks>
    public async Task<bool> WaitForReleaseAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        string key;
        try
        {
            if (string.IsNullOrEmpty(path) || !_feature.IsEnabled) return true;
            key = KeyOf(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning(ex, "Media server: checking a playback lease failed; the transcoder proceeds");
            return true;
        }

        // Background readers yield at once (and readers starting while this waits are revoked as they start): only
        // playbacks hold the transcoder for the bound.
        List<CancellationTokenSource> readers;
        lock (_sync)
        {
            _waits[key] = _waits.TryGetValue(key, out var waiting) ? waiting + 1 : 1;
            readers = _entries.TryGetValue(key, out var held) ? held.Leases.Where(l => l.Revoke != null).Select(l => l.Revoke!).ToList() : [];
        }
        try
        {
            foreach (var reader in readers) Revoke(reader);
            return await WaitCoreAsync(path, key, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_waits.TryGetValue(key, out var waiting) && waiting > 1) _waits[key] = waiting - 1;
                else _waits.Remove(key);
            }
        }
    }

    /// <summary> The bounded, signalled wait of <see cref="WaitForReleaseAsync"/> (readers already revoked). </summary>
    private async Task<bool> WaitCoreAsync(string path, string key, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var bound = TimeSpan.FromSeconds(Math.Max(0, _settings.Current.PlaybackLeaseWaitSeconds));
        if (timeout < bound) bound = timeout;
        var deadline = DateTime.UtcNow + bound;
        while (true)
        {
            Task released;
            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out var entry)) return true;
                released = entry.Released.Task;
            }
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) break;
            using var delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var finished = await Task.WhenAny(released, Task.Delay(left, delay.Token)).ConfigureAwait(false);
            delay.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (finished != released) break;
            // Released — unless a new lease took the path meanwhile: then wait for that one too (same bound).
        }

        Task stillHeld;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry)) return true;
            stillHeld = entry.Released.Task;
        }
        Log.Information("Media server: a transcoder replace/delete of {Path} stopped waiting for playback after {Seconds} s; its sessions end",
                        path, (int)bound.TotalSeconds);
        var handlers = Overridden;
        if (handlers != null)
        {
            foreach (var handler in handlers.GetInvocationList().Cast<Action<string>>())
            {
                try { handler(key); }
                catch (Exception ex) { Log.Warning(ex, "Media server: a lease-override subscriber threw"); }
            }
        }
        // The ended sessions close their stream sets (ffmpeg killed) and then release their leases: give them a moment.
        try
        {
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(stillHeld, Task.Delay(OverrideGrace, grace.Token)).ConfigureAwait(false);
            grace.Cancel();
        }
        catch (OperationCanceledException) { /* the caller's cancellation: return as timed out */ }
        return false;
    }

    /// <inheritdoc/>
    public IDisposable Acquire(string path, long size, long mtime)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var key = KeyOf(path);
        var lease = new Lease(this, key, size, mtime);
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry();
            entry.Leases.Add(lease);
        }
        return lease;
    }

    /// <summary>
    ///     Takes a lease for a background reader that yields to the transcoder (a keyframe packet scan, the open-GOP probe,
    ///     a subtitle extraction): it holds the path like <see cref="Acquire"/>, but the moment a replace or delete starts
    ///     waiting for the path — or at once when one already waits — <see cref="ReaderLease.Token"/> is cancelled. The
    ///     reader then kills its process and disposes the lease (after the process is gone, so on Windows the file is free
    ///     when the wait returns).
    /// </summary>
    /// <param name="path"> The file the reader reads. </param>
    /// <param name="size"> Its size. </param>
    /// <param name="mtime"> Its last-write time (UTC ticks). </param>
    /// <param name="cancellationToken"> The reader's own cancellation, linked into <see cref="ReaderLease.Token"/>. </param>
    public ReaderLease AcquireReader(string path, long size, long mtime, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var key    = KeyOf(path);
        var revoke = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lease  = new Lease(this, key, size, mtime, revoke);
        bool waited;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry();
            entry.Leases.Add(lease);
            waited = _waits.ContainsKey(key);
        }
        if (waited) Revoke(revoke);
        return new ReaderLease(lease, revoke);
    }

    private static void Revoke(CancellationTokenSource reader)
    {
        try { reader.Cancel(); }
        catch (ObjectDisposedException) { /* the reader finished meanwhile */ }
        catch (AggregateException ex) { Log.Warning(ex, "Media server: stopping a background reader threw"); }
    }

    /// <summary> Every lease on <paramref name="path"/> (tests, diagnostics): (size, mtime) per lease. </summary>
    /// <param name="path"> A file path. </param>
    internal IReadOnlyList<(long Size, long Mtime)> LeasesOf(string path)
    {
        var key = KeyOf(path);
        lock (_sync) return _entries.TryGetValue(key, out var entry) ? entry.Leases.Select(l => (l.Size, l.Mtime)).ToList() : [];
    }

    /// <summary> How many of the leases on <paramref name="path"/> are background readers' (revocable; tests, diagnostics). </summary>
    /// <param name="path"> A file path. </param>
    internal int ReadersOf(string path)
    {
        var key = KeyOf(path);
        lock (_sync) return _entries.TryGetValue(key, out var entry) ? entry.Leases.Count(l => l.Revoke != null) : 0;
    }

    private void Release(Lease lease)
    {
        TaskCompletionSource? released = null;
        lock (_sync)
        {
            if (!_entries.TryGetValue(lease.Key, out var entry) || !entry.Leases.Remove(lease)) return;
            if (entry.Leases.Count == 0)
            {
                _entries.Remove(lease.Key);
                released = entry.Released;
            }
        }
        released?.TrySetResult();
    }

    /******************************************************************
     *  Types
     ******************************************************************/

    private sealed class Entry
    {
        public List<Lease> Leases { get; } = new();

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(PlaybackLeaseRegistry owner, string key, long size, long mtime, CancellationTokenSource? revoke = null) : IDisposable
    {
        private int _disposed;

        public string Key { get; } = key;

        /// <summary> A background reader's revocation (see <see cref="AcquireReader"/>); null for a playback's lease. </summary>
        public CancellationTokenSource? Revoke { get; } = revoke;

        public long Size { get; } = size;

        public long Mtime { get; } = mtime;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(this);
        }
    }
}

/// <summary>
///     A background reader's lease (<see cref="PlaybackLeaseRegistry.AcquireReader"/>): read under <see cref="Token"/>, and
///     dispose the lease once the reading process is gone.
/// </summary>
public sealed class ReaderLease : IDisposable
{
    private readonly IDisposable             _lease;
    private readonly CancellationTokenSource _revoke;
    private int _disposed;

    internal ReaderLease(IDisposable lease, CancellationTokenSource revoke)
    {
        _lease  = lease;
        _revoke = revoke;
        Token   = revoke.Token;
    }

    /// <summary> Cancelled when a transcoder replace or delete of the file starts waiting (or by the reader's own token). </summary>
    public CancellationToken Token { get; }

    /// <summary> Releases the lease. </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lease.Dispose();
        _revoke.Dispose();
    }
}
