using System.Collections.Concurrent;
using System.Threading.Channels;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Playback.Keyframes;

/// <summary> A file a keyframe index is wanted for. </summary>
/// <param name="Version"> The file version (id, size, mtime) the index is keyed by. </param>
/// <param name="Path"> Absolute path, resolved from a <c>LibraryFile</c> row the caller may play. </param>
/// <param name="Container"> Probed container short name (<c>matroska</c>, <c>webm</c>, <c>mp4</c>, <c>mov</c> …). </param>
/// <param name="VideoCodec"> Probed video codec (decides whether an open-GOP probe is worth it). </param>
/// <param name="AudioStreams">
///     Audio streams (ffprobe indexes) a packet scan of the file also tallies (AAC tracks a session would copy
///     whose bitrate the probe did not report); <see langword="null"/> = none.
/// </param>
public sealed record KeyframeSource(SourceVersion Version, string Path, string? Container, string? VideoCodec = null, IReadOnlyList<int>? AudioStreams = null);

/// <summary> Tunables of <see cref="KeyframeIndexService"/>. </summary>
public sealed class KeyframeIndexOptions
{
    /// <summary> Time budget of one full packet scan (I/O-bound, the whole file is read). </summary>
    public TimeSpan PacketScanBudget { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> Window of the open-GOP head probe (an ffprobe <c>-read_intervals</c> spec). </summary>
    public string OpenGopProbeInterval { get; set; } = "%+30";

    /// <summary> Time budget of the open-GOP head probe. </summary>
    public TimeSpan OpenGopProbeBudget { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary> Indexes kept in memory. </summary>
    public int MemoryEntries { get; set; } = 256;

    /// <summary> Background packet scans waiting at most (more are dropped and retried on the next request). </summary>
    public int ScanQueueCapacity { get; set; } = 64;

    /// <summary> Container reads and open-GOP probes running at once (session creates beyond wait for a slot). </summary>
    public int MaxConcurrentBuilds { get; set; } = 2;

    /// <summary> Builds in flight (running or waiting) at most; a create for yet another file answers <c>503 capacity</c>. </summary>
    public int MaxPendingBuilds { get; set; } = 16;

    /// <summary>
    ///     Packet scans reading files at once: the background queue's and the video-byte scans Direct Stream sessions
    ///     start (<see cref="KeyframeIndexService.VideoBytesAsync"/>); more wait for a slot (each reads a whole file).
    /// </summary>
    public int MaxConcurrentScans { get; set; } = 2;

    /// <summary>
    ///     How long a file version whose packet scan failed or ran out of its budget is not scanned again for a Direct Stream
    ///     session's video bytes (a remux larger than the budget allows would otherwise be read in full at every play).
    /// </summary>
    public TimeSpan ScanRetryAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    ///     The read rate a video-byte wait assumes before any scan of a large file was measured (bytes per second). A
    ///     session does not wait for a scan the measured (or this) rate cannot finish within its wait.
    /// </summary>
    public double AssumedScanBytesPerSecond { get; set; } = 1_000_000_000;

    /// <summary> Smallest file whose completed scan updates the measured read rate (smaller ones measure ffprobe's start-up). </summary>
    public long ScanRateSampleMinBytes { get; set; } = 256L << 20;

    /// <summary> Overrides the metadata directory (tests). </summary>
    internal string? MetadataPathOverride { get; set; }

    /// <summary>
    ///     How much of the file a full packet scan may leave unread after its last packet and still be the file's
    ///     index — this fraction of the file, or, when that is more, <see cref="KeyframeIndexService.TrailingIndexBytesPerPacket"/>
    ///     per packet read plus <see cref="ScanEndSlackBytes"/> (a trailing index: an AVI <c>idx1</c>, Matroska Cues). A scan a
    ///     read error cut short stops well before; a video that ends before its audio does not count (every stream's packets do).
    /// </summary>
    public double ScanEndSlackFraction { get; set; } = 0.01;

    /// <summary>
    ///     Bytes a full scan may leave unread after its last packet besides a trailing index (an MPEG-TS packet's
    ///     position is where its PES starts, the last PES of a stream may be cut by the end of the file); see
    ///     <see cref="ScanEndSlackFraction"/>.
    /// </summary>
    public long ScanEndSlackBytes { get; set; } = 64 << 10;
}

/// <summary> Too many keyframe indexes are being built right now (session create answers <c>503 capacity</c>). </summary>
public sealed class KeyframeIndexBusyException : Exception
{
    /// <summary> Creates the exception. </summary>
    public KeyframeIndexBusyException() : base("Too many keyframe indexes are being built.") { }
}

/// <summary>
///     Builds, caches and persists keyframe indexes: the container index (Matroska Cues, MP4 sample
///     tables) synchronously — milliseconds — and, when that is missing or unusable (no Cues, fragmented MP4, MPEG-TS,
///     AVI …), an ffprobe packet scan in the background with a time budget. Until a scan finishes, <see cref="GetAsync"/>
///     returns <see langword="null"/> and sessions use the fixed transcode-only plan.
/// </summary>
/// <remarks>
///     Open GOP: a container index has no clean/lead facts. For codecs that use open GOPs (HEVC; H.264 rarely) a cheap
///     head probe (the first <see cref="KeyframeIndexOptions.OpenGopProbeInterval"/> of packets) decides
///     <see cref="KeyframeIndex.OpenGop"/>; an open-GOP file then gets a background packet scan whose per-keyframe leads
///     let the planner apply its open-GOP boundary adjustment. Until then plans use the CRA boundaries (a non-fatal
///     125 ms hole on copy↔transcode switches).
/// </remarks>
public sealed class KeyframeIndexService : IDisposable
{
    private readonly KeyframeIndexOptions _options;
    private readonly Func<string> _metadataPath;
    private readonly ILogger<KeyframeIndexService>? _logger;
    private readonly ConcurrentDictionary<SourceVersion, KeyframeIndex> _memory = new();
    private readonly ConcurrentQueue<SourceVersion> _memoryOrder = new();
    private readonly SharedFlights<SourceVersion, KeyframeIndex?> _builds = new();
    private readonly SharedFlights<SourceVersion, KeyframeIndex?> _scans = new();
    private readonly ConcurrentDictionary<SourceVersion, DateTime> _scanFailures = new();
    private readonly ConcurrentDictionary<SourceVersion, (DateTime At, string Reason)> _endedEarly = new();
    private readonly ConcurrentDictionary<SourceVersion, DateTime> _scanStarted = new();
    private double _scanBytesPerSecond;
    private readonly SemaphoreSlim _buildSlots;
    private readonly SemaphoreSlim _scanSlots;
    private readonly Channel<KeyframeSource> _queue;
    private readonly CancellationTokenSource _stopping = new();
    private readonly PlaybackLeaseRegistry? _leases;
    private readonly MediaServerFeature? _feature;
    private CancellationTokenSource _lifetime;
    private readonly Task _worker;
    private readonly IPlaybackBinaries _binaries;

    /// <summary> Creates the service over the media server's metadata path. </summary>
    /// <param name="paths"> Media server paths. </param>
    /// <param name="settings"> Media server settings (metadata path). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="feature"> The media server switch: turning it off stops every scan and build. </param>
    /// <param name="leases"> Source leases (a reader lease while a scan or probe reads a file: a transcoder replace stops it). </param>
    /// <param name="binaries"> The ffprobe scans run (default <see cref="PlaybackBinaries.Default"/>). </param>
    public KeyframeIndexService(MediaServerPaths paths, MediaServerSettingsStore settings, KeyframeIndexOptions options, ILogger<KeyframeIndexService> logger,
                                MediaServerFeature? feature = null, PlaybackLeaseRegistry? leases = null, IPlaybackBinaries? binaries = null)
        : this(options, () => options.MetadataPathOverride ?? paths.ResolveMetadataPath(settings.Current), logger, leases, feature, binaries) { }

    /// <summary> Test constructor. </summary>
    /// <param name="options"> Tunables (set <see cref="KeyframeIndexOptions.MetadataPathOverride"/>). </param>
    /// <param name="metadataPath"> Resolves the metadata directory. </param>
    /// <param name="logger"> Optional logger. </param>
    /// <param name="leases"> Optional source leases. </param>
    /// <param name="feature"> Optional media server switch. </param>
    /// <param name="binaries"> The ffprobe to run (default <see cref="PlaybackBinaries.Default"/>). </param>
    internal KeyframeIndexService(KeyframeIndexOptions options, Func<string> metadataPath, ILogger<KeyframeIndexService>? logger = null,
                                  PlaybackLeaseRegistry? leases = null, MediaServerFeature? feature = null, IPlaybackBinaries? binaries = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metadataPath);
        _binaries     = binaries ?? PlaybackBinaries.Default;
        _options      = options;
        _metadataPath = metadataPath;
        _logger       = logger;
        _leases       = leases;
        _feature      = feature;
        _buildSlots   = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentBuilds));
        _scanSlots    = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentScans));
        _lifetime     = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _queue        = Channel.CreateBounded<KeyframeSource>(new BoundedChannelOptions(Math.Max(1, options.ScanQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true,
        });
        if (feature != null) feature.StateChanged += OnFeatureStateChanged;
        _worker = Task.Run(RunQueueAsync);
    }

    /// <summary> Cancels everything running for the current media-server lifetime (scans, builds, queued scans). </summary>
    private CancellationToken Lifetime => Volatile.Read(ref _lifetime).Token;

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        if (e.Current == MediaServerState.On) return;
        // Module off: the running scan's ffprobe is killed, queued scans are dropped, builds stop.
        var old = Interlocked.Exchange(ref _lifetime, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
        try { old.Cancel(); } catch (ObjectDisposedException) { /* disposed */ }
        while (_queue.Reader.TryRead(out _)) { }
    }

    /// <summary> Keyframe indexes being built now (diagnostics, tests). </summary>
    internal int BuildsInFlight => _builds.Count;

    /// <summary> Packet scans running or waiting for a slot now (diagnostics, tests). </summary>
    internal int ScansInFlight => _scans.Count;

    private string Ffprobe => _binaries.Ffprobe;

    private KeyframeIndexStore Store => new(_metadataPath());

    /// <summary>
    ///     The index of <paramref name="source"/>: from memory, the store, or the container index (built now). When the
    ///     container has no usable index a background packet scan is queued and <see langword="null"/> is returned.
    /// </summary>
    /// <param name="source"> The file. </param>
    /// <param name="cancellationToken"> Cancels the wait (not a shared build). </param>
    /// <exception cref="KeyframeIndexBusyException"> <see cref="KeyframeIndexOptions.MaxPendingBuilds"/> other files are being indexed. </exception>
    public async Task<KeyframeIndex?> GetAsync(KeyframeSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_memory.TryGetValue(source.Version, out var cached)) return cached;
        // Shared by concurrent creates of the same file, bounded in number and concurrency, and abandoned (its ffprobe
        // killed) once every create waiting for it gave up — an aborted create leaves nothing running.
        return await _builds.RunAsync(source.Version, token => BuildAsync(source, token), cancellationToken, Lifetime,
                                      Math.Max(1, _options.MaxPendingBuilds), () => new KeyframeIndexBusyException()).ConfigureAwait(false);
    }

    /// <summary>
    ///     Runs (or joins) the full packet scan of <paramref name="source"/> now, persists and returns its index
    ///     (keyframes + leads + video bytes). <see langword="null"/> when it failed or exceeded its budget.
    /// </summary>
    /// <param name="source"> The file. </param>
    /// <param name="cancellationToken"> Cancels the wait (not a shared scan). </param>
    /// <exception cref="KeyframeScanCutShortException">
    ///     The scan ended before the end of the file (it went out of reach or changed meanwhile, or its packets end well before
    ///     the file does); nothing was kept. Also, with no scan run, when this
    ///     version's packets ended early less than <see cref="KeyframeIndexOptions.ScanRetryAfter"/> ago
    ///     (<see cref="KeyframeScanCutShortException.Remembered"/>).
    /// </exception>
    public Task<KeyframeIndex?> ScanAsync(KeyframeSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return _scans.RunAsync(source.Version, token => ScanCoreAsync(source, token), cancellationToken, Lifetime);
    }

    /// <summary>
    ///     The index of <paramref name="source"/> whose byte offsets count its video only — what a
    ///     copied Original's <c>BANDWIDTH</c> and its ladder are planned from. A Matroska Cues index places keyframes at cluster
    ///     positions, which hold every interleaved track (a 5 Mb/s video with lossless and lossy audio tracks read 10.6 Mb/s), and
    ///     a container index without positions has none; the one-time packet scan counts the video packets, is kept per file
    ///     version (memory and store), and replaces the container index for every later session. Waits at most <paramref name="wait"/> for that scan; the scan itself is not tied to
    ///     the wait (it runs to its end, one of <see cref="KeyframeIndexOptions.MaxConcurrentScans"/>, unless the media server
    ///     turns off), so a session that could not wait leaves it for the next one. A version whose scan failed or ran out of its
    ///     budget is not scanned again for <see cref="KeyframeIndexOptions.ScanRetryAfter"/>.
    /// </summary>
    /// <param name="source"> The file. </param>
    /// <param name="wait"> How long to wait for a scan that is not done yet (zero: start or join it, do not wait). </param>
    /// <param name="cancellationToken"> Cancels the wait (not the scan). </param>
    /// <returns> An index with video-only offsets, or <see langword="null"/> when none is ready within <paramref name="wait"/> (or the scan failed). </returns>
    public async Task<KeyframeIndex?> VideoBytesAsync(KeyframeSource source, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_memory.TryGetValue(source.Version, out var known) && known.ByteSpan == KeyframeByteSpan.Video) return known;
        // A scan of this version that failed or ran out of its budget lately is not started again (sessions use the
        // container estimate meanwhile).
        if (_scanFailures.TryGetValue(source.Version, out var failedAt) && DateTime.UtcNow - failedAt < _options.ScanRetryAfter) return null;
        if (EndedEarly(source.Version) != null) return null;
        Task<KeyframeIndex?> scan;
        try
        {
            // A waiter that never gives up: the shared scan is never abandoned for this caller's sake (only the lifetime ends it).
            scan = _scans.RunAsync(source.Version, token => ScanCoreAsync(source, token), CancellationToken.None, Lifetime);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        _ = scan.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        if (!scan.IsCompleted)
        {
            if (wait <= TimeSpan.Zero) return null;
            // No wait for a scan that cannot end within it at the read rate measured here (a 4 GB file on a
            // NAS at 110 MB/s: the session starts at once on the container estimate instead of after a futile wait).
            if (ScanTimeLeft(source.Version) > wait) return null;
            try { await scan.WaitAsync(wait, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
            catch (OperationCanceledException) { return null; }
            catch (KeyframeScanCutShortException) { return null; }
        }
        return scan.IsCompletedSuccessfully && scan.Result is { ByteSpan: KeyframeByteSpan.Video } index ? index : null;
    }

    /// <summary>
    ///     The read rate of the packet scans of large files measured on this server (bytes/s; a running mean of the last
    ///     ones), or <see cref="KeyframeIndexOptions.AssumedScanBytesPerSecond"/> before one finished.
    /// </summary>
    public double ScanBytesPerSecond => Volatile.Read(ref _scanBytesPerSecond) is > 0 and var measured ? measured : _options.AssumedScanBytesPerSecond;

    /// <summary> How long the scan of <paramref name="version"/> still needs at <see cref="ScanBytesPerSecond"/> (from its start, when it started). </summary>
    private TimeSpan ScanTimeLeft(SourceVersion version)
    {
        var total = version.Size / Math.Max(1, ScanBytesPerSecond);
        var done  = _scanStarted.TryGetValue(version, out var at) ? (DateTime.UtcNow - at).TotalSeconds : 0;
        return TimeSpan.FromSeconds(Math.Max(0, total - done));
    }

    /// <summary> Records a completed scan's read rate (files of at least <see cref="KeyframeIndexOptions.ScanRateSampleMinBytes"/>). </summary>
    private void MeasureScan(long bytes, TimeSpan elapsed)
    {
        if (bytes < _options.ScanRateSampleMinBytes || elapsed <= TimeSpan.Zero) return;
        var rate = bytes / elapsed.TotalSeconds;
        var old  = Volatile.Read(ref _scanBytesPerSecond);
        Volatile.Write(ref _scanBytesPerSecond, old > 0 ? (old + rate) / 2 : rate);
    }

    /// <summary>
    ///     Queues a background packet scan of <paramref name="source"/> (dropped when the queue is full). Not for a version
    ///     whose packets ended early in a scan less than <see cref="KeyframeIndexOptions.ScanRetryAfter"/> ago — else every
    ///     session create would queue one more whole-file read of such a file.
    /// </summary>
    /// <param name="source"> The file. </param>
    /// <returns> Whether it was queued. </returns>
    public bool EnqueueScan(KeyframeSource source) => EndedEarly(source.Version) == null && _queue.Writer.TryWrite(source);

    /// <summary>
    ///     The reason this version's packets ended early in a scan less than <see cref="KeyframeIndexOptions.ScanRetryAfter"/>
    ///     ago, or null. Per version and per process: a read error is not the file's fault (it is read again after the retry time, or
    ///     after a restart), but until then no session, queue or job reads the whole file again for it.
    /// </summary>
    /// <param name="version"> The file version. </param>
    internal string? EndedEarly(SourceVersion version)
    {
        if (!_endedEarly.TryGetValue(version, out var verdict)) return null;
        if (DateTime.UtcNow - verdict.At < _options.ScanRetryAfter) return verdict.Reason;
        _endedEarly.TryRemove(new KeyValuePair<SourceVersion, (DateTime, string)>(version, verdict));
        return null;
    }

    /// <summary>
    ///     Whether the packet scan of <paramref name="version"/> stopped before the end of the file or
    ///     failed (a read error, its budget) less than <see cref="KeyframeIndexOptions.ScanRetryAfter"/> ago — the version then has
    ///     no index for a while, which a transcode reason should not call "not ready yet".
    /// </summary>
    /// <param name="version"> The file version. </param>
    public bool ScanFailedLately(SourceVersion version)
        => EndedEarly(version) != null || (_scanFailures.TryGetValue(version, out var at) && DateTime.UtcNow - at < _options.ScanRetryAfter);

    /// <summary> Forgets every cached and stored index of <paramref name="fileId"/> (file replaced or deleted). </summary>
    /// <param name="fileId"> <c>LibraryFile.Id</c>. </param>
    public void Invalidate(int fileId)
    {
        foreach (var key in _memory.Keys.Where(k => k.FileId == fileId).ToList()) _memory.TryRemove(key, out _);
        foreach (var key in _scanFailures.Keys.Where(k => k.FileId == fileId).ToList()) _scanFailures.TryRemove(key, out _);
        foreach (var key in _endedEarly.Keys.Where(k => k.FileId == fileId).ToList()) _endedEarly.TryRemove(key, out _);
        try { Store.Delete(fileId); } catch (Exception ex) { _logger?.LogDebug(ex, "Keyframe index cleanup failed for file {FileId}", fileId); }
    }

    /// <summary> Stops the background queue. </summary>
    public void Dispose()
    {
        if (_feature != null) _feature.StateChanged -= OnFeatureStateChanged;
        _queue.Writer.TryComplete();
        _stopping.Cancel();
        try { _worker.Wait(TimeSpan.FromSeconds(5)); } catch { /* stopping */ }
        _stopping.Dispose();
    }

    /******************************************************************
     *  Build
     ******************************************************************/

    private async Task<KeyframeIndex?> BuildAsync(KeyframeSource source, CancellationToken cancellationToken)
    {
        var store  = Store;
        var stored = await store.LoadAsync(source.Version, cancellationToken).ConfigureAwait(false);
        if (stored != null)
        {
            if (stored.OpenGop == true && !stored.HasLeads) EnqueueScan(source);
            return Remember(stored);
        }

        await _buildSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await BuildFromFileAsync(source, store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _buildSlots.Release();
        }
    }

    /// <summary> The container read and the open-GOP probe (one of <see cref="KeyframeIndexOptions.MaxConcurrentBuilds"/> slots held). </summary>
    private async Task<KeyframeIndex?> BuildFromFileAsync(KeyframeSource source, KeyframeIndexStore store, CancellationToken cancellationToken)
    {
        ContainerKeyframes? container = null;
        KeyframeIndexSource kind = default;
        try
        {
            (container, kind) = await Task.Run(() => ReadContainer(source), cancellationToken).ConfigureAwait(false);
        }
        catch (KeyframeIndexUnavailableException ex)
        {
            _logger?.LogDebug("No container keyframe index for file {FileId}: {Reason}; queueing a packet scan", source.Version.FileId, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            _logger?.LogDebug(ex, "Container keyframe index unreadable for file {FileId}; queueing a packet scan", source.Version.FileId);
        }
        if (container == null)
        {
            EnqueueScan(source);
            return null;
        }

        bool? openGop = null;
        if (MayUseOpenGop(source.VideoCodec))
        {
            // A reader lease: a transcoder replace or delete of the file stops the probe at once.
            using var lease = _leases?.AcquireReader(source.Path, source.Version.Size, source.Version.Mtime, cancellationToken);
            try
            {
                var head = await PacketScanner.ScanAsync(Ffprobe, source.Path, _options.OpenGopProbeBudget, _options.OpenGopProbeInterval,
                                                         lease?.Token ?? cancellationToken).ConfigureAwait(false);
                if (head.Leads.Any(lead => lead > 0)) openGop = true;
                else if (head.Keyframes.Length >= 2) openGop = false;
            }
            catch (Exception ex) when (ex is TimeoutException or KeyframeIndexUnavailableException or System.ComponentModel.Win32Exception or IOException)
            {
                _logger?.LogDebug("Open-GOP probe failed for file {FileId}: {Reason}", source.Version.FileId, ex.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogDebug("Open-GOP probe of file {FileId} stopped: the file is being replaced or deleted", source.Version.FileId);
            }
        }
        else
        {
            openGop = false;
        }

        var index = new KeyframeIndex
        {
            FileId        = source.Version.FileId,
            Size          = source.Version.Size,
            Mtime         = source.Version.Mtime,
            Source        = kind,
            Keyframes     = container.Keyframes,
            ByteOffsets   = container.ByteOffsets,
            EndByteOffset = container.EndByteOffset,
            ByteSpan      = container.ByteSpan,
            FirstKeyframeBytes = container.FirstKeyframeBytes,
            OpenGop       = openGop,
            CreatedAt     = DateTime.UtcNow,
        };
        if (!index.IsWellFormed())
        {
            EnqueueScan(source);
            return null;
        }
        await SaveQuietlyAsync(store, index).ConfigureAwait(false);
        if (openGop == true) EnqueueScan(source);
        return Remember(index);
    }

    private static (ContainerKeyframes, KeyframeIndexSource) ReadContainer(KeyframeSource source)
    {
        var container = (source.Container ?? "").ToLowerInvariant();
        var extension = Path.GetExtension(source.Path).ToLowerInvariant();
        if (container is "matroska" or "webm" || extension is ".mkv" or ".webm" or ".mka")
            return (MatroskaCueReader.Read(source.Path), KeyframeIndexSource.MatroskaCues);
        if (container is "mp4" or "mov" or "m4v" or "m4a" or "3gp" || extension is ".mp4" or ".m4v" or ".mov")
            return (Mp4KeyframeReader.Read(source.Path), KeyframeIndexSource.Mp4SampleTable);
        throw new KeyframeIndexUnavailableException($"no container index reader for '{source.Container}'");
    }

    /// <summary> HEVC (x265's default) and H.264 can use open GOPs; intra-only and other codecs are not probed. </summary>
    private static bool MayUseOpenGop(string? codec) => codec is null or "hevc" or "h265" or "h264" or "mpeg2video" or "vc1";

    private async Task<KeyframeIndex?> ScanCoreAsync(KeyframeSource source, CancellationToken cancellationToken)
    {
        if (EndedEarly(source.Version) is { } known) throw new KeyframeScanCutShortException(known, KeyframeScanCut.EndsEarly, remembered: true);
        var slot = false;
        try
        {
            await _scanSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            slot = true;
            // The scan reads the whole file (up to its budget, often after its session ended): a reader lease, so a transcoder
            // replace or Library Health delete stops it at once instead of waiting the whole lease bound for it.
            using var lease = _leases?.AcquireReader(source.Path, source.Version.Size, source.Version.Mtime, cancellationToken);
            var started = DateTime.UtcNow;
            _scanStarted[source.Version] = started;
            var scan = await PacketScanner.ScanAsync(Ffprobe, source.Path, _options.PacketScanBudget, null, lease?.Token ?? cancellationToken,
                                                     source.AudioStreams).ConfigureAwait(false);
            // Kept only when it read the whole file (a read error ends ffprobe's scan with exit 0, nothing on stderr).
            if (CutShort(source, scan, _options, out var cut) is { } reason)
            {
                _scanFailures[source.Version] = DateTime.UtcNow;
                if (cut == KeyframeScanCut.EndsEarly) _endedEarly[source.Version] = (DateTime.UtcNow, reason);
                _logger?.LogWarning("Keyframe packet scan of file {FileId} stopped before the end of the file ({Reason}); nothing was kept", source.Version.FileId, reason);
                throw new KeyframeScanCutShortException(reason, cut);
            }
            MeasureScan(source.Version.Size, DateTime.UtcNow - started);
            var index = new KeyframeIndex
            {
                FileId        = source.Version.FileId,
                Size          = source.Version.Size,
                Mtime         = source.Version.Mtime,
                Source        = KeyframeIndexSource.PacketScan,
                Keyframes     = scan.Keyframes,
                Leads         = scan.Leads,
                OpenGop       = scan.Leads.Any(lead => lead > 0),
                ByteOffsets   = scan.ByteOffsets,
                EndByteOffset = scan.EndByteOffset,
                ByteSpan      = KeyframeByteSpan.Video,
                FirstKeyframeBytes = scan.FirstKeyframeBytes,
                AudioStreams  = scan.Audio.Count == 0 ? null : scan.Audio.ToDictionary(),
                CreatedAt     = DateTime.UtcNow,
            };
            if (!index.IsWellFormed())
            {
                _scanFailures[source.Version] = DateTime.UtcNow;
                return null;
            }
            _scanFailures.TryRemove(source.Version, out _);
            await SaveQuietlyAsync(Store, index).ConfigureAwait(false);
            return Remember(index);
        }
        catch (Exception ex) when (ex is TimeoutException or KeyframeIndexUnavailableException or System.ComponentModel.Win32Exception or IOException)
        {
            _logger?.LogWarning("Keyframe packet scan failed for file {FileId}: {Reason}", source.Version.FileId, ex.Message);
            _scanFailures[source.Version] = DateTime.UtcNow;
            return null;
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
                _logger?.LogDebug("Keyframe packet scan of file {FileId} stopped: the file is being replaced or deleted", source.Version.FileId);
            return null;
        }
        finally
        {
            _scanStarted.TryRemove(source.Version, out _);
            if (slot) _scanSlots.Release();
        }
    }

    /// <summary>
    ///     Bytes of a trailing container index allowed per packet read after a full scan's last packet — an AVI
    ///     <c>idx1</c> entry (16 bytes per packet of every stream, the largest of the containers scanned); Matroska Cues and MP4
    ///     sample tables take less.
    /// </summary>
    public const int TrailingIndexBytesPerPacket = 16;

    /// <summary>
    ///     Why a full packet scan of <paramref name="source"/> that ffprobe ended cannot be the file's index, or null when it can —
    ///     the file is out of reach or another version now, or the scan's packets end before the end of the file by more than the
    ///     larger of <see cref="KeyframeIndexOptions.ScanEndSlackFraction"/> of the file and <see cref="TrailingIndexBytesPerPacket"/>
    ///     per packet plus <see cref="KeyframeIndexOptions.ScanEndSlackBytes"/> (byte positions, not the video's time span against the
    ///     probed duration, which would refuse a whole file whose video ends before its audio). A scan whose packets carry no position
    ///     is judged by the file check alone.
    /// </summary>
    /// <param name="source"> The file scanned. </param>
    /// <param name="scan"> What the scan read. </param>
    /// <param name="options"> The slack of the end check. </param>
    internal static string? CutShort(KeyframeSource source, PacketScanResult scan, KeyframeIndexOptions options) => CutShort(source, scan, options, out _);

    /// <summary> <see cref="CutShort(KeyframeSource, PacketScanResult, KeyframeIndexOptions)"/> with which reason it is. </summary>
    internal static string? CutShort(KeyframeSource source, PacketScanResult scan, KeyframeIndexOptions options, out KeyframeScanCut kind)
    {
        kind = KeyframeScanCut.OutOfReach;
        try
        {
            var info = new FileInfo(source.Path);
            if (!info.Exists) return "the file was out of reach when the scan ended";
            if (info.Length != source.Version.Size || info.LastWriteTimeUtc.Ticks != source.Version.Mtime)
            {
                kind = KeyframeScanCut.Changed;
                return "the file changed while it was scanned";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the file was out of reach when the scan ended";
        }
        kind = KeyframeScanCut.EndsEarly;
        if (scan.EndPosition is not { } end) return null;
        var size  = source.Version.Size;
        var slack = Math.Max(options.ScanEndSlackFraction * size, (double)TrailingIndexBytesPerPacket * scan.AllPackets + options.ScanEndSlackBytes);
        if (end + slack >= size) return null;
        // What follows the last packet decides — data a demuxer cannot read (zeros or junk after a TS,
        // only idx1/JUNK chunks after an AVI's last chunk, fonts mkvpropedit appended to a Matroska: no Cluster) is no lost packet,
        // and the scan is the index; packets there mean the read was cut short.
        TrailingData tail;
        try
        {
            tail = PacketScanTail.Inspect(source.Path, source.Container, end, size, options.ScanEndSlackBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            kind = KeyframeScanCut.OutOfReach;
            return "the file was out of reach when the scan ended";
        }
        return tail == TrailingData.NoPackets
            ? null
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"the scan read {100.0 * end / size:0.#} % of the file ({end} of {size} bytes)");
    }

    private async Task RunQueueAsync()
    {
        try
        {
            await foreach (var source in _queue.Reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
            {
                if (_memory.TryGetValue(source.Version, out var known) && (known.Source == KeyframeIndexSource.PacketScan || known.OpenGop == false)) continue;
                if (EndedEarly(source.Version) != null) continue;
                try
                {
                    await ScanAsync(source, Lifetime).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
                {
                    // The media server was turned off: this scan stopped; the queue was drained.
                }
                catch (KeyframeScanCutShortException)
                {
                    // Logged by the scan; nothing kept — the next request for this file scans it again.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    private async Task SaveQuietlyAsync(KeyframeIndexStore store, KeyframeIndex index)
    {
        try
        {
            await store.SaveAsync(index, _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("Could not persist the keyframe index of file {FileId}: {Reason}", index.FileId, ex.Message);
        }
    }

    private KeyframeIndex Remember(KeyframeIndex index)
    {
        _memory[index.Version] = index;
        _memoryOrder.Enqueue(index.Version);
        while (_memory.Count > Math.Max(1, _options.MemoryEntries) && _memoryOrder.TryDequeue(out var oldest))
            if (!oldest.Equals(index.Version)) _memory.TryRemove(oldest, out _);
        return index;
    }
}
