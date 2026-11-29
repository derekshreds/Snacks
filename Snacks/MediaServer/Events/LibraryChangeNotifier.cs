namespace Snacks.MediaServer.Events;

/// <summary>
///     One committed library change, compatible with the player events:
///     <c>library.changed { libraryId, revision }</c> plus the touched items for
///     <c>items.changed { ids: [≤200] } | { all: true }</c>.
/// </summary>
/// <param name="LibraryId"> The library whose content changed. </param>
/// <param name="Revision"> Its new <c>Library.Revision</c> (monotonic, persisted). </param>
/// <param name="ItemIds"> Changed item ids (at most <see cref="LibraryChangeNotifier.MaxItemIds"/>); empty when <paramref name="AllItems"/>. </param>
/// <param name="AllItems"> More items changed than fit in <paramref name="ItemIds"/>: clients revalidate everything. </param>
public sealed record LibraryChange(int LibraryId, long Revision, IReadOnlyList<int> ItemIds, bool AllItems);

/// <summary>
///     One committed catalog change that reached no library: every changed item lacked an available file, so no
///     <c>CatalogItemLibrary</c> row tied it to a library (a fix-match, merge, re-rate or admin edit of offline titles).
///     Only profiles that may see every library can see such items; the player API's ETags move all the same.
/// </summary>
/// <param name="ItemIds"> Changed item ids (at most <see cref="LibraryChangeNotifier.MaxItemIds"/>); empty when <paramref name="AllItems"/>. </param>
/// <param name="AllItems"> More items changed than fit in <paramref name="ItemIds"/>. </param>
public sealed record CatalogChange(IReadOnlyList<int> ItemIds, bool AllItems);

/// <summary>
///     In-process publisher of committed library changes. The scanner, probe worker, file-event handler
///     and identity operations publish after their transaction commits; the player event hub subscribes to
///     <see cref="Changed"/> and fans the change out as SSE (<c>library.changed</c> / <c>items.changed</c>).
///     Subscribers run synchronously on the publishing thread and must not block or throw (exceptions
///     are caught and logged).
/// </summary>
public sealed class LibraryChangeNotifier
{
    /// <summary> Item ids carried per change before it degrades to <c>{ all: true }</c>. </summary>
    public const int MaxItemIds = 200;

    /// <summary> Raised once per library per committed unit of work. </summary>
    public event Action<LibraryChange>? Changed;

    /// <summary>
    ///     Raised once per committed unit of work whose changed items reached no library (see <see cref="CatalogChange"/>) —
    ///     without it such a commit would publish nothing, and the player API's ETags would keep answering <c>304</c>.
    /// </summary>
    public event Action<CatalogChange>? CatalogChanged;

    /// <summary>
    ///     Publishes one change per library in <paramref name="revisions"/>; when no library changed but items did (offline
    ///     titles only), one <see cref="CatalogChanged"/> instead.
    /// </summary>
    /// <param name="revisions"> New revision per changed library. </param>
    /// <param name="changedItems"> Item ids whose rows changed in this unit. </param>
    public void Publish(IReadOnlyDictionary<int, long> revisions, IReadOnlyCollection<int> changedItems)
    {
        ArgumentNullException.ThrowIfNull(revisions);
        ArgumentNullException.ThrowIfNull(changedItems);
        if (revisions.Count == 0 && changedItems.Count == 0) return;
        var all = changedItems.Count > MaxItemIds;
        IReadOnlyList<int> ids = all ? [] : changedItems.OrderBy(id => id).ToArray();
        if (revisions.Count == 0)
        {
            Raise(CatalogChanged, new CatalogChange(ids, all));
            return;
        }
        foreach (var (libraryId, revision) in revisions)
            Raise(Changed, new LibraryChange(libraryId, revision, ids, all));
    }

    private static void Raise<T>(Action<T>? handlers, T change)
    {
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try { handler(change); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a library-change subscriber threw"); }
        }
    }
}
