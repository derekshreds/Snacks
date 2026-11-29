using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Slots;
using Snacks.Tests.Fixtures;

namespace Snacks.Tests.Cluster;

/// <summary>
///     A <see cref="ClusterService"/> built without its constructor's dependency graph, for tests of its configuration and
///     heartbeat paths. Every collection and semaphore field gets a fresh instance (field initializers
///     do not run on an uninitialized object), the discovery service is real — over the same node registry and the given HTTP
///     client factory — and so is the transcoding service, over an in-memory database. The repositories, notifications and
///     integrations stay null: the paths under test never reach them while every node answers or stays within its timeout.
/// </summary>
internal sealed class ClusterServiceShell : IDisposable
{
    private readonly InMemoryDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("snacks-cluster-shell-").FullName;

    /// <summary> Builds the shell around <paramref name="config"/>. </summary>
    /// <param name="config"> The configuration in effect. </param>
    /// <param name="httpClientFactory"> Clients for heartbeat probes (default: plain clients). </param>
    /// <param name="hub"> The SignalR hub context (default: one that drops every message). </param>
    public ClusterServiceShell(ClusterConfig config, IHttpClientFactory? httpClientFactory = null, IHubContext<TranscodingHub>? hub = null)
    {
        Service = (ClusterService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterService));
        foreach (var field in typeof(ClusterService).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
        {
            if (field.GetValue(Service) != null) continue;
            var type = field.FieldType;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ConcurrentDictionary<,>))
                field.SetValue(Service, Activator.CreateInstance(type));
            else if (type == typeof(SemaphoreSlim))
                field.SetValue(Service, new SemaphoreSlim(1, 1));
            else if (type == typeof(object))
                field.SetValue(Service, new object());
        }

        var hubContext = hub ?? new NullHubContext();
        Transcoding = new TranscodingService(new FileService(), new FfprobeService(), new NullHubContext(), _db.CreateRepository());
        Discovery   = new ClusterDiscoveryService(config, hubContext, httpClientFactory ?? new PlainClients(), Transcoding,
                                                  new FfmpegCapabilityService(), Nodes);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recovered.SetResult();

        Set("_config", config);
        Set("_configPath", ConfigPath);
        Set("_nodeSettingsConfig", new NodeSettingsConfig());
        Set("_jsonOptions", new JsonSerializerOptions { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Set("_hubContext", hubContext);
        Set("_transcodingService", Transcoding);
        Set("_discovery", Discovery);
        Set("_nodeJobs", RuntimeHelpers.GetUninitializedObject(typeof(ClusterNodeJobService)));
        Set("_recoveryComplete", recovered);
        Set("_slotLedger", new SlotLedger((_, _) => 1, (_, _) => 1, null, _ => { }));
    }

    /// <summary> The service under test. </summary>
    public ClusterService Service { get; }

    /// <summary> Its real transcoding service. </summary>
    public TranscodingService Transcoding { get; }

    /// <summary> Its real discovery service. </summary>
    public ClusterDiscoveryService Discovery { get; }

    /// <summary> Its node registry (shared with <see cref="Discovery"/>). </summary>
    public ConcurrentDictionary<string, ClusterNode> Nodes => (ConcurrentDictionary<string, ClusterNode>)Get("_nodes")!;

    /// <summary> Where it saves <c>cluster.json</c>. </summary>
    public string ConfigPath => Path.Combine(_dir, "cluster.json");

    /// <summary> Sets a private field. </summary>
    public void Set(string field, object? value)
        => typeof(ClusterService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Service, value);

    /// <summary> Reads a private field. </summary>
    public object? Get(string field)
        => typeof(ClusterService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Service);

    /// <summary> Calls a private method. </summary>
    public object? Invoke(string method, params object?[] args)
        => typeof(ClusterService).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Service, args);

    /// <inheritdoc/>
    public void Dispose()
    {
        Transcoding.Dispose();
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class PlainClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
