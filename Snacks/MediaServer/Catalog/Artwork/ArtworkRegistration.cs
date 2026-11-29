using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary> Registration of the artwork store, music covers and artwork housekeeping. </summary>
public static class ArtworkRegistration
{
    /// <summary>
    ///     Registers the artwork pieces (idempotent; called by <see cref="MediaCatalogRegistration.AddMediaCatalog"/>, and
    ///     usable alone by hosts that compose only the Library area plus artwork). Nothing runs while the media server is
    ///     off: the store is only called by enabled code, and <see cref="ArtworkMaintenanceWorker"/> is a
    ///     <see cref="MediaServerBackgroundService"/>.
    ///     <list type="bullet">
    ///         <item><see cref="IArtworkStore"/> = <see cref="ArtworkStore"/> (with <see cref="ArtworkStoreOptions"/>).</item>
    ///         <item><see cref="MusicCoverService"/> replaces the Library area's no-op <see cref="IMusicAlbumArtwork"/>.</item>
    ///         <item><see cref="EmbeddedCoverExtractor"/> (the transcoder's ffmpeg).</item>
    ///     </list>
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaArtwork(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ProviderRequestLimiter>();
        services.AddHttpClient();

        services.TryAddSingleton(new ArtworkStoreOptions { PrerenderWidths = ArtworkStoreOptions.HomeWidths });   // Home's widths are made ahead of the first Home
        // The pre-render yields to playback — on monotonic real time, whatever clock a host registered.
        services.TryAddSingleton(_ => new PlaybackActivity(TimeProvider.System));
        services.TryAddSingleton<ArtworkStore>();
        services.TryAddSingleton<IArtworkStore>(sp => sp.GetRequiredService<ArtworkStore>());
        services.TryAddSingleton<EmbeddedCoverExtractor>();
        services.TryAddSingleton<MusicCoverService>();
        services.Replace(ServiceDescriptor.Singleton<IMusicAlbumArtwork>(sp => sp.GetRequiredService<MusicCoverService>()));
        services.AddHostedService<ArtworkMaintenanceWorker>();
        return services;
    }
}
