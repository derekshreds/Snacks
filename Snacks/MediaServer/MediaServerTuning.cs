using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;

namespace Snacks.MediaServer;

/// <summary>
///     Binds the module's own option instances to <see cref="MediaServerSettings"/> — so the
///     owner sets them in <c>config/mediaserver.json</c>, with <c>SNACKS_MEDIA_&lt;Property&gt;</c> or through the settings API / control panel,
///     where they were code-only — and keeps them following every save at once (no restart: each is read where it is used — a token's
///     lifetime when it is minted, the lease at the next report, the stall timeout and lead grace at the next tick, a node's segment wait per
///     chunk, the PIN lockout at the next attempt, the token budget at the next request). A host or test that registers an instance of its own
///     keeps it untouched (the registrations are <c>TryAdd</c> factories); after a save only the members whose setting changed are written, so
///     nothing else a host set is overwritten.
/// </summary>
public static class MediaServerTuning
{
    /// <summary> <see cref="PlayerAccountOptions"/>: the token lifetimes, the PIN renewal horizon and the token budget. </summary>
    /// <param name="options"> The module's instance. </param>
    /// <param name="store"> The settings (null: the defaults stay). </param>
    public static PlayerAccountOptions Bind(PlayerAccountOptions options, MediaServerSettingsStore? store) => Bind(options, store, Apply);

    /// <summary> The PIN throttle's own <see cref="AttemptThrottleOptions"/>: the PIN lockout. </summary>
    /// <param name="options"> The PIN throttle's instance. </param>
    /// <param name="store"> The settings. </param>
    public static AttemptThrottleOptions BindPinLockout(AttemptThrottleOptions options, MediaServerSettingsStore? store) => Bind(options, store, Apply);

    /// <summary> <see cref="PlaybackSessionOptions"/>: the lease. </summary>
    /// <param name="options"> The module's instance. </param>
    /// <param name="store"> The settings. </param>
    public static PlaybackSessionOptions Bind(PlaybackSessionOptions options, MediaServerSettingsStore? store) => Bind(options, store, Apply);

    /// <summary> <see cref="PlaybackEngineOptions"/>: the stall timeout and the lead grace. </summary>
    /// <param name="options"> The module's instance. </param>
    /// <param name="store"> The settings. </param>
    public static PlaybackEngineOptions Bind(PlaybackEngineOptions options, MediaServerSettingsStore? store) => Bind(options, store, Apply);

    /// <summary> <see cref="RemoteChunkExecutorOptions"/>: how long a cluster node's next playback segment is waited for. </summary>
    /// <param name="options"> The module's instance. </param>
    /// <param name="store"> The settings. </param>
    public static RemoteChunkExecutorOptions Bind(RemoteChunkExecutorOptions options, MediaServerSettingsStore? store) => Bind(options, store, Apply);

    /******************************************************************
     *  What each setting sets (before: the settings applied last; null = all)
     ******************************************************************/

    internal static void Apply(MediaServerSettings now, MediaServerSettings? before, PlayerAccountOptions o)
    {
        if (Changed(before, now, s => s.AccessTokenLifetimeMinutes)) o.AccessTokenLifetime = TimeSpan.FromMinutes(now.AccessTokenLifetimeMinutes);
        if (Changed(before, now, s => s.PinRenewedTokenLifetimeMinutes)) o.RenewedAccessTokenLifetime = TimeSpan.FromMinutes(now.PinRenewedTokenLifetimeMinutes);
        if (Changed(before, now, s => s.PinRenewalHorizonHours)) o.PinRenewalHorizon = TimeSpan.FromHours(now.PinRenewalHorizonHours);
        if (Changed(before, now, s => s.TokenRequestBurst)) o.TokenRequestBurst = now.TokenRequestBurst;
        if (Changed(before, now, s => s.TokenRequestRefillSeconds)) o.TokenRequestRefill = TimeSpan.FromSeconds(now.TokenRequestRefillSeconds);
    }

    internal static void Apply(MediaServerSettings now, MediaServerSettings? before, AttemptThrottleOptions o)
    {
        if (Changed(before, now, s => s.PinLockoutFreeFailures)) o.FreeFailures = now.PinLockoutFreeFailures;
        if (Changed(before, now, s => s.PinLockoutInitialSeconds)) o.InitialLock = TimeSpan.FromSeconds(now.PinLockoutInitialSeconds);
        if (Changed(before, now, s => s.PinLockoutMaxMinutes)) o.MaxLock = TimeSpan.FromMinutes(now.PinLockoutMaxMinutes);
    }

    internal static void Apply(MediaServerSettings now, MediaServerSettings? before, PlaybackSessionOptions o)
    {
        if (Changed(before, now, s => s.PlaybackLeaseSeconds)) o.Lease = TimeSpan.FromSeconds(now.PlaybackLeaseSeconds);
    }

    internal static void Apply(MediaServerSettings now, MediaServerSettings? before, PlaybackEngineOptions o)
    {
        if (Changed(before, now, s => s.PlaybackStallTimeoutSeconds)) o.StallTimeout = TimeSpan.FromSeconds(now.PlaybackStallTimeoutSeconds);
        if (Changed(before, now, s => s.PlaybackLeadGraceSeconds)) o.LeadGraceSeconds = now.PlaybackLeadGraceSeconds;
    }

    internal static void Apply(MediaServerSettings now, MediaServerSettings? before, RemoteChunkExecutorOptions o)
    {
        if (Changed(before, now, s => s.ClusterNodeSegmentTimeoutSeconds)) o.StallMargin = TimeSpan.FromSeconds(now.ClusterNodeSegmentTimeoutSeconds);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static T Bind<T>(T options, MediaServerSettingsStore? store, Action<MediaServerSettings, MediaServerSettings?, T> apply) where T : class
    {
        ArgumentNullException.ThrowIfNull(options);
        if (store == null) return options;
        var sync = new object();
        MediaServerSettings applied;
        lock (sync)
        {
            applied = store.Current;
            apply(applied, null, options);
        }
        store.Saved += () =>
        {
            lock (sync)
            {
                var now = store.Current;
                apply(now, applied, options);
                applied = now;
            }
        };
        return options;
    }

    private static bool Changed<TValue>(MediaServerSettings? before, MediaServerSettings now, Func<MediaServerSettings, TValue> read)
        => before == null || !EqualityComparer<TValue>.Default.Equals(read(before), read(now));
}
