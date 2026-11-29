using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Music;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.MediaServer.Library.Identity;
using Snacks.Services;

namespace Snacks.MediaServer.Catalog;

/// <summary>
///     Registration of the Catalog area: metadata providers (TMDB, fixtures), Arr identity hints,
///     the matching/refresh worker, the artwork store, music tags and the NextUp resolver.
/// </summary>
public static class MediaCatalogRegistration
{
    /// <summary>
    ///     Registers the Catalog area (idempotent). Nothing here does work while the media server is off: the Arr
    ///     refresher is a <see cref="MediaServerBackgroundService"/> and the providers only act when called.
    ///     <list type="bullet">
    ///         <item><b>Providers:</b> <see cref="TmdbMetadataProvider"/> (Integrations TMDB key),
    ///         <see cref="Providers.Fixtures.FixtureMetadataProvider"/> under <c>SNACKS_DEMO_MODE</c>, chosen per pass by
    ///         <see cref="MetadataProviderSelector"/>; one shared <see cref="ProviderRequestLimiter"/>.</item>
    ///         <item><b>HTTP:</b> named clients for the TMDB API, TMDB images and Sonarr/Radarr with redirects off,
    ///         Brotli off (as the transcoder's clients) and every HttpClientFactory logger removed — the factory's
    ///         default handlers log full request URLs, and a TMDB v3 key travels in the query string.</item>
    ///         <item><b>Arr hints:</b> <see cref="ArrIdentityCatalog"/> + <see cref="ArrCatalogRefreshWorker"/>, exposed
    ///         to the scanner as <see cref="IIdentityHintSource"/> order 300 (<see cref="ArrIdentityHintSource"/>).</item>
    ///         <item><b>Artwork:</b> <see cref="IArtworkStore"/>, music covers (<see cref="MusicCoverService"/>, the
    ///         Library area's album-artwork hook) and <see cref="ArtworkMaintenanceWorker"/> (<see cref="ArtworkRegistration.AddMediaArtwork"/>).</item>
    ///         <item><b>Matching:</b> <see cref="CatalogMatcher"/> (matching, refresh, fix match) driven by
    ///         <see cref="CatalogMatchWorker"/>, with its in-memory progress in <see cref="CatalogMatchStatus"/>.</item>
    ///         <item><b>Music:</b> <see cref="MusicMatcher"/> (MusicBrainz, Cover Art Archive, Wikipedia, Commons, fanart.tv
    ///         through <see cref="MusicSources"/>/<see cref="MusicWeb"/>) driven by <see cref="MusicMatchWorker"/>, off while
    ///         the media server's "Fetch music info and artwork online" setting is.</item>
    ///     </list>
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaCatalog(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        // Program.cs registers the transcoder's IntegrationService first; this only fills in for hosts that compose
        // the module alone (tests).
        services.TryAddSingleton<IntegrationService>();
        services.TryAddSingleton<ICatalogIntegrations, TranscoderCatalogIntegrations>();
        services.TryAddSingleton<ProviderRequestLimiter>();

        AddMetadataHttpClient(services, TmdbMetadataProvider.ApiClientName, TimeSpan.FromSeconds(30));
        AddMetadataHttpClient(services, TmdbMetadataProvider.ImageClientName, TimeSpan.FromSeconds(60));
        AddMetadataHttpClient(services, ArrCatalogClient.ClientName, TimeSpan.FromMinutes(2));

        services.TryAddSingleton<TmdbMetadataProvider>();
        services.TryAddSingleton<MetadataProviderSelector>();
        services.TryAddSingleton<IMetadataProviderSelector>(sp => sp.GetRequiredService<MetadataProviderSelector>());

        services.TryAddSingleton<ArrIdentityCatalog>();
        services.TryAddSingleton<IArrIdentityLookup>(sp => sp.GetRequiredService<ArrIdentityCatalog>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIdentityHintSource, ArrIdentityHintSource>());
        services.AddHostedService<ArrCatalogRefreshWorker>();

        services.AddMediaArtwork();

        services.TryAddSingleton<CatalogMatchingOptions>();
        services.TryAddSingleton<CatalogMatchStatus>();
        services.TryAddSingleton<CatalogMatcher>();
        services.AddHostedService<CatalogMatchWorker>();

        AddMusicHttpClient(services);
        services.TryAddSingleton<MusicWeb>();
        services.TryAddSingleton<MusicSources>();
        services.TryAddSingleton<MusicMatcherOptions>();
        services.TryAddSingleton<MusicMatcher>();
        services.AddHostedService<MusicMatchWorker>();
        return services;
    }

    /// <summary>
    ///     The client of the music sources (<see cref="MusicWeb"/>): no redirects (images follow theirs by hand, to allowed
    ///     hosts only), no cookies, no trace headers, gzip/deflate only, bounded connect time and no HttpClientFactory logging.
    ///     Every request names only Snacks, its version and the project page (<see cref="MusicWeb.UserAgent"/>).
    /// </summary>
    private static void AddMusicHttpClient(IServiceCollection services)
    {
        services.AddHttpClient(MusicWeb.ClientName, client => client.Timeout = TimeSpan.FromSeconds(60))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect         = false,
                    UseCookies                = false,
                    ActivityHeadersPropagator = null,
                    AutomaticDecompression    = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    ConnectTimeout            = TimeSpan.FromSeconds(10),
                    PooledConnectionLifetime  = TimeSpan.FromMinutes(5),
                })
                .RemoveAllLoggers();
    }

    /// <summary>
    ///     A named client for metadata requests: no redirects (credentials must never follow one to another host),
    ///     gzip/deflate only, bounded connect time, and no HttpClientFactory logging (URLs may carry the TMDB v3 key).
    /// </summary>
    private static void AddMetadataHttpClient(IServiceCollection services, string name, TimeSpan timeout)
    {
        services.AddHttpClient(name, client => client.Timeout = timeout)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect        = false,
                    // Brotli is excluded like the transcoder's connector client (CVE-2026-111497 in .NET 10's decoder).
                    AutomaticDecompression   = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    ConnectTimeout           = TimeSpan.FromSeconds(10),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                })
                .RemoveAllLoggers();
    }
}
