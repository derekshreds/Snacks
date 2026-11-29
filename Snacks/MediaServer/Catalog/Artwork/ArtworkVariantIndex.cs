namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary>
///     In-memory LRU index of the variant files under <c>artwork/variants</c> (paths, sizes, recency) — no database, and
///     no disk write per request. Filled lazily by one walk of the variant tree (recency seeded from the files'
///     last-write times, oldest evicted first) plus every variant rendered since. A hit refreshes the file's last-write
///     time at most once a day, so recency survives a restart. Entries are also grouped by their key's directory, so
///     forgetting one original's variants (garbage collection) costs only that original's entries. Thread-safe.
/// </summary>
internal sealed class ArtworkVariantIndex
{
    private static readonly TimeSpan PersistRecencyEvery = TimeSpan.FromDays(1);

    private sealed record Entry(string Path, long Size)
    {
        public DateTime PersistedAt { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _byDirectory = new(StringComparer.Ordinal);   // key directory → variant paths
    private readonly LinkedList<Entry> _recency = new();   // first = most recently used
    private long _bytes;

    /// <summary> Whether the variant tree was walked. </summary>
    public bool Loaded { get; private set; }

    /// <summary> Total bytes of the indexed variants. </summary>
    public long Bytes
    {
        get { lock (_sync) return _bytes; }
    }

    /// <summary> Number of indexed variants. </summary>
    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    /// <summary> Forgets everything (the store root moved). </summary>
    public void Reset()
    {
        lock (_sync)
        {
            _entries.Clear();
            _byDirectory.Clear();
            _recency.Clear();
            _bytes = 0;
            Loaded = false;
        }
    }

    /// <summary>
    ///     Walks <paramref name="variantsRoot"/> once, adding every variant file not indexed yet (oldest last-write time =
    ///     least recently used). Files rendered while the walk runs are already indexed and keep their recency.
    /// </summary>
    /// <param name="variantsRoot"> The variant tree. </param>
    /// <param name="cancellationToken"> Cancels the walk. </param>
    public void Load(string variantsRoot, CancellationToken cancellationToken)
    {
        var found = new List<(string Path, long Size, DateTime Written)>();
        if (Directory.Exists(variantsRoot))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(variantsRoot).EnumerateFiles("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ArtworkStore.IsVariantFileName(file.Name)) continue;
                try { found.Add((file.FullName, file.Length, file.LastWriteTimeUtc)); }
                catch (IOException) { /* vanished */ }
            }
        }
        lock (_sync)
        {
            foreach (var (path, size, written) in found.OrderByDescending(f => f.Written).ThenBy(f => f.Path, StringComparer.Ordinal))
            {
                if (_entries.ContainsKey(path)) continue;
                var node = _recency.AddLast(new Entry(path, size) { PersistedAt = written });
                _entries[path] = node;
                Group(path, add: true);
                _bytes += size;
            }
            Loaded = true;
        }
    }

    /// <summary> Records a freshly written variant as the most recently used. </summary>
    /// <param name="path"> Its path. </param>
    /// <param name="size"> Its size. </param>
    /// <param name="now"> Current UTC time. </param>
    public void Add(string path, long size, DateTime now)
    {
        lock (_sync)
        {
            if (_entries.Remove(path, out var old))
            {
                _recency.Remove(old);
                _bytes -= old.Value.Size;
            }
            _entries[path] = _recency.AddFirst(new Entry(path, size) { PersistedAt = now });
            Group(path, add: true);
            _bytes += size;
        }
    }

    /// <summary> Marks a variant as just used. </summary>
    /// <param name="path"> Its path. </param>
    /// <param name="now"> Current UTC time. </param>
    public void Touch(string path, DateTime now)
    {
        bool persist;
        lock (_sync)
        {
            if (!_entries.TryGetValue(path, out var node)) return;
            _recency.Remove(node);
            _recency.AddFirst(node);
            persist = now - node.Value.PersistedAt > PersistRecencyEvery;
            if (persist) node.Value.PersistedAt = now;
        }
        if (!persist) return;
        try { File.SetLastWriteTimeUtc(path, now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* recency is best effort */ }
    }

    /// <summary>
    ///     Forgets every variant in <paramref name="directory"/> (an original was deleted) — only that directory's
    ///     entries are visited, whatever the size of the index.
    /// </summary>
    /// <param name="directory"> The key's variant directory. </param>
    public void RemoveDirectory(string directory)
    {
        lock (_sync)
        {
            if (!_byDirectory.Remove(Path.TrimEndingDirectorySeparator(directory), out var paths)) return;
            foreach (var path in paths)
            {
                if (!_entries.Remove(path, out var node)) continue;
                _recency.Remove(node);
                _bytes -= node.Value.Size;
            }
        }
    }

    /// <summary> Adds or removes <paramref name="path"/> in its directory's group (caller holds the lock). </summary>
    private void Group(string path, bool add)
    {
        var directory = Path.GetDirectoryName(path) ?? "";
        if (add)
        {
            if (!_byDirectory.TryGetValue(directory, out var paths)) _byDirectory[directory] = paths = new HashSet<string>(StringComparer.Ordinal);
            paths.Add(path);
        }
        else if (_byDirectory.TryGetValue(directory, out var paths) && paths.Remove(path) && paths.Count == 0)
        {
            _byDirectory.Remove(directory);
        }
    }

    /// <summary>
    ///     Removes least-recently-used entries until the index holds at most 90 % of <paramref name="budget"/> and returns
    ///     them (the caller deletes the files). Nothing when within budget. The most recently used entry is never taken,
    ///     so a variant larger than the whole budget can still be served once after it was rendered.
    /// </summary>
    /// <param name="budget"> Allowed variant bytes. </param>
    public List<(string Path, long Size)> TakeVictims(long budget)
    {
        var victims = new List<(string Path, long Size)>();
        lock (_sync)
        {
            if (_bytes <= budget) return victims;
            var target = budget / 10 * 9;
            while (_bytes > target && _recency.Count > 1 && _recency.Last is { } last)
            {
                _recency.RemoveLast();
                _entries.Remove(last.Value.Path);
                Group(last.Value.Path, add: false);
                _bytes -= last.Value.Size;
                victims.Add((last.Value.Path, last.Value.Size));
            }
        }
        return victims;
    }
}
