using Snacks.MediaServer.Library;

namespace Snacks.MediaServer.Events;

/// <summary>
///     A process-wide catalog revision for the player API's weak ETags. It moves forward on every
///     committed library change (<see cref="LibraryChangeNotifier.Changed"/>: scans, probes, matching, artwork, merges,
///     re-rating, library deletes) and every committed change to offline titles only
///     (<see cref="LibraryChangeNotifier.CatalogChanged"/>), whenever a library's status entry is removed (a deleted
///     library), and on every media server state change (a re-enabled server may sit on another database). An ETag built
///     from it, the profile's state revision and its policy never needs the list query itself: equal inputs mean an
///     unchanged response.
///     Revisions are in-memory; <see cref="Epoch"/> makes a tag from an earlier process never match again.
/// </summary>
public sealed class CatalogRevision
{
    private long _value;

    /// <summary> Creates the counter and subscribes it to every source of catalog change. </summary>
    /// <param name="changes"> Committed library changes. </param>
    /// <param name="status"> Library status (raised when a deleted library is forgotten). </param>
    /// <param name="feature"> The media server switch. </param>
    public CatalogRevision(LibraryChangeNotifier changes, LibraryStatusService status, MediaServerFeature feature)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(feature);
        changes.Changed        += _ => Bump();
        changes.CatalogChanged += _ => Bump();
        feature.StateChanged   += (_, _) => Bump();
        status.LibraryRemoved  += _ => Bump();
    }

    /// <summary> Identifies this process's revision sequence (UTC ticks at construction). </summary>
    public long Epoch { get; } = DateTime.UtcNow.Ticks;

    /// <summary> The current revision. </summary>
    public long Value => Interlocked.Read(ref _value);

    /// <summary> Moves the revision forward (every cached view revalidates). </summary>
    public long Bump() => Interlocked.Increment(ref _value);
}
