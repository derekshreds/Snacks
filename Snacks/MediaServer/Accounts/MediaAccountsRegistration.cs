using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Admin;

namespace Snacks.MediaServer.Accounts;

/// <summary>
///     Registration of the Accounts area: player profiles, devices, tokens, PINs, throttling, the validation cache, the
///     visibility policy and preferences.
/// </summary>
public static class MediaAccountsRegistration
{
    /// <summary>
    ///     Registers the Accounts area. Options, the clock, the hasher and the authenticator use <c>TryAdd</c>, so a host
    ///     (or a test) that registered its own first keeps it.
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaAccounts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        // Token lifetimes, the PIN renewal horizon and the token budget follow MediaServerSettings (a host's own
        // instance is kept).
        services.TryAddSingleton(sp => MediaServerTuning.Bind(new PlayerAccountOptions(), sp.GetService<MediaServerSettingsStore>()));
        services.TryAddSingleton(new PlayerCredentialHashOptions());
        services.TryAddSingleton(new PlayerHashGateOptions());
        services.TryAddSingleton(new PlayerTokenCacheOptions());
        services.TryAddSingleton(new AttemptThrottleOptions());

        services.TryAddSingleton<IPlayerCredentialHasher>(sp => new Pbkdf2PlayerCredentialHasher(sp.GetRequiredService<PlayerCredentialHashOptions>()));
        services.TryAddSingleton<PlayerHashGate>();
        services.TryAddSingleton<AttemptThrottle>();
        // The PIN throttle's own copy of the throttle options, its lockout following MediaServerSettings (the
        // sign-in throttle keeps the shared instance).
        services.TryAddKeyedSingleton(PlayerAccountService.PinThrottleKey,
                                      (sp, _) => new AttemptThrottle(MediaServerTuning.BindPinLockout(sp.GetRequiredService<AttemptThrottleOptions>().Copy(),
                                                                                                      sp.GetService<MediaServerSettingsStore>()),
                                                                     sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<PlayerTokenCache>();
        services.TryAddSingleton<PlayerAccountLock>();

        services.TryAddSingleton<PlayerAuthenticator>();
        services.TryAddSingleton<IPlayerAuthenticator>(sp => sp.GetRequiredService<PlayerAuthenticator>());
        services.TryAddSingleton<PlayerRevocations>();
        services.TryAddSingleton<PlayerAccountService>();
        services.TryAddSingleton<PlayerAdminService>();

        services.AddHostedService<PlayerAccountMaintenanceWorker>();
        return services;
    }
}
