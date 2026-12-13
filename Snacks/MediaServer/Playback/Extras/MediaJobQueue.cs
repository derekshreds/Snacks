using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> What <see cref="MediaJobQueue.Enqueue"/> did. </summary>
public enum MediaJobEnqueueResult
{
    /// <summary> A new entry. </summary>
    Added,

    /// <summary> The key was queued at a lower priority: it was moved up. </summary>
    Raised,

    /// <summary> The key was already queued at this priority or a higher one: nothing changed. </summary>
    Duplicate,

    /// <summary> The priority class is full: nothing was queued. </summary>
    Full,
}

/// <summary>
///     The in-memory order of the background media-job service: one entry per content key,
///     ordered by <see cref="Compare"/> then arrival, each priority class bounded so no caller can grow it without limit. Not
///     thread-safe — the service calls it under its own lock. Pure; unit-tested.
/// </summary>
public sealed class MediaJobQueue
{
    /// <summary>
    ///     The priority a job is ordered by: its own, except that intro and credits detection (<see cref="MediaAssetKind.Markers"/>)
    ///     below <see cref="MediaJobPriority.HomeCandidate"/> counts as <see cref="MediaJobPriority.HomeCandidate"/> — with the kind
    ///     order (<see cref="KindRank"/>) it runs before every motion preview, a Home card's included: it is about a second of work an
    ///     episode, only idle time makes it, and a session only finds the intro to skip once it is made.
    /// </summary>
    /// <param name="kind"> The job's kind. </param>
    /// <param name="priority"> Its own priority. </param>
    public static MediaJobPriority EffectivePriority(MediaAssetKind kind, MediaJobPriority priority)
        => kind == MediaAssetKind.Markers && priority > MediaJobPriority.HomeCandidate ? MediaJobPriority.HomeCandidate : priority;

    /// <summary>
    ///     Ties between kinds at one effective priority: trickplay, resume frames, intro and credits, then motion previews (the
    ///     most expensive and the least needed). <see cref="KindRankOf"/> is the same order in SQL.
    /// </summary>
    /// <param name="kind"> A kind. </param>
    public static int KindRank(MediaAssetKind kind) => kind switch
    {
        MediaAssetKind.Trickplay   => 0,
        MediaAssetKind.ResumeFrame => 1,
        MediaAssetKind.Markers     => 2,
        _                          => 3,
    };

    /// <summary> <see cref="KindRank"/> of a row, translatable to SQL (the database's queued rows are read back in the queue's order). </summary>
    public static readonly System.Linq.Expressions.Expression<Func<MediaAsset, int>> KindRankOf = a =>
        a.Kind == MediaAssetKind.Trickplay ? 0 : a.Kind == MediaAssetKind.ResumeFrame ? 1 : a.Kind == MediaAssetKind.Markers ? 2 : 3;

    /// <summary>
    ///     The order of two jobs (negative: <paramref name="kindA"/>'s first): <see cref="EffectivePriority"/>, then
    ///     <see cref="KindRank"/>, then the own priority. One key per job, so the order is total; arrival breaks what remains.
    /// </summary>
    /// <param name="kindA"> The first job's kind. </param>
    /// <param name="priorityA"> Its priority. </param>
    /// <param name="kindB"> The second job's kind. </param>
    /// <param name="priorityB"> Its priority. </param>
    public static int Compare(MediaAssetKind kindA, MediaJobPriority priorityA, MediaAssetKind kindB, MediaJobPriority priorityB)
    {
        var byEffective = EffectivePriority(kindA, priorityA).CompareTo(EffectivePriority(kindB, priorityB));
        if (byEffective != 0) return byEffective;
        var byKind = KindRank(kindA).CompareTo(KindRank(kindB));
        return byKind != 0 ? byKind : priorityA.CompareTo(priorityB);
    }

    /// <summary> Default capacity per priority class. </summary>
    public static IReadOnlyDictionary<MediaJobPriority, int> DefaultCapacity { get; } = new Dictionary<MediaJobPriority, int>
    {
        [MediaJobPriority.Playing]       = 32,
        [MediaJobPriority.Interactive]   = 64,
        [MediaJobPriority.HomeCandidate] = 64,
        [MediaJobPriority.Recent]        = 128,
        [MediaJobPriority.Backfill]      = 256,
    };

    /// <summary> One queued job. </summary>
    public sealed class Entry
    {
        internal Entry(string contentKey, int assetId, MediaAssetKind kind, MediaJobPriority priority, long sequence)
        {
            ContentKey = contentKey;
            AssetId    = assetId;
            Kind       = kind;
            Priority   = priority;
            Sequence   = sequence;
        }

        /// <summary> The asset's content key. </summary>
        public string ContentKey { get; }

        /// <summary> <c>MediaAsset.Id</c>. </summary>
        public int AssetId { get; }

        /// <summary> Its kind. </summary>
        public MediaAssetKind Kind { get; }

        /// <summary> Its priority. </summary>
        public MediaJobPriority Priority { get; internal set; }

        /// <summary> Arrival order within the queue (ties within a priority). </summary>
        public long Sequence { get; internal set; }

        /// <summary> Set only when a worker found this job's source in use by the batch transcoder. </summary>
        internal string? WaitingForPath { get; set; }
    }

    private sealed class Order : IComparer<Entry>
    {
        public static readonly Order Instance = new();

        public int Compare(Entry? x, Entry? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var byRank = MediaJobQueue.Compare(x.Kind, x.Priority, y.Kind, y.Priority);
            return byRank != 0 ? byRank : x.Sequence.CompareTo(y.Sequence);
        }
    }

    private readonly Dictionary<string, Entry> _byKey = new(StringComparer.Ordinal);
    private readonly SortedSet<Entry> _order = new(Order.Instance);
    private readonly Dictionary<MediaJobPriority, int> _counts = new();
    private readonly Dictionary<MediaAssetKind, int> _kindCounts = new();
    private readonly IReadOnlyDictionary<MediaJobPriority, int> _capacity;
    private long _sequence;

    /// <summary> Creates a queue. </summary>
    /// <param name="capacity"> Capacity per priority class (missing classes: <see cref="DefaultCapacity"/>). </param>
    public MediaJobQueue(IReadOnlyDictionary<MediaJobPriority, int>? capacity = null) => _capacity = capacity ?? DefaultCapacity;

    /// <summary> Entries queued. </summary>
    public int Count => _byKey.Count;

    /// <summary> Entries in order (best first). </summary>
    public IEnumerable<Entry> Entries => _order;

    /// <summary> The best priority queued (whatever the kind), or null when empty. </summary>
    public MediaJobPriority? Best
    {
        get
        {
            foreach (var priority in Enum.GetValues<MediaJobPriority>())
                if (CountOf(priority) > 0) return priority;
            return null;
        }
    }

    /// <summary> Entries queued at <paramref name="priority"/>. </summary>
    /// <param name="priority"> A class. </param>
    public int CountOf(MediaJobPriority priority) => _counts.GetValueOrDefault(priority);

    /// <summary> Entries of <paramref name="kind"/> queued. </summary>
    /// <param name="kind"> A kind. </param>
    public int CountOfKind(MediaAssetKind kind) => _kindCounts.GetValueOrDefault(kind);

    /// <summary> Whether <paramref name="contentKey"/> is queued. </summary>
    /// <param name="contentKey"> A content key. </param>
    public bool Contains(string contentKey) => _byKey.ContainsKey(contentKey);

    /// <summary> The entry of <paramref name="contentKey"/>, if queued. </summary>
    /// <param name="contentKey"> A content key. </param>
    public Entry? Find(string contentKey) => _byKey.GetValueOrDefault(contentKey);

    /// <summary>
    ///     Queues <paramref name="contentKey"/> at <paramref name="priority"/>; a key already queued is only ever moved up (to the
    ///     back of the better class). A full class refuses new keys (a raise into a full class still happens: the entry already
    ///     counts against the queue).
    /// </summary>
    /// <param name="contentKey"> The asset's content key. </param>
    /// <param name="assetId"> <c>MediaAsset.Id</c>. </param>
    /// <param name="kind"> The asset's kind. </param>
    /// <param name="priority"> The requested priority. </param>
    public MediaJobEnqueueResult Enqueue(string contentKey, int assetId, MediaAssetKind kind, MediaJobPriority priority)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentKey);
        if (_byKey.TryGetValue(contentKey, out var existing))
        {
            if (priority >= existing.Priority) return MediaJobEnqueueResult.Duplicate;
            _order.Remove(existing);
            _counts[existing.Priority]--;
            existing.Priority = priority;
            existing.Sequence = ++_sequence;
            _order.Add(existing);
            _counts[priority] = _counts.GetValueOrDefault(priority) + 1;
            return MediaJobEnqueueResult.Raised;
        }
        if (CountOf(priority) >= _capacity.GetValueOrDefault(priority, DefaultCapacity[priority])) return MediaJobEnqueueResult.Full;
        var entry = new Entry(contentKey, assetId, kind, priority, ++_sequence);
        _byKey[contentKey] = entry;
        _order.Add(entry);
        _counts[priority] = CountOf(priority) + 1;
        _kindCounts[kind] = CountOfKind(kind) + 1;
        return MediaJobEnqueueResult.Added;
    }

    /// <summary>
    ///     Moves <paramref name="contentKey"/> down to <paramref name="priority"/> (to the back of that class) when it
    ///     is queued better than that — the one way an entry ever loses priority (a playing title's set once its session ended).
    ///     Returns whether it moved; the lowered entry keeps counting against the queue even when that class is full.
    /// </summary>
    /// <param name="contentKey"> A content key. </param>
    /// <param name="priority"> The lower priority. </param>
    public bool Lower(string contentKey, MediaJobPriority priority)
    {
        if (!_byKey.TryGetValue(contentKey, out var existing) || existing.Priority >= priority) return false;
        _order.Remove(existing);
        _counts[existing.Priority]--;
        existing.Priority = priority;
        existing.Sequence = ++_sequence;
        _order.Add(existing);
        _counts[priority] = _counts.GetValueOrDefault(priority) + 1;
        return true;
    }

    /// <summary> The best entry that <paramref name="allowed"/> accepts (not removed), or null. </summary>
    /// <param name="allowed"> Filter (e.g. only <see cref="MediaJobPriority.Playing"/> while paused). </param>
    public Entry? Peek(Func<Entry, bool>? allowed = null)
    {
        foreach (var entry in _order)
            if (allowed == null || allowed(entry)) return entry;
        return null;
    }

    /// <summary> Removes <paramref name="contentKey"/>; false when it was not queued. </summary>
    /// <param name="contentKey"> A content key. </param>
    public bool Remove(string contentKey)
    {
        if (!_byKey.Remove(contentKey, out var entry)) return false;
        _order.Remove(entry);
        _counts[entry.Priority]--;
        _kindCounts[entry.Kind]--;
        return true;
    }

    /// <summary> Removes every entry <paramref name="match"/> selects; returns them. </summary>
    /// <param name="match"> Selector. </param>
    public List<Entry> RemoveWhere(Func<Entry, bool> match)
    {
        var removed = _order.Where(match).ToList();
        foreach (var entry in removed) Remove(entry.ContentKey);
        return removed;
    }

    /// <summary> Whether something of a strictly better priority than <paramref name="priority"/> is queued (whatever the kind). </summary>
    /// <param name="priority"> A priority. </param>
    public bool HasBetterThan(MediaJobPriority priority) => Best is { } best && best < priority;

    /// <summary>
    ///     Whether a job that runs before a <paramref name="kind"/> job of <paramref name="priority"/> is queued
    ///     (<see cref="Compare"/>, arrival aside): a running job gives way to it at its next step.
    /// </summary>
    /// <param name="kind"> A running job's kind. </param>
    /// <param name="priority"> Its priority. </param>
    /// <param name="allowed"> Filter out jobs that cannot run yet. </param>
    public bool HasBetterThan(MediaAssetKind kind, MediaJobPriority priority, Func<Entry, bool>? allowed = null)
        => Peek(allowed) is { } next && Compare(next.Kind, next.Priority, kind, priority) < 0;
}
