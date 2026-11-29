using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.State;
using Snacks.Services;

namespace Snacks.MediaServer.Api;

/// <summary> Registration of the player API infrastructure (<c>/api/media/v1</c>). </summary>
public static class MediaApiRegistration
{
    /// <summary>
    ///     Registers the <see cref="PlayerRequestGate"/> as the transcoder's <see cref="IPlayerRequestGate"/>,
    ///     which <see cref="AuthMiddleware"/> uses for every <see cref="PlayerEndpointAttribute"/> endpoint
    ///     and to refuse player tokens everywhere else, plus the browse/state services of the player routes
    ///     (<see cref="BrowseETags"/>, <see cref="UserStateService"/>). Controllers are discovered by MVC.
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaServerApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<PlayerRequestGate>();
        services.AddSingleton<IPlayerRequestGate>(sp => sp.GetRequiredService<PlayerRequestGate>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<BrowseETags>();
        services.TryAddSingleton<UserStateService>();
        services.TryAddSingleton<Playback.PlaybackSessionService>();
        return services;
    }
}
