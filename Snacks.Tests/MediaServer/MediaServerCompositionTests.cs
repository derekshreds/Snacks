using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Playback;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     The module composed with the real <see cref="ClusterServiceRoleSource"/>: the transcoder's
///     <see cref="ClusterService"/> depends (through <see cref="TranscodingService"/>) on the module's
///     <see cref="IMediaFileEvents"/> sink, which depends on <see cref="MediaServerFeature"/> and its role
///     source. The role source must not need <see cref="ClusterService"/> while that is being constructed —
///     the cycle hung the real app at startup. The stand-in <see cref="ClusterService"/> factory turns a
///     re-entrant request into an exception (instead of unbounded recursion) so a regression fails cleanly. The module's
///     registrations bind their own options instances to the settings and keep a host's, and take the host's one TimeProvider.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaServerCompositionTests
{
    [ThreadStatic] private static bool _constructingCluster;

    [Fact]
    public void ClusterService_can_be_constructed_while_it_depends_on_the_modules_file_event_sink()
    {
        using var work = new TempWorkDir();
        var services = new ServiceCollection();
        services.AddSingleton<FileService>();
        services.AddSingleton<ConfigFileService>();
        services.AddSingleton<AuthService>();
        services.AddSingleton(sp =>
        {
            if (_constructingCluster)
                throw new InvalidOperationException("ClusterService was requested while it was being constructed (dependency cycle).");
            _constructingCluster = true;
            try
            {
                // ClusterService → TranscodingService → IMediaFileEvents / IPlaybackLeaseRegistry.
                _ = sp.GetRequiredService<IMediaFileEvents>();
                _ = sp.GetRequiredService<IPlaybackLeaseRegistry>();
                return NodeClusterService();
            }
            finally
            {
                _constructingCluster = false;
            }
        });
        services.TryAddSingleton<IMediaFileEvents, NullMediaFileEvents>();
        services.TryAddSingleton<IPlaybackLeaseRegistry, NullPlaybackLeaseRegistry>();
        services.AddSnacksMediaServer();
        using var provider = services.BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<ClusterService>();

        resolve.Should().NotThrow();
        provider.GetRequiredService<IClusterRoleSource>().Should().BeOfType<ClusterServiceRoleSource>();
        provider.GetRequiredService<MediaServerFeature>().IsNodeRole.Should().BeTrue("the role is read through to ClusterService once constructed");
    }

    [Fact]
    public void The_role_source_resolves_the_cluster_service_on_first_use_and_forwards_ConfigApplied()
    {
        var cluster  = NodeClusterService();
        var requests = 0;
        var provider = new DelegateServiceProvider(type =>
        {
            if (type != typeof(ClusterService)) return null;
            requests++;
            return cluster;
        });

        using var source = new ClusterServiceRoleSource(new TranscoderServices(provider));
        var changes = 0;
        source.RoleChanged += () => changes++;
        requests.Should().Be(0, "constructing and subscribing must not resolve ClusterService");

        source.IsNodeMode.Should().BeTrue();
        source.IsNodeMode.Should().BeTrue();
        requests.Should().Be(1);

        typeof(ClusterService).GetMethod("RaiseConfigApplied", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cluster, null);
        changes.Should().Be(1, "ConfigApplied is forwarded once subscribed");
    }

    private static ClusterService NodeClusterService()
    {
        var cluster = (ClusterService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterService));
        typeof(ClusterService).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cluster, new ClusterConfig { Enabled = true, Role = "node" });
        // The container disposes it; Dispose() needs the dispatch lock.
        typeof(ClusterService).GetField("_dispatchLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cluster, new SemaphoreSlim(1, 1));
        return cluster;
    }

    private sealed class DelegateServiceProvider(Func<Type, object?> resolve) : IServiceProvider
    {
        public object? GetService(Type serviceType) => resolve(serviceType);
    }

    /// <summary>
    ///     The media server takes its clocks from the HOST's registered <see cref="TimeProvider"/>: a held playback request's timers — its
    ///     early "preparing" mark, its need-now bound and its re-checks — must not run on the system clock whatever a host registered, or a
    ///     test driving the host with its own clock still has real-time holds. The host provides ONE TimeProvider and every host-available
    ///     component receives it.
    /// </summary>
    [Fact]
    public void A_held_playback_request_runs_on_the_hosts_TimeProvider_and_on_the_systems_without_one()
    {
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));

        var clock = new ManualHoldTime();
        var hosted = new ServiceCollection();
        hosted.AddLogging();
        hosted.AddSingleton(store);
        hosted.AddSingleton<TimeProvider>(clock);
        hosted.AddMediaPlayback();
        using (var provider = hosted.BuildServiceProvider())
        {
            provider.GetServices<TimeProvider>().Should().ContainSingle("the host registers one TimeProvider");
            provider.GetRequiredService<PlaybackEngineOptions>().HoldTime.Should()
                .BeSameAs(clock, "a held request's timers run on the host's provider (its early mark, need-now bound and re-checks)");
        }

        var bare = new ServiceCollection();
        bare.AddLogging();
        bare.AddSingleton(store);
        bare.AddMediaPlayback();
        using var plain = bare.BuildServiceProvider();
        var hold = plain.GetRequiredService<PlaybackEngineOptions>().HoldTime;
        if (plain.GetService<TimeProvider>() is { } registered) hold.Should().BeSameAs(registered, "the module's own registration is the host's provider");
        else hold.Should().BeNull("no provider at all: the hold falls back to the system's (PlaybackScheduler.Requests.cs)");
    }

    [Fact]
    public void The_modules_registrations_bind_their_own_options_instances_and_keep_a_hosts()
    {
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        var next = store.Current.Clone();
        next.AccessTokenLifetimeMinutes = 3;
        next.PlaybackLeaseSeconds = 45;
        next.PlaybackStallTimeoutSeconds = 90;
        next.ClusterNodeSegmentTimeoutSeconds = 40;
        next.PinLockoutFreeFailures = 1;
        store.Save(next);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddMediaAccounts();
        services.AddMediaPlayback();
        services.AddMediaRealtime();
        using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredService<PlayerAccountOptions>().AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(3));
            provider.GetRequiredService<PlaybackSessionOptions>().Lease.Should().Be(TimeSpan.FromSeconds(45));
            provider.GetRequiredService<PlaybackEngineOptions>().StallTimeout.Should().Be(TimeSpan.FromSeconds(90));
            provider.GetRequiredService<RemoteChunkExecutorOptions>().StallMargin.Should().Be(TimeSpan.FromSeconds(40));
            var pin = provider.GetRequiredKeyedService<AttemptThrottle>(PlayerAccountService.PinThrottleKey);
            pin.TryBegin("pin:1:2").Allowed.Should().BeTrue("the first wrong PIN is tried");
            pin.TryBegin("pin:1:2").Allowed.Should().BeFalse("one free failure: the PIN throttle locks after it");
            var signIn = provider.GetRequiredService<AttemptThrottle>();
            signIn.TryBegin("login-user:x").Allowed.Should().BeTrue();
            signIn.TryBegin("login-user:x").Allowed.Should().BeTrue("the sign-in throttle keeps its own options (3 free failures)");
        }

        var own = new PlaybackSessionOptions();
        var hosted = new ServiceCollection();
        hosted.AddLogging();
        hosted.AddSingleton(store);
        hosted.AddSingleton(own);
        hosted.AddMediaPlayback();
        using var hostedProvider = hosted.BuildServiceProvider();
        hostedProvider.GetRequiredService<PlaybackSessionOptions>().Should().BeSameAs(own);
        own.Lease.Should().Be(TimeSpan.FromSeconds(60), "a host's own instance is never bound");
    }
}
