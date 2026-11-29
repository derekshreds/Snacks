using System.Diagnostics;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Sessions;

/// <summary>
///     The media server's <see cref="IBatchProcessPriority"/> registration: the transcoder's no-op until playback
///     is first possible on this host, then the module's <see cref="BatchPriorityController"/>. The transcoder resolves its
///     batch-priority hook while it is constructed, so registering the controller itself would build the playback engine's
///     object graph at startup on every install, transcoder-only ones included; this way an install that never turns playback
///     on never builds it.
///     <para>The controller is resolved on the transition itself: when the media server enters
///     <see cref="MediaServerState.Starting"/> (before any of its routes answers, so before any session can open) or when this
///     host's node playback gate opens (before any chunk can run). It therefore sees every
///     <see cref="PlaybackEngine.ActiveChanged"/>, as the controller registered at startup did, and once resolved it stays.
///     Until then every batch encode gets the null scope — what the controller itself hands out while playback is off.</para>
/// </summary>
internal sealed class LazyBatchPriority : IBatchProcessPriority, IDisposable
{
    private readonly IServiceProvider _services;
    private readonly MediaServerFeature _feature;
    private readonly NodePlaybackActivity? _node;
    private readonly object _gate = new();
    private BatchPriorityController? _controller;

    /// <summary> Creates the adapter (DI) and resolves the controller at once if playback is already possible. </summary>
    /// <param name="services"> The container the controller is resolved from. </param>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="nodeActivity"> This host's node playback activity (null in hosts composed without the node side). </param>
    public LazyBatchPriority(IServiceProvider services, MediaServerFeature feature, NodePlaybackActivity? nodeActivity = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(feature);
        _services = services;
        _feature  = feature;
        _node     = nodeActivity;
        feature.StateChanged += OnFeatureStateChanged;
        if (nodeActivity != null) nodeActivity.Changed += OnNodeActivityChanged;
        if (feature.State is MediaServerState.Starting or MediaServerState.On || nodeActivity is { Accepting: true }) Resolve();
    }

    /// <summary> The module's controller once playback was first possible on this host, else null (tests, diagnostics). </summary>
    internal BatchPriorityController? Controller => Volatile.Read(ref _controller);

    /// <inheritdoc/>
    public IDisposable Track(Process process)
        => ((IBatchProcessPriority?)Controller ?? NullBatchProcessPriority.Instance).Track(process);

    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        if (e.Current is MediaServerState.Starting or MediaServerState.On) Resolve();
    }

    private void OnNodeActivityChanged()
    {
        if (_node is { Accepting: true }) Resolve();
    }

    /// <summary> Resolves the controller once. Never throws: a failure leaves batch priorities alone (logged). </summary>
    private void Resolve()
    {
        if (Controller != null) return;
        lock (_gate)
        {
            if (_controller != null) return;
            try
            {
                Volatile.Write(ref _controller, _services.GetRequiredService<BatchPriorityController>());
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Playback: the batch-priority controller could not be created; batch encodes keep their priority");
                return;
            }
        }
        Unsubscribe();
    }

    private void Unsubscribe()
    {
        _feature.StateChanged -= OnFeatureStateChanged;
        if (_node != null) _node.Changed -= OnNodeActivityChanged;
    }

    /// <inheritdoc/>
    public void Dispose() => Unsubscribe();
}
