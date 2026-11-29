namespace Snacks.MediaServer.Admin;

/// <summary> Registration of the media-server administration area (<c>/api/media-server</c>, <c>/media-server</c> pages). </summary>
public static class MediaAdminRegistration
{
    /// <summary>
    ///     Registers the status service, the parental-controls guard, the state broadcaster, the library
    ///     status broadcaster (Libraries page live updates), the Catalog page's service, the matcher status
    ///     broadcaster (Catalog page live progress) and the playback status broadcaster (Now playing and
    ///     History refresh when sessions start or end). Controllers are discovered by MVC.
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaServerAdmin(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<MediaServerStatusService>();
        services.AddSingleton<ParentalControlsGuard>();
        services.AddHostedService<MediaServerStateBroadcaster>();
        services.AddHostedService<MediaLibraryStatusBroadcaster>();
        services.AddSingleton<CatalogAdminService>();
        services.AddHostedService<MediaCatalogStatusBroadcaster>();
        services.AddHostedService<MediaPlaybackStatusBroadcaster>();
        return services;
    }
}
