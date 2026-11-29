using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Catalog.Arr;

/// <summary>
///     Keeps <see cref="ArrIdentityCatalog"/> fresh. Runs only while the media server is enabled (base class), and
///     contacts Sonarr/Radarr only when an integration is enabled, a video library exists and demo mode is off — a
///     transcoder-only install or an empty media server sends nothing. Checks every minute (cheap, in memory) and
///     refreshes what is due; <see cref="ArrIdentityCatalog.RequestRefresh"/> wakes it early.
/// </summary>
public sealed class ArrCatalogRefreshWorker : MediaServerBackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private readonly ArrIdentityCatalog _catalog;
    private readonly ICatalogIntegrations _integrations;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;

    /// <summary> Creates the worker. </summary>
    public ArrCatalogRefreshWorker(MediaServerFeature feature, ArrIdentityCatalog catalog, ICatalogIntegrations integrations,
                                   IDbContextFactory<MediaServerDbContext> contextFactory)
        : base(feature)
    {
        _catalog        = catalog;
        _integrations   = integrations;
        _contextFactory = contextFactory;
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        await _catalog.WaitForWorkAsync(InitialDelay, cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await ShouldContactArrAsync(cancellationToken))
                    await _catalog.RefreshDueAsync(force: false, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Media server: the Sonarr/Radarr catalog refresh failed; retrying next tick");
            }
            await _catalog.WaitForWorkAsync(Tick, cancellationToken);
        }
    }

    /// <summary> Demo mode off, an Arr integration enabled, and at least one video library. </summary>
    /// <param name="cancellationToken"> Cancels the check. </param>
    internal async Task<bool> ShouldContactArrAsync(CancellationToken cancellationToken)
    {
        if (DemoMode.IsEnabled) return false;
        if (!_integrations.Radarr.Enabled && !_integrations.Sonarr.Enabled) return false;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Libraries.AnyAsync(library => library.Kind == LibraryKind.Video, cancellationToken);
    }
}
