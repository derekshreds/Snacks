using Snacks.MediaServer.Catalog.Providers;

namespace Snacks.MediaServer.Catalog.Matching;

/// <summary> What the matcher is doing (admin Catalog page). </summary>
public enum CatalogMatchActivity
{
    /// <summary> Nothing due. </summary>
    Idle,

    /// <summary> Matching or refreshing titles. </summary>
    Matching,

    /// <summary> Waiting after a transient provider failure (<see cref="CatalogMatchSnapshot.RetryAt"/>). </summary>
    Waiting,

    /// <summary> Paused: the provider rejected the credentials. </summary>
    Paused,

    /// <summary> No provider: TMDB off or without a key, or demo fixtures missing. </summary>
    Unavailable,
}

/// <summary> In-memory matcher state pushed to the admin page. </summary>
public sealed record CatalogMatchSnapshot
{
    /// <summary> Current activity. </summary>
    public CatalogMatchActivity State { get; init; }

    /// <summary> Provider availability. </summary>
    public MetadataProviderState ProviderState { get; init; }

    /// <summary> Provider name (<c>tmdb</c>, <c>fixtures</c>) when one is selected. </summary>
    public string? Provider { get; init; }

    /// <summary> Demo mode (fixture provider). </summary>
    public bool DemoMode { get; init; }

    /// <summary> Credential-free sentence for the admin (provider warning, transient failure). </summary>
    public string? Message { get; init; }

    /// <summary> UTC start of the current run of passes (reset when the matcher goes idle). </summary>
    public DateTime? StartedAt { get; init; }

    /// <summary> Title being processed (display only). </summary>
    public string? Current { get; init; }

    /// <summary> Items processed in the current run. </summary>
    public int Processed { get; init; }

    /// <summary> Items matched or refreshed in the current run. </summary>
    public int Written { get; init; }

    /// <summary> Items left unmatched in the current run. </summary>
    public int NotMatched { get; init; }

    /// <summary> UTC time of the next attempt while waiting or paused. </summary>
    public DateTime? RetryAt { get; init; }

    /// <summary> UTC time the last pass finished. </summary>
    public DateTime? LastPassAt { get; init; }
}

/// <summary>
///     The matcher's in-memory progress (no database work): written by <see cref="CatalogMatcher"/>, read by the admin
///     API and pushed live by <c>MediaCatalogStatusBroadcaster</c>. <see cref="Changed"/> fires on every update and
///     subscribers must not block.
/// </summary>
public sealed class CatalogMatchStatus
{
    private readonly object _lock = new();
    private CatalogMatchSnapshot _snapshot = new() { State = CatalogMatchActivity.Idle };

    /// <summary> Raised after every change. </summary>
    public event Action? Changed;

    /// <summary> The current state. </summary>
    public CatalogMatchSnapshot Current
    {
        get { lock (_lock) return _snapshot; }
    }

    /// <summary> Applies <paramref name="change"/> atomically and notifies subscribers. </summary>
    /// <param name="change"> Produces the new snapshot from the current one. </param>
    public void Update(Func<CatalogMatchSnapshot, CatalogMatchSnapshot> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_lock) _snapshot = change(_snapshot);
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch (Exception ex) { Log.Warning(ex, "Media server: a catalog-status subscriber threw"); }
        }
    }
}
