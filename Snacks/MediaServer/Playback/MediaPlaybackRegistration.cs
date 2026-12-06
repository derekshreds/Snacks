using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Music;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Services;

namespace Snacks.MediaServer.Playback;

/// <summary>
///     Registration of the Playback area: decider, keyframe index, plans, playlists, sessions,
///     scheduler, segment registry, executors, subtitles, trickplay and previews.
/// </summary>
/// <remarks>
///     The foundations (keyframe index service, playback capability probe) are registered here; the pure pieces
///     (<c>SegmentPlanner</c>, <c>PlaylistWriter</c>, <c>PlaybackDecider</c>, <c>FfmpegPlaybackArgs</c>, <c>BoxSplitter</c>)
///     are static or per-run and need no registration. Then the engine (<see cref="PlaybackEngine"/> over a
///     <see cref="LocalChunkExecutor"/>) and <see cref="VttService"/>. Every one is a lazy singleton: nothing here runs
///     until a playback route asks for it, so a transcoder-only install never touches the metadata path or the transcode
///     cache, and never starts ffmpeg/ffprobe for playback. Then sessions (<see cref="PlaybackSessionManager"/>, whose
///     sweeper runs only while the media server is on), the real <see cref="IPlaybackLeaseRegistry"/>, the music whole-file
///     transcodes (<see cref="MusicTranscodeService"/>) and the burn-in subtitle source (<see cref="BurnInSubtitleSource"/>,
///     per-chunk PGS files for the local executor). The cluster registration replaces <see cref="IChunkExecutor"/> with a
///     placement-aware executor; <see cref="AddMediaExtras"/> adds the background media-job service and trickplay.
/// </remarks>
public static class MediaPlaybackRegistration
{
    /// <summary> Registers the Playback area. </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaPlayback(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // The transcoder's ffmpeg inventory (Program.cs registers it first; hosts that compose the module alone get one).
        services.TryAddSingleton<FfmpegCapabilityService>();
        // The ffmpeg/ffprobe every module spawner runs (the transcoder's resolution, read at every use).
        services.TryAddSingleton<IPlaybackBinaries>(PlaybackBinaries.Default);
        services.TryAddSingleton<KeyframeIndexOptions>();
        services.TryAddSingleton<KeyframeIndexService>();
        // With the transcoder's detected devices, resolved when the probe runs (never at construction: the
        // TranscodingService graph must not be built with the probe's).
        services.TryAddSingleton(sp => new PlaybackCapabilityProbe(sp.GetRequiredService<FfmpegCapabilityService>(),
                                                                   () => sp.GetService<Snacks.Services.TranscodingService>()?.GetDetectedDevices(),
                                                                   sp.GetService<IPlaybackBinaries>()));

        // Encoder signatures, forced-IDR self-tests and measured speeds: nothing runs until the media server is on.
        services.TryAddSingleton<Encoders.PlaybackEncoderOptions>();
        services.TryAddSingleton<Encoders.PlaybackEncoderRegistry>();

        // Engine.
        // The stall timeout and lead grace follow MediaServerSettings (a host's own instance is kept).
        // A held request's timers (its early mark, need-now bound and re-checks) run on the host's registered TimeProvider — the
        // system's in production, a test's clock where a test drives one. Unset (no host provider): the system's
        // (PlaybackScheduler.Requests.cs).
        services.TryAddSingleton(sp => MediaServerTuning.Bind(new PlaybackEngineOptions { HoldTime = sp.GetService<TimeProvider>() }, sp.GetService<MediaServerSettingsStore>()));
        // What background work yields to — on monotonic real time, whatever clock a host registered.
        services.TryAddSingleton(_ => new PlaybackActivity(TimeProvider.System));
        services.TryAddSingleton<IBurnInSubtitleSource>(sp => new BurnInSubtitleSource(sp.GetRequiredService<VttService>()));
        services.TryAddSingleton(sp => new LocalChunkExecutor(new LocalChunkExecutorOptions
        {
            // A VAAPI or Quick Sync encoder opens the device the transcoder detected it on.
            EncoderDevice = encoder => sp.GetService<PlaybackCapabilityProbe>()?.Cached?.DeviceOf(encoder),
        }, sp.GetService<IBurnInSubtitleSource>(), sp.GetService<IPlaybackBinaries>()));
        services.TryAddSingleton<IChunkExecutor>(sp => sp.GetRequiredService<LocalChunkExecutor>());
        services.TryAddSingleton<PlaybackEngine>();

        // Text subtitles → WebVTT.
        services.TryAddSingleton<VttOptions>();
        services.TryAddSingleton<VttService>();

        // Sessions and source leases. The lease table replaces the transcoder's no-op registry; while the media
        // server is off it holds nothing, so the transcoder never waits.
        services.TryAddSingleton<PlaybackLeaseRegistry>();
        services.Replace(ServiceDescriptor.Singleton<IPlaybackLeaseRegistry>(sp => sp.GetRequiredService<PlaybackLeaseRegistry>()));
        services.TryAddSingleton<PlaybackAdmissionController>();
        // Batch encodes yield to playback: replaces the transcoder's no-op, through an adapter that
        // builds the controller — and the playback engine with it — only once playback is possible on this host, so a
        // transcoder-only install never constructs the playback graph.
        services.TryAddSingleton<BatchPriorityController>();
        services.TryAddSingleton(sp => new LazyBatchPriority(sp, sp.GetRequiredService<MediaServerFeature>(),
                                                              sp.GetService<Realtime.Node.NodePlaybackActivity>()));
        services.Replace(ServiceDescriptor.Singleton<IBatchProcessPriority>(sp => sp.GetRequiredService<LazyBatchPriority>()));
        // The lease follows MediaServerSettings.PlaybackLeaseSeconds (a host's own instance is kept).
        services.TryAddSingleton(sp => MediaServerTuning.Bind(new PlaybackSessionOptions(), sp.GetService<MediaServerSettingsStore>()));
        services.TryAddSingleton<PlaybackSessionManager>();
        services.TryAddSingleton<Accounts.IPlaybackPresence>(sp => sp.GetRequiredService<PlaybackSessionManager>());
        services.AddHostedService(sp => sp.GetRequiredService<PlaybackSessionManager>());
        services.TryAddSingleton<MusicTranscodeOptions>();
        services.TryAddSingleton<MusicTranscodeService>();
        services.TryAddSingleton<MusicListeningTracker>();
        services.AddMediaExtras();
        return services;
    }

    /// <summary>
    ///     The one background media-job service (<see cref="Extras.MediaJobService"/>) and its handlers — trickplay,
    ///     motion previews and resume frames. Like every module worker it is registered always and inert while the media
    ///     server is off (and in a cluster node's role).
    /// </summary>
    /// <param name="services"> The service collection. </param>
    public static IServiceCollection AddMediaExtras(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Once per container, keyed on a marker of its own, so a host that registers its own MediaJobService first (a
        // test handing the job service its own binaries) still gets the handlers and the hosted service.
        if (services.Any(d => d.ServiceType == typeof(MediaExtrasRegistered))) return services;
        services.AddSingleton<MediaExtrasRegistered>();
        services.TryAddSingleton<Extras.MediaJobOptions>();
        services.TryAddSingleton<Extras.TrickplayOptions>();
        services.TryAddSingleton<Extras.TrickplayGenerator>();
        services.AddSingleton<Extras.IMediaJobHandler>(sp => sp.GetRequiredService<Extras.TrickplayGenerator>());
        services.TryAddSingleton<Extras.MediaJobService>();
        services.AddHostedService(sp => sp.GetRequiredService<Extras.MediaJobService>());
        services.TryAddSingleton<Extras.TrickplayService>();
        services.AddSingleton<Extras.IMediaJobBackfill>(sp => sp.GetRequiredService<Extras.TrickplayService>());

        // Motion previews (handler + /home and idle requests) and resume frames (handler + the session-end trigger).
        services.TryAddSingleton<Extras.PreviewOptions>();
        services.TryAddSingleton<Extras.PreviewIndex>();
        services.TryAddSingleton<Extras.PreviewGenerator>();
        services.AddSingleton<Extras.IMediaJobHandler>(sp => sp.GetRequiredService<Extras.PreviewGenerator>());
        services.TryAddSingleton<Extras.PreviewService>();
        services.AddSingleton<Extras.IMediaJobBackfill>(sp => sp.GetRequiredService<Extras.PreviewService>());
        services.TryAddSingleton<Extras.ResumeFrameOptions>();
        services.TryAddSingleton<Extras.ResumeFrameGenerator>();
        services.AddSingleton<Extras.IMediaJobHandler>(sp => sp.GetRequiredService<Extras.ResumeFrameGenerator>());
        services.TryAddSingleton<Extras.ResumeFrameService>();
        services.AddHostedService(sp => sp.GetRequiredService<Extras.ResumeFrameService>());

        // Intro and end-credits markers of TV episodes (handler, season matching and idle requests in one).
        services.TryAddSingleton<Extras.MarkerOptions>();
        services.TryAddSingleton<Extras.MarkerAnalyzer>();
        services.AddSingleton<Extras.IMediaJobHandler>(sp => sp.GetRequiredService<Extras.MarkerAnalyzer>());
        services.AddSingleton<Extras.IMediaJobBackfill>(sp => sp.GetRequiredService<Extras.MarkerAnalyzer>());
        return services;
    }

    /// <summary> Marks a container <see cref="AddMediaExtras"/> already composed. </summary>
    private sealed class MediaExtrasRegistered;
}
