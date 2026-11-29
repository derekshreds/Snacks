using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Catalog.Music;

/// <summary>
///     Runs <see cref="MusicMatcher.RunPassAsync"/> while the media server is on: shortly after it starts, then back to back
///     while music is due (throughput is bounded by MusicBrainz's one request a second), and otherwise on the next library
///     change or settings save (debounced) or every minute. While MusicBrainz is unavailable it waits (30 s doubling, at
///     most 15 min). Independent of the TMDB matcher: neither one's failures or waits hold up the other.
/// </summary>
public sealed class MusicMatchWorker : MediaServerBackgroundService
{
    private readonly MusicMatcher _matcher;
    private readonly LibraryChangeNotifier _notifier;
    private readonly MusicMatcherOptions _options;

    /// <summary> Creates the worker. </summary>
    public MusicMatchWorker(MediaServerFeature feature, MusicMatcher matcher, LibraryChangeNotifier notifier, MusicMatcherOptions options)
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
                case MusicPassStop.Continue:
                    continue;
                case MusicPassStop.Transient:
                    await Task.Delay(result.RetryAfter ?? _options.TransientBase, cancellationToken);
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
