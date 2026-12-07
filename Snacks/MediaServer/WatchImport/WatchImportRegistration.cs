using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Snacks.MediaServer.WatchImport;

/// <summary> Registration of the watch-history import (Plex, Jellyfin) and its opt-in scheduled sync. </summary>
public static class WatchImportRegistration
{
    /// <summary>
    ///     Registers the sources over the transcoder's integrations, the store (<c>watch-import.json</c>), the import and the
    ///     schedule's worker (inert while the media server is off). A host may register its own <see cref="IWatchSource"/> first
    ///     (tests): the first of each kind is used.
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaWatchImport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHttpClient();
        services.TryAddSingleton<IWatchSourceIntegrations, TranscoderWatchSourceIntegrations>();
        services.AddSingleton<IWatchSource, PlexWatchSource>();
        services.AddSingleton<IWatchSource, JellyfinWatchSource>();
        services.TryAddSingleton<WatchImportStore>();
        services.TryAddSingleton<WatchImportService>();
        services.TryAddSingleton<WatchSyncOptions>();
        services.TryAddSingleton<WatchSyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<WatchSyncService>());
        return services;
    }
}
