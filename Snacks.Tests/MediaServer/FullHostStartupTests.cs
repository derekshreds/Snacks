using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Snacks.MediaServer;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Realtime.Node;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary> Runs alone: the real program sets process-wide state (environment, Serilog's global logger, a work-dir lock). </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FullHostCollection
{
    /// <summary> The collection's name. </summary>
    public const string Name = "Full host";
}

/// <summary>
///     The real <c>Program.cs</c> — the transcoder's registrations, the node playback side and the whole module — built
///     and started in this process on a fresh work directory, every hosted service under a time bound: a dependency cycle like the
///     one that once hung startup (ClusterService → TranscodingService → the module's hooks → ClusterService) hangs here instead of in
///     a user's app. The host is caught as it is built (the <c>Microsoft.Extensions.Hosting</c> diagnostic source, as
///     <c>WebApplicationFactory</c> does); then every module service the container knows is resolved, the media server is turned on
///     and off, and the host stops — each under its own bound.
/// </summary>
[Collection(FullHostCollection.Name)]
public sealed class FullHostStartupTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly TimeSpan StartBound = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan StepBound  = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task The_real_program_starts_every_hosted_service_resolves_the_module_turns_it_on_and_off_and_stops()
    {
        var work = Directory.CreateTempSubdirectory("snacks-fullhost-");
        string[] variables = ["SNACKS_WORK_DIR", "ASPNETCORE_URLS"];
        var saved = variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        var logger = Serilog.Log.Logger;
        var built = new TaskCompletionSource<IHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mainThread = 0;
        using var catcher = new HostCatcher(() => Volatile.Read(ref mainThread), built);
        using var listening = DiagnosticListener.AllListeners.Subscribe(catcher);
        IHost? host = null;
        var clock = Stopwatch.StartNew();
        try
        {
            var port = FreePort();
            Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", work.FullName);
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://127.0.0.1:{port}");
            var entry = typeof(Snacks.Services.ClusterService).Assembly.EntryPoint!;
            var main = new Thread(() =>
            {
                Volatile.Write(ref mainThread, Environment.CurrentManagedThreadId);
                try
                {
                    // The application is Snacks, not the test host (its controllers are the application part).
                    entry.Invoke(null, [new[] { "--applicationName", entry.DeclaringType!.Assembly.GetName().Name! }]);
                    exited.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    exited.TrySetResult(ex);
                }
            }) { IsBackground = true, Name = "Program.Main (full host test)" };
            main.Start();

            // Built, then started: ApplicationStarted fires once every hosted service's StartAsync returned.
            var first = await Task.WhenAny(built.Task, exited.Task).WaitAsync(StartBound);
            first.Should().BeSameAs(built.Task, "the program builds its host (it exited first: {0})", first == exited.Task ? await exited.Task : null);
            host = await built.Task;
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
                (await Task.WhenAny(started.Task, exited.Task).WaitAsync(StartBound)).Should().BeSameAs(started.Task, "every hosted service started");
            output.WriteLine($"started in {clock.Elapsed.TotalSeconds:0.00} s");

            var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
            hosted.Should().Contain([typeof(MediaServerStartupService), typeof(NodePlaybackRuntime), typeof(NodeChunkService), typeof(MediaJobService),
                                     typeof(Snacks.Services.ClusterService)], "the full registration: transcoder, node side and module");
            using (var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = StepBound })
                (await client.GetAsync("api/health")).StatusCode.Should().Be(HttpStatusCode.OK);

            // Every module service the container knows resolves (the playback graph included), on another thread under a bound.
            var known = host.Services.GetRequiredService<IServiceProviderIsService>();
            var types = typeof(MediaServerFeature).Assembly.GetTypes()
                                                  .Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
                                                              && t.Namespace?.StartsWith("Snacks.MediaServer", StringComparison.Ordinal) == true && known.IsService(t))
                                                  .ToList();
            types.Should().Contain([typeof(TranscoderServices), typeof(MediaServerPeers)]);
            var resolved = await Task.Run(() => types.Count(t => host.Services.GetService(t) != null)).WaitAsync(StepBound);
            resolved.Should().Be(types.Count);
            output.WriteLine($"{hosted.Count} hosted services; {types.Count} module services resolved at {clock.Elapsed.TotalSeconds:0.00} s");

            // The media server on (its workers start: database, libraries, jobs, playback) and off again.
            var feature  = host.Services.GetRequiredService<MediaServerFeature>();
            var settings = host.Services.GetRequiredService<MediaServerSettingsStore>();
            await SwitchAsync(settings, feature, enabled: true).WaitAsync(StepBound);
            feature.State.Should().Be(MediaServerState.On);
            output.WriteLine($"media server on at {clock.Elapsed.TotalSeconds:0.00} s");
            await SwitchAsync(settings, feature, enabled: false).WaitAsync(StepBound);
            feature.State.Should().Be(MediaServerState.Off);

            lifetime.StopApplication();
            (await exited.Task.WaitAsync(StepBound)).Should().BeNull("the program stops cleanly");
            output.WriteLine($"off and stopped at {clock.Elapsed.TotalSeconds:0.00} s");
        }
        finally
        {
            if (host != null && !exited.Task.IsCompleted)
            {
                host.Services.GetService<IHostApplicationLifetime>()?.StopApplication();
                try { await exited.Task.WaitAsync(StepBound); } catch (TimeoutException) { /* reported by the assertion above */ }
            }
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
            Serilog.Log.Logger = logger;
            try { work.Delete(recursive: true); } catch (IOException) { /* the work-dir lock is released at process exit */ }
        }
    }

    private static async Task SwitchAsync(MediaServerSettingsStore settings, MediaServerFeature feature, bool enabled)
    {
        var next = settings.Current.Clone();
        next.Enabled = enabled;
        settings.Save(next);
        await feature.ApplyAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary> Catches the host the program's own thread builds (other tests build hosts too, on other threads). </summary>
    private sealed class HostCatcher(Func<int> mainThread, TaskCompletionSource<IHost> built)
        : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name != "Microsoft.Extensions.Hosting") return;
            lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == "HostBuilt" && value.Value is IHost host && Environment.CurrentManagedThreadId == mainThread()) built.TrySetResult(host);
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                foreach (var subscription in _subscriptions) subscription.Dispose();
                _subscriptions.Clear();
            }
        }
    }
}
