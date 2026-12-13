using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Identity;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;

namespace Snacks.MediaServer.Library;

/// <summary>
///     Registration of the Library area: libraries, the two-phase scanner, classification,
///     identity/merge/split, purge and transcoder file-event handling.
/// </summary>
public static class MediaLibraryRegistration
{
    /// <summary>
    ///     Registers the Library area. Nothing here does work while the media server is off: the four
    ///     workers (scan, probe, file events, scan scheduler) derive from <see cref="MediaServerBackgroundService"/>, and the transcoder event sink
    ///     drops events until the feature is on.
    ///     <list type="bullet">
    ///         <item>Identity pre-resolution: <see cref="IdentityHintResolver"/> over the file-name
    ///         source (100) and the DB-backed bound-sibling source (200); the catalog adds its Arr source (300).</item>
    ///         <item>Probing: <see cref="IMediaProbe"/> over the transcoder's <see cref="FfprobeService"/>.</item>
    ///         <item>Catalog writes: <see cref="LibraryMutationGate"/>, <see cref="CatalogWriter"/>,
    ///         <see cref="CatalogIdentityService"/> (merge/split/re-key/aliases).</item>
    ///         <item>Scanning: <see cref="LibraryScanner"/> (phase 1), <see cref="LibraryProbeService"/> (phase 2),
    ///         <see cref="LibraryScanService"/> (triggers), <see cref="LibraryScanScheduler"/> (intervals),
    ///         <see cref="LibraryStatusService"/>,
    ///         <see cref="MediaLibraryService"/> (CRUD + status).</item>
    ///         <item>Transcoder events: <see cref="MediaFileEventSink"/> replaces the transcoder's
    ///         <see cref="NullMediaFileEvents"/>; <see cref="MediaFileEventProcessor"/> applies them.</item>
    ///     </list>
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaLibrary(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<FfprobeService>();
        services.TryAddSingleton<LibraryChangeNotifier>();

        /******************************************************************
         *  Identity pre-resolution — no work while off
         ******************************************************************/

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIdentityHintSource, FileNameIdentityHintSource>());
        services.TryAddSingleton<IBoundSiblingLookup, BoundSiblingLookup>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIdentityHintSource, BoundSiblingHintSource>());
        services.TryAddSingleton<IdentityHintResolver>();

        /******************************************************************
         *  Probing, catalog writes, scanning
         ******************************************************************/

        services.TryAddSingleton<IMediaProbe, FfprobeMediaProbe>();
        services.TryAddSingleton<LibraryScanTuning>();
        services.TryAddSingleton<LibraryMutationGate>();
        services.TryAddSingleton<LibraryStatusService>();
        services.TryAddSingleton<CatalogIdentityService>();
        services.TryAddSingleton<CatalogWriter>();
        // Album covers after music classification: a no-op here; the Catalog area replaces it.
        services.TryAddSingleton<IMusicAlbumArtwork, NullMusicAlbumArtwork>();
        services.TryAddSingleton<LibraryScanner>();
        services.TryAddSingleton<LibraryProbeService>();
        services.TryAddSingleton<LibraryScanService>();
        services.TryAddSingleton<MediaLibraryService>();
        services.TryAddSingleton<LibraryFileEventHandler>();

        /******************************************************************
         *  Transcoder file events
         ******************************************************************/

        services.TryAddSingleton<MediaFileActivity>();
        services.TryAddSingleton<MediaFileEventSink>();
        services.Replace(ServiceDescriptor.Singleton<IMediaFileEvents>(sp => sp.GetRequiredService<MediaFileEventSink>()));

        /******************************************************************
         *  Workers (idle while the media server is off)
         ******************************************************************/

        services.AddHostedService<LibraryScanWorker>();
        services.AddHostedService<LibraryProbeWorker>();
        services.AddHostedService<MediaFileEventProcessor>();
        services.AddHostedService<LibraryScanScheduler>();

        return services;
    }
}
