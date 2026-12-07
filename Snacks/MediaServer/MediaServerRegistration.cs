using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Api;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Playback;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.WatchImport;

namespace Snacks.MediaServer;

/// <summary>
///     Composition root of the optional media server. <c>Program.cs</c> calls
///     <see cref="AddSnacksMediaServer(WebApplicationBuilder)"/> once, <b>after</b> the transcoder's
///     registrations (in particular after <c>ClusterService</c>'s hosted service, so the cluster
///     role is loaded before <see cref="MediaServerStartupService"/> evaluates the feature).
///     Everything is always registered; whether anything <i>runs</i> is decided at runtime by
///     <see cref="MediaServerFeature"/>. Each area owns its registration method in its own folder
///     so phases extend their own files.
/// </summary>
public static class MediaServerRegistration
{
    /// <summary> Registers the media server module on the web application builder. </summary>
    /// <param name="builder"> The application builder. </param>
    public static WebApplicationBuilder AddSnacksMediaServer(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSnacksMediaServer();
        return builder;
    }

    /// <summary>
    ///     Registers the media server module. Requires the transcoder singletons it builds on
    ///     (<c>ConfigFileService</c>, <c>FileService</c>, <c>AuthService</c>; <c>ClusterService</c> unless an
    ///     <see cref="IClusterRoleSource"/> was registered first, as tests do).
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddSnacksMediaServer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddMediaServerCore();
        services.AddMediaLibrary();
        services.AddMediaCatalog();
        services.AddMediaAccounts();
        services.AddMediaPlayback();
        services.AddMediaRealtime();
        services.AddMediaEvents();
        services.AddMediaServerApi();
        services.AddMediaServerAdmin();
        services.AddMediaWatchImport();
        return services;
    }

    /******************************************************************
     *  Core
     ******************************************************************/

    /// <summary>
    ///     Settings, storage paths, <c>mediaserver.db</c> (context factory + per-connection pragmas),
    ///     the <see cref="MediaServerFeature"/> switch and its startup service.
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaServerCore(this IServiceCollection services)
    {
        // One facade per direction for what is resolved on first use — the transcoder's services, and module
        // services that depend on their reader.
        services.TryAddSingleton<TranscoderServices>();
        services.TryAddSingleton<MediaServerPeers>();
        services.TryAddSingleton<IClusterRoleSource, ClusterServiceRoleSource>();
        services.AddSingleton<MediaServerSettingsStore>();
        services.AddSingleton<MediaServerPaths>();

        // The factory never opens a connection by itself; only the feature's enable path and
        // code running while enabled create contexts, so a disabled install has no database file.
        services.AddSingleton<MediaServerConnectionInterceptor>();
        // "Executed DbCommand" is logged at Debug for this context only: a library import runs hundreds of
        // thousands of commands, and at Information they would flood the console and roll the transcoder's
        // file log within a minute. Failures (CommandError) keep their level; transcoder logging is unchanged.
        services.AddDbContextFactory<MediaServerDbContext>((sp, options) =>
            options.UseSqlite(sp.GetRequiredService<MediaServerPaths>().ConnectionString)
                   .AddInterceptors(sp.GetRequiredService<MediaServerConnectionInterceptor>())
                   .ConfigureWarnings(warnings => warnings.Log((RelationalEventId.CommandExecuted, LogLevel.Debug))));
        services.AddSingleton<MediaServerDatabase>();

        services.AddSingleton<MediaServerFeature>();
        // First module hosted service: later workers (registered by the area methods) find the
        // feature already evaluated, though they wait on it either way.
        services.AddHostedService<MediaServerStartupService>();
        return services;
    }
}
