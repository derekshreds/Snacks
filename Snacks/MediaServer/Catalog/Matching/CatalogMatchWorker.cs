using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Catalog.Matching;

/// <summary>
///     Runs <see cref="CatalogMatcher.RunPassAsync"/> while the media server is on: 15 s after it starts, then back to back
///     while work is due (throughput is bounded by the provider's request limiter), and otherwise on the next library
///     change (debounced) or every minute (expired backoffs and due refreshes). After a transient provider failure it
///     waits for the provider's Retry-After / cooldown (doubling, at most an hour); after a rejected key it pauses for
///     ten minutes or until an administrator asks for a refresh.
/// </summary>
public sealed class CatalogMatchWorker : MediaServerBackgroundService
{
    private readonly CatalogMatcher _matcher;
    private readonly LibraryChangeNotifier _notifier;
    private readonly CatalogMatchingOptions _options;

    /// <summary> Creates the worker. </summary>
    public CatalogMatchWorker(MediaServerFeature feature, CatalogMatcher matcher, LibraryChangeNotifier notifier, CatalogMatchingOptions options)
        : base(feature)
    {
        ArgumentNullException.ThrowIfNull(matcher);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(options);
        _matcher  = matcher;
        _notifier = notifier;
        _options  = options;
    }

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _notifier.Changed += OnLibraryChanged;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _notifier.Changed -= OnLibraryChanged;
        return base.StopAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(_options.InitialDelay, cancellationToken);
        while (true)
        {
            var result = await _matcher.RunPassAsync(cancellationToken);
            switch (result.Stop)
            {
                case MatchPassStop.Continue:
                    continue;
                case MatchPassStop.Transient:
                    await Task.Delay(result.RetryAfter ?? _options.TransientBase, cancellationToken);
                    break;
                case MatchPassStop.CredentialsRejected:
                    await _matcher.WaitForAdminAsync(_options.CredentialsPause, cancellationToken);
                    break;
                default:
                    if (await _matcher.WaitForWakeAsync(_options.IdleTick, cancellationToken))
                        await Task.Delay(_options.WakeDebounce, cancellationToken);
                    break;
            }
        }
    }

    private void OnLibraryChanged(LibraryChange change) => _matcher.Wake();
}
