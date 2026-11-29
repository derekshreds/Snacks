using Snacks.Services;
using Snacks.Services.Slots;

namespace Snacks.MediaServer;

/// <summary>
///     The transcoder's services as the module reads them — one facade for this direction (module → transcoder),
///     each service resolved on its first use and then kept, instead of an <see cref="IServiceProvider"/> held by every class
///     that needs one (<see cref="ClusterServiceRoleSource"/>, <see cref="Realtime.Node.ClusterServicePlaybackHost"/>, the
///     placement's slot ledger).
///     <para>Resolving <see cref="ClusterService"/> while the transcoder's graph is being built would close the cycle
///     <see cref="ClusterService"/> → <see cref="TranscodingService"/> → <see cref="IMediaFileEvents"/> /
///     <see cref="IPlaybackLeaseRegistry"/> / <see cref="IBatchProcessPriority"/> (which the module implements) → the module →
///     <see cref="ClusterService"/>: that cycle once hung the real app at startup. Nothing here resolves anything until a member
///     is read, and the members are read only after startup (the role at <see cref="MediaServerFeature.InitializeAsync"/>, the
///     cluster view when playback or a node gate first needs it).</para>
///     <para>A host that composes the module without the transcoder (tests) has no <see cref="ClusterService"/>,
///     <see cref="TranscodingService"/> or <see cref="SlotLedger"/>: those read as null.</para>
/// </summary>
public sealed class TranscoderServices
{
    private readonly Lazy<ClusterService?> _cluster;
    private readonly Lazy<TranscodingService?> _transcoding;
    private readonly Lazy<FileService> _files;
    private readonly Lazy<SlotLedger?> _ledger;

    /// <summary> Creates the facade (DI); resolves nothing yet. </summary>
    /// <param name="services"> The root service provider. </param>
    public TranscoderServices(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _cluster     = new Lazy<ClusterService?>(services.GetService<ClusterService>, LazyThreadSafetyMode.ExecutionAndPublication);
        _transcoding = new Lazy<TranscodingService?>(services.GetService<TranscodingService>, LazyThreadSafetyMode.ExecutionAndPublication);
        _files       = new Lazy<FileService>(services.GetRequiredService<FileService>, LazyThreadSafetyMode.ExecutionAndPublication);
        _ledger      = new Lazy<SlotLedger?>(() =>
        {
            try { return services.GetService<SlotLedger>(); }
            catch (InvalidOperationException) { return null; }          // a host that composes the module without the cluster
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary> The cluster service, or null where the host has none. </summary>
    public ClusterService? Cluster => _cluster.Value;

    /// <summary> The transcoding service (detected devices), or null where the host has none. </summary>
    public TranscodingService? Transcoding => _transcoding.Value;

    /// <summary> The file service (work directory); every host has one. </summary>
    public FileService Files => _files.Value;

    /// <summary> The cluster's slot ledger, or null where the host has no cluster. </summary>
    public SlotLedger? Ledger => _ledger.Value;
}
