using System.Globalization;
using Snacks.MediaServer.Playback.Fmp4;

namespace Snacks.MediaServer.Playback.Engine;

/// <summary> One file the transcode cache accounts for. </summary>
/// <param name="Path"> Absolute path. </param>
/// <param name="Size"> Bytes. </param>
/// <param name="LastAccess"> Last write or read (UTC ticks). </param>
/// <param name="Rendition"> Directory name of the rendition (<see cref="TranscodeCache.DirectoryName"/>), or null for other files. </param>
/// <param name="Segment"> Segment index, or null for an init or another file. </param>
public sealed record TranscodeCacheEntry(string Path, long Size, long LastAccess, string? Rendition, int? Segment)
{
    /// <summary> Whether this is a rendition's <c>init.mp4</c>. </summary>
    public bool IsInit => Rendition != null && Segment == null;
}

/// <summary>
///     What must not be evicted right now: open renditions (their init stays), segment ranges covered by a session's
///     demand window, and explicitly pinned paths. A snapshot taken by the engine before a trim.
/// </summary>
public sealed class TranscodeCachePins
{
    /// <summary> Rendition directory name → segment ranges (inclusive) that are pinned. Presence alone pins the init. </summary>
    public Dictionary<string, List<(int First, int Last)>> Renditions { get; } = new(StringComparer.Ordinal);

    /// <summary> Whether <paramref name="entry"/> is pinned by this snapshot. </summary>
    /// <param name="entry"> A cache entry. </param>
    public bool Covers(TranscodeCacheEntry entry)
    {
        if (entry.Rendition == null || !Renditions.TryGetValue(entry.Rendition, out var ranges)) return false;
        if (entry.Segment is not { } n) return true;
        foreach (var (first, last) in ranges)
            if (n >= first && n <= last) return true;
        return false;
    }
}

/// <summary>
///     The shared, size-bounded LRU of playback output under <c>MediaServerSettings.TranscodeCachePath</c>: rendition
///     segments (<c>r/{xx}/{dir}/init.mp4</c>, <c>{n}.m4s</c>) and other cached files (the whole-file music transcodes
///     under <c>f/</c>). Files are written atomically by their producers (temporary name +
///     rename) and only then recorded here. Eviction removes least-recently-used files until the cache is below 90 % of
///     its limit, never a pinned file (demand windows, open renditions, explicit pins) and never an in-flight one
///     (temporary files are not in the index). A rendition's init goes only after all of its segments.
/// </summary>
public sealed partial class TranscodeCache
{
    /// <summary> Folder of rendition directories. </summary>
    public const string RenditionsFolder = "r";

    /// <summary> Folder of other cached files (whole-file transcodes). </summary>
    public const string FilesFolder = "f";

    /// <summary> Folder of producers' temporary files (splitter spill files, FIFOs). </summary>
    public const string ScratchFolder = "tmp";

    /// <summary>
    ///     Marker file written into the root on first use. A root that holds anything besides the cache's own folders and
    ///     no marker is refused: the cache only ever deletes what it created, inside its own folders.
    /// </summary>
    public const string MarkerFileName = ".snacks-transcode-cache";

    private const string InitFileName = "init.mp4";

    private readonly object _gate = new();
    private readonly Dictionary<string, TranscodeCacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<int>> _segmentsByRendition = new(StringComparer.Ordinal);
    private readonly HashSet<string> _initsByRendition = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _producerInitsByRendition = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _pins = new(StringComparer.Ordinal);
    private readonly Func<long> _maxBytes;
    private long _total;

    /// <summary> Creates the cache (nothing touches the disk until <see cref="Initialize"/>). </summary>
    /// <param name="root"> Absolute root directory. </param>
    /// <param name="maxBytes"> Current size limit (read at every trim, so a settings change applies at once). </param>
    public TranscodeCache(string root, Func<long> maxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentNullException.ThrowIfNull(maxBytes);
        Root      = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _maxBytes = maxBytes;
    }

    /// <summary> Root directory. </summary>
    public string Root { get; }

    /// <summary> Bytes the cache accounts for. </summary>
    public long TotalBytes { get { lock (_gate) return _total; } }

    /// <summary> Files the cache accounts for. </summary>
    public int Count { get { lock (_gate) return _entries.Count; } }

    /// <summary> The current size limit. </summary>
    public long MaxBytes => Math.Max(0, _maxBytes());

    /// <summary> Partial files removed by the last <see cref="Initialize"/>. </summary>
    public int PartialFilesRemoved { get; private set; }

    /******************************************************************
     *  Layout
     ******************************************************************/

    /// <summary>
    ///     Directory name of a rendition key: the key's bytes in lower-case hex (keys are case-sensitive base64url,
    ///     directory names on macOS/Windows are not). Keys that are not base64url fall back to a hash.
    /// </summary>
    /// <param name="key"> Rendition key. </param>
    public static string DirectoryName(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        try
        {
            var base64 = key.Replace('-', '+').Replace('_', '/');
            base64 += (base64.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
            return Convert.ToHexString(Convert.FromBase64String(base64)).ToLowerInvariant();
        }
        catch (FormatException)
        {
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))[..16]).ToLowerInvariant();
        }
    }

    /// <summary> Absolute directory of a rendition's files. </summary>
    /// <param name="key"> Rendition key. </param>
    public string RenditionDirectory(string key)
    {
        var name = DirectoryName(key);
        return Path.Combine(Root, RenditionsFolder, name[..2], name);
    }

    /// <summary> Absolute path of a rendition's init segment. </summary>
    /// <param name="key"> Rendition key. </param>
    public string InitPath(string key) => Path.Combine(RenditionDirectory(key), InitFileName);

    /// <summary> Absolute path of segment <paramref name="n"/> of a rendition. </summary>
    /// <param name="key"> Rendition key. </param>
    /// <param name="n"> Segment index. </param>
    public string SegmentPath(string key, int n) => Path.Combine(RenditionDirectory(key), n.ToString(CultureInfo.InvariantCulture) + ".m4s");

    /// <summary> Absolute directory for other cached files of a kind (e.g. <c>music</c>). </summary>
    /// <param name="kind"> A short lower-case folder name. </param>
    public string FilesDirectory(string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        if (kind.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))) throw new ArgumentException("Invalid folder name.", nameof(kind));
        return Path.Combine(Root, FilesFolder, kind);
    }

    /******************************************************************
     *  Startup
     ******************************************************************/

    /// <summary>
    ///     Why <paramref name="root"/> cannot be a transcode cache, or <see langword="null"/> when it can: it must be empty,
    ///     hold the <see cref="MarkerFileName"/> marker, or hold nothing but the cache's own folders (an install from before
    ///     the marker). Never throws; a missing directory is fine (it is created on first use).
    /// </summary>
    /// <param name="root"> Absolute directory. </param>
    public static string? CheckRoot(string root)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (Path.GetPathRoot(full) is { } top && string.Equals(Path.TrimEndingDirectorySeparator(top), full, StringComparison.OrdinalIgnoreCase))
                return $"{full} is a filesystem root; choose a dedicated folder for the transcode cache.";
            if (!Directory.Exists(full) || File.Exists(Path.Combine(full, MarkerFileName))) return null;
            foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            {
                var name = Path.GetFileName(entry);
                if (name is RenditionsFolder or FilesFolder or ScratchFolder && Directory.Exists(entry)) continue;
                if (name is ".DS_Store" or ".localized" or "Thumbs.db" or "desktop.ini") continue;     // file-browser metadata
                return $"{full} is not empty and is not a Snacks transcode cache (it holds \"{name}\"). Choose an empty, dedicated folder: "
                       + "the cache deletes its old files to stay within its size limit.";
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"{root} cannot be checked: {ex.Message}";
        }
    }

    /// <summary>
    ///     Checks the root (<see cref="CheckRoot"/>), creates it with its marker, deletes the partial files an interrupted
    ///     run left inside the cache's own folders (<c>.*.partial</c> in rendition and file folders, splitter spill files,
    ///     FIFOs and option files in <c>tmp/</c>: <see cref="IsScratchName"/>), and indexes every cache file (last access = its write time). Files that do not match
    ///     the cache's layout are never indexed, counted, evicted or deleted.
    /// </summary>
    /// <exception cref="InvalidOperationException"> The root is not empty and is not a transcode cache. </exception>
    public void Initialize()
    {
        if (CheckRoot(Root) is { } problem) throw new InvalidOperationException(problem);
        Directory.CreateDirectory(Root);
        var marker = Path.Combine(Root, MarkerFileName);
        if (!File.Exists(marker))
            File.WriteAllText(marker, "Snacks transcode cache. Everything in r/, f/ and tmp/ may be deleted at any time.\n");
        var removed = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        lock (_gate)
        {
            _entries.Clear();
            _segmentsByRendition.Clear();
            _initsByRendition.Clear();
            _producerInitsByRendition.Clear();
            _total = 0;
            foreach (var folder in new[] { RenditionsFolder, FilesFolder, ScratchFolder })
            {
                var directory = Path.Combine(Root, folder);
                if (!Directory.Exists(directory)) continue;
                foreach (var path in Directory.EnumerateFiles(directory, "*", options))
                {
                    if (IsLeftover(path))
                    {
                        try { File.Delete(path); removed++; } catch { /* in use elsewhere: left for the next start */ }
                        continue;
                    }
                    try
                    {
                        var info = new FileInfo(path);
                        if (Describe(path, info.Length, info.LastWriteTimeUtc.Ticks) is { } entry) AddLocked(entry);
                    }
                    catch (IOException) { /* vanished */ }
                }
            }
        }
        PartialFilesRemoved = removed;
    }

    /// <summary> The FIFO of a single-demux run's second output, in <c>tmp/</c> (<c>.{work id}.fifo</c>). </summary>
    internal const string FifoSuffix = ".fifo";

    /// <summary>
    ///     A run's option file in <c>tmp/</c> (<c>.{work id}.keys</c>: its forced-keyframe list). Deleted when its run ends, and at
    ///     startup when a crash left it (otherwise a 4 h film's list, 37 KB, would stay until the cache folder was wiped).
    /// </summary>
    internal const string OptionFileSuffix = ".keys";

    /// <summary>
    ///     Whether <paramref name="name"/> (a file in <c>tmp/</c>) is a producer's temporary file: partial writes and splitter spill
    ///     files, FIFOs and option files — every name a local producer gives a file there (<see cref="LocalChunkExecutor"/>).
    /// </summary>
    internal static bool IsScratchName(string name)
        => name.StartsWith('.') && (name.EndsWith(DirectorySegmentSink.PartialSuffix, StringComparison.Ordinal) || name.EndsWith(FifoSuffix, StringComparison.Ordinal)
                                    || name.EndsWith(OptionFileSuffix, StringComparison.Ordinal));

    /// <summary> Whether <paramref name="path"/> is a temporary file of this cache's producers (deleted at startup). </summary>
    private bool IsLeftover(string path)
    {
        var parts = Relative(path);
        if (parts == null) return false;
        var name = parts[^1];
        if (!name.StartsWith('.')) return false;
        return parts switch
        {
            [ScratchFolder, _]                     => IsScratchName(name),
            [RenditionsFolder, var xx, var dir, _] => IsRenditionDirectory(xx, dir) && name.EndsWith(DirectorySegmentSink.PartialSuffix, StringComparison.Ordinal),
            [FilesFolder, var kind, _]             => IsKind(kind) && name.EndsWith(DirectorySegmentSink.PartialSuffix, StringComparison.Ordinal),
            _                                      => false,
        };
    }

    /// <summary> Segment indexes of a rendition present in the cache. </summary>
    /// <param name="key"> Rendition key. </param>
    public IReadOnlyList<int> SegmentsOf(string key)
    {
        var name = DirectoryName(key);
        lock (_gate) return _segmentsByRendition.TryGetValue(name, out var set) ? set.ToList() : [];
    }

    /// <summary> Whether a rendition's init is in the cache. </summary>
    /// <param name="key"> Rendition key. </param>
    public bool HasInit(string key)
    {
        var name = DirectoryName(key);
        lock (_gate) return _initsByRendition.Contains(name);
    }

    /// <summary> Whether a rendition has inits of more than one producer cached (<c>init-{hash}.mp4</c> besides <c>init.mp4</c>). </summary>
    /// <param name="key"> Rendition key. </param>
    public bool HasProducerInits(string key)
    {
        var name = DirectoryName(key);
        lock (_gate) return _producerInitsByRendition.ContainsKey(name);
    }

    /// <summary>
    ///     Path of another producer's init of a per-segment-init rendition (contract v2.1 <c>init/{n}.mp4</c>):
    ///     <c>init-{hash}.mp4</c>, <paramref name="hash"/> = 16 lower-case hex characters of the init's SHA-256.
    /// </summary>
    /// <param name="key"> Rendition key. </param>
    /// <param name="hash"> The init's content hash. </param>
    public string ProducerInitPath(string key, string hash)
    {
        if (!IsProducerHash(hash)) throw new ArgumentException("A producer init hash is 16 lower-case hex characters.", nameof(hash));
        return Path.Combine(RenditionDirectory(key), "init-" + hash + ".mp4");
    }

    /// <summary> Whether producer init <paramref name="hash"/> of a rendition is cached (the reseed of a per-segment-init rendition). </summary>
    /// <param name="key"> Rendition key. </param>
    /// <param name="hash"> The init's content hash. </param>
    public bool HasProducerInit(string key, string hash)
    {
        if (!IsProducerHash(hash)) return false;
        var path = Path.GetFullPath(ProducerInitPath(key, hash));
        lock (_gate) return _entries.ContainsKey(path);
    }

    private static bool IsProducerHash(string hash) => hash.Length == 16 && hash.All(char.IsAsciiHexDigitLower);

    /// <summary> Whether <paramref name="name"/> is a producer init's file name (<c>init-{16 hex}.mp4</c>). </summary>
    internal static bool IsProducerInitName(string name)
        => name.Length == 25 && name.StartsWith("init-", StringComparison.Ordinal) && name.EndsWith(".mp4", StringComparison.Ordinal) && IsProducerHash(name[5..21]);

    /******************************************************************
     *  Accounting
     ******************************************************************/

    /// <summary> Records a file that was just written (or replaced) under the root. </summary>
    /// <param name="path"> Absolute path under <see cref="Root"/>. </param>
    /// <param name="size"> Bytes. </param>
    public void Record(string path, long size)
    {
        var entry = Describe(path, size, DateTime.UtcNow.Ticks) ?? throw new ArgumentException("The path is not a transcode cache file.", nameof(path));
        lock (_gate) AddLocked(entry);
    }

    /// <summary> Marks a file as just used (LRU). </summary>
    /// <param name="path"> Absolute path. </param>
    public void Touch(string path)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(path, out var entry)) _entries[path] = entry with { LastAccess = DateTime.UtcNow.Ticks };
        }
    }

    /// <summary> Forgets a file that is gone (deleted elsewhere). </summary>
    /// <param name="path"> Absolute path. </param>
    public void Forget(string path)
    {
        lock (_gate)
        {
            if (_entries.Remove(path, out var entry)) RemovedLocked(entry);
        }
    }

    /// <summary> Pins a file against eviction until the returned handle is disposed (refcounted). </summary>
    /// <param name="path"> Absolute path. </param>
    public IDisposable Pin(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        lock (_gate) _pins[path] = _pins.GetValueOrDefault(path) + 1;
        return new PinHandle(this, path);
    }

    private sealed class PinHandle(TranscodeCache cache, string path) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (cache._gate)
            {
                var left = cache._pins.GetValueOrDefault(path) - 1;
                if (left <= 0) cache._pins.Remove(path);
                else cache._pins[path] = left;
            }
        }
    }

    /******************************************************************
     *  Eviction
     ******************************************************************/

    /// <summary> Whether the cache is above its limit. </summary>
    public bool IsOverLimit
    {
        get { lock (_gate) return _total > MaxBytes; }
    }

    /// <summary>
    ///     Evicts least-recently-used files that <paramref name="pins"/> and explicit pins do not protect until the cache
    ///     is at most 90 % of its limit (only when it is above the limit). A rendition's init is evicted only once none
    ///     of its segments remain. Returns the evicted entries (the engine marks their segments missing).
    /// </summary>
    /// <param name="pins"> Demand snapshot. </param>
    public IReadOnlyList<TranscodeCacheEntry> Trim(TranscodeCachePins pins)
    {
        ArgumentNullException.ThrowIfNull(pins);
        var victims = new List<TranscodeCacheEntry>();
        lock (_gate)
        {
            var max = MaxBytes;
            if (_total <= max) return victims;
            var target = max - max / 10;
            foreach (var entry in _entries.Values.OrderBy(e => e.LastAccess).ThenBy(e => e.IsInit ? 1 : 0).ToList())
            {
                if (_total <= target) break;
                if (_pins.ContainsKey(entry.Path) || pins.Covers(entry)) continue;
                if (entry.IsInit && _segmentsByRendition.TryGetValue(entry.Rendition!, out var left) && left.Count > 0) continue;
                _entries.Remove(entry.Path);
                RemovedLocked(entry);
                victims.Add(entry);
            }
            // Inits whose last segment just went (they sorted before their segments when equally old).
            if (_total > target)
            {
                foreach (var entry in _entries.Values.Where(e => e.IsInit && !_segmentsByRendition.ContainsKey(e.Rendition!)).OrderBy(e => e.LastAccess).ToList())
                {
                    if (_total <= target) break;
                    if (_pins.ContainsKey(entry.Path) || pins.Covers(entry)) continue;
                    _entries.Remove(entry.Path);
                    RemovedLocked(entry);
                    victims.Add(entry);
                }
            }
        }
        foreach (var victim in victims) Delete(victim.Path);
        return victims;
    }

    private void Delete(string path)
    {
        try
        {
            File.Delete(path);
            // Only an emptied rendition directory (r/xx/{hex}) is removed; nothing else the cache did not create. The
            // rendition's own producer log (producers.txt, not a cache entry) goes with its last cached file.
            var directory = Path.GetDirectoryName(path);
            if (directory != null && Relative(Path.Combine(directory, InitFileName)) is [RenditionsFolder, var xx, var dir, _] && IsRenditionDirectory(xx, dir))
            {
                var left = Directory.EnumerateFileSystemEntries(directory).Take(2).ToList();
                if (left.Count == 1 && Path.GetFileName(left[0]) == ProducerInitLog.FileName)
                {
                    File.Delete(left[0]);
                    left.Clear();
                }
                if (left.Count == 0) Directory.Delete(directory);
            }
        }
        catch (IOException) { /* in use (Windows) or already gone: re-recorded on the next start */ }
        catch (UnauthorizedAccessException) { /* same */ }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private void AddLocked(TranscodeCacheEntry entry)
    {
        if (_entries.Remove(entry.Path, out var old)) RemovedLocked(old);
        _entries[entry.Path] = entry;
        _total += entry.Size;
        if (entry.Rendition == null) return;
        if (entry.Segment is { } n)
        {
            if (!_segmentsByRendition.TryGetValue(entry.Rendition, out var set)) _segmentsByRendition[entry.Rendition] = set = [];
            set.Add(n);
        }
        else if (Path.GetFileName(entry.Path) == InitFileName)
        {
            _initsByRendition.Add(entry.Rendition);
        }
        else
        {
            _producerInitsByRendition[entry.Rendition] = _producerInitsByRendition.GetValueOrDefault(entry.Rendition) + 1;
        }
    }

    /// <summary> Bookkeeping of an entry that left <c>_entries</c>. </summary>
    private void RemovedLocked(TranscodeCacheEntry entry)
    {
        _total -= entry.Size;
        if (entry.Rendition == null) return;
        if (entry.Segment is { } n)
        {
            if (_segmentsByRendition.TryGetValue(entry.Rendition, out var set) && set.Remove(n) && set.Count == 0) _segmentsByRendition.Remove(entry.Rendition);
        }
        else if (Path.GetFileName(entry.Path) == InitFileName)
        {
            _initsByRendition.Remove(entry.Rendition);
        }
        else if (_producerInitsByRendition.TryGetValue(entry.Rendition, out var count))
        {
            if (count <= 1) _producerInitsByRendition.Remove(entry.Rendition);
            else _producerInitsByRendition[entry.Rendition] = count - 1;
        }
    }

    /// <summary> The path's components below the root, or <see langword="null"/> when it is not under the root. </summary>
    private string[]? Relative(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return full[(Root.Length + 1)..].Split(Path.DirectorySeparatorChar);
    }

    private static bool IsRenditionDirectory(string prefix, string directory)
        => prefix.Length == 2 && directory.Length >= 2 && directory.StartsWith(prefix, StringComparison.Ordinal) && directory.All(char.IsAsciiHexDigitLower);

    private static bool IsKind(string kind) => kind.Length is > 0 and <= 32 && kind.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>
    ///     Classifies a path under the root by the cache layout: a rendition's <c>init.mp4</c>, a producer's
    ///     <c>init-{hash}.mp4</c> (per-segment-init renditions) or <c>{n}.m4s</c>
    ///     (<c>r/{xx}/{hex}/</c>), or a whole-file output <c>f/{kind}/{id}-{size}-{mtime}.{ext}</c>. Anything else is not
    ///     the cache's (<see langword="null"/>).
    /// </summary>
    /// <exception cref="ArgumentException"> The path is outside the root. </exception>
    private TranscodeCacheEntry? Describe(string path, long size, long lastAccess)
    {
        var relative = Relative(path) ?? throw new ArgumentException("The path is outside the transcode cache.", nameof(path));
        var full = Path.GetFullPath(path);
        if (relative is [RenditionsFolder, var xx, var dir, var name] && IsRenditionDirectory(xx, dir))
        {
            if (name == InitFileName || IsProducerInitName(name)) return new TranscodeCacheEntry(full, size, lastAccess, dir, null);
            if (name.EndsWith(".m4s", StringComparison.Ordinal) && name.Length is > 4 and <= 14
                && int.TryParse(name.AsSpan(0, name.Length - 4), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                return new TranscodeCacheEntry(full, size, lastAccess, dir, n);
            return null;
        }
        if (relative is [FilesFolder, var kind, var file] && IsKind(kind) && WholeFileName().IsMatch(file))
            return new TranscodeCacheEntry(full, size, lastAccess, null, null);
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[0-9]{1,10}-[0-9]{1,20}-[0-9]{1,20}\.[a-z0-9]{1,8}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex WholeFileName();
}
