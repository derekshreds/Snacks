using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Snacks.MediaServer.Events;

/// <summary>
///     Registration of the Events area: the in-process publishers the SSE hub for player clients
///     (<c>GET /api/media/v1/events</c>) subscribes to — <see cref="LibraryChangeNotifier"/> (<c>library.changed</c>,
///     <c>items.changed</c>), <see cref="PlayerCredentialNotifier"/> (<c>auth.revoked</c>) and
///     <see cref="UserStateNotifier"/> (<c>userState.changed</c> + per-user state revisions for ETags) and
///     <see cref="CatalogRevision"/> (the catalog half of the player API's ETags) — and the hub itself,
///     <see cref="PlayerEventHub"/>.
/// </summary>
public static class MediaEventsRegistration
{
    /// <summary> Registers the Events area's publishers. </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaEvents(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<LibraryChangeNotifier>();
        services.TryAddSingleton<PlayerCredentialNotifier>();
        services.TryAddSingleton<UserStateNotifier>();
        services.TryAddSingleton<CatalogRevision>();

        // The SSE hub for GET /api/media/v1/events; its library-change dispatcher runs only while the server is on.
        services.TryAddSingleton(new PlayerEventOptions());
        services.TryAddSingleton<PlayerEventHub>();
        services.AddHostedService(sp => sp.GetRequiredService<PlayerEventHub>());
        return services;
    }
}
