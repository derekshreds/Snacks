using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.MediaServer.Playback;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary> A library-file stand-in for media-source tokens. </summary>
internal sealed class FakeMediaSourceCatalog : IMediaSourceCatalog
{
    private readonly Dictionary<int, MediaSourceCatalogFile> _files = new();

    public int Lookups { get; private set; }

    /// <summary> Registers <paramref name="input"/> as a library file under <paramref name="root"/>. </summary>
    public void Add(PlaybackInput input, string root, bool missing = false)
        => _files[input.Version.FileId] = new MediaSourceCatalogFile(input.Path, input.Version.Size, input.Version.Mtime, missing, [root]);

    public void Set(int fileId, MediaSourceCatalogFile file) => _files[fileId] = file;

    public Task<MediaSourceCatalogFile?> FindAsync(int fileId, CancellationToken cancellationToken)
    {
        Lookups++;
        return Task.FromResult(_files.GetValueOrDefault(fileId));
    }
}

/// <summary> A <see cref="ClusterService"/> with only the configuration (what <see cref="ClusterAuthFilter"/> reads). </summary>
internal static class ClusterServiceStub
{
    public static ClusterService WithConfig(ClusterConfig config)
    {
        var cluster = (ClusterService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterService));
        typeof(ClusterService).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cluster, config);
        return cluster;
    }
}

/// <summary>
///     A cluster "master" for chunk tests: a real Kestrel host (<see cref="MediaServerWebHost"/>) with the media server
///     enabled and a fake library catalog, serving <c>api/cluster/media-source/{token}</c>. Call inside a
///     <see cref="TempWorkDir"/> scope (its sources must lie under <c>{work}/uploads</c>, the transcoder's allowlist root).
/// </summary>
internal sealed class MasterHarness : IAsyncDisposable
{
    private MasterHarness(MediaServerWebHost host, FakeMediaSourceCatalog catalog)
    {
        Host    = host;
        Catalog = catalog;
    }

    public MediaServerWebHost Host { get; }

    public FakeMediaSourceCatalog Catalog { get; }

    public ClusterMediaSourceTokens Tokens => Host.Services.GetRequiredService<ClusterMediaSourceTokens>();

    public Uri BaseAddress => Host.Client.BaseAddress!;

    public static async Task<MasterHarness> StartAsync(bool enable = true, Action<IServiceCollection>? configure = null, string url = "http://127.0.0.1:0")
    {
        var catalog = new FakeMediaSourceCatalog();
        var host = await MediaServerWebHost.StartAsync(new FakeClusterRoleSource(), services =>
        {
            services.AddSingleton<IMediaSourceCatalog>(catalog);
            configure?.Invoke(services);
        }, url);
        if (enable)
        {
            var settings = host.Services.GetRequiredService<MediaServerSettingsStore>();
            var copy = settings.Current.Clone();
            copy.Enabled = true;
            settings.Save(copy);
            await host.Services.GetRequiredService<MediaServerFeature>().InitializeAsync();
        }
        return new MasterHarness(host, catalog);
    }

    /// <summary> Copies a generated clip under the work dir's uploads root and returns it as a playback input. </summary>
    public static PlaybackInput Library(string workDir, string sourcePath, int fileId)
    {
        var folder = Path.Combine(workDir, "uploads", "media");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileId + "-" + Path.GetFileName(sourcePath));
        if (!File.Exists(path)) File.Copy(sourcePath, path);
        var info = new FileInfo(path);
        return new PlaybackInput(new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks), path);
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

/// <summary>
///     A cluster "node" for chunk tests: a real Kestrel host with the node playback pieces (<c>AddClusterPlaybackNode</c>), the
///     gate driven by a <see cref="FakeClusterPlaybackHost"/>, <see cref="ClusterAuthFilter"/> over a stub cluster service,
///     the media server present but off (node role). Its own work directory (no <c>mediaserver.db</c> ever).
/// </summary>
internal sealed class NodeHarness : IAsyncDisposable
{
    public const string Secret = "synthetic-node-secret";

    private NodeHarness(MediaServerWebHost host, FakeClusterPlaybackHost cluster, string workDir, TestPlaybackBinaries binaries)
    {
        Host     = host;
        Cluster  = cluster;
        WorkDir  = workDir;
        Binaries = binaries;
    }

    public MediaServerWebHost Host { get; }

    public FakeClusterPlaybackHost Cluster { get; }

    public string WorkDir { get; }

    public NodePlaybackRuntime Runtime => Host.Services.GetRequiredService<NodePlaybackRuntime>();

    public NodeChunkService Chunks => Host.Services.GetRequiredService<NodeChunkService>();

    public NodeChunkOptions Options => Host.Services.GetRequiredService<NodeChunkOptions>();

    /// <summary> The ffmpeg the node's chunks run (settable while it runs; null = the real one). </summary>
    public TestPlaybackBinaries Binaries { get; }

    public Uri BaseAddress => Host.Client.BaseAddress!;

    /// <summary> A node config with the gate open (and shared storage when <paramref name="sharedRoot"/> is set). </summary>
    public static ClusterConfig OpenConfig(string? sharedRoot = null)
    {
        var config = FakeClusterPlaybackHost.OpenNode();
        config.SharedSecret = Secret;
        if (sharedRoot != null)
        {
            config.SharedStorageEnabled = true;
            config.SharedStorageInputPaths = [sharedRoot];
        }
        return config;
    }

    public static async Task<NodeHarness> StartAsync(Uri? masterUrl, PlaybackEnvironment? environment = null, bool open = true, string? sharedRoot = null,
                                                     Action<NodeChunkOptions>? tune = null, IReadOnlyList<HardwareDevice>? devices = null,
                                                     NodePlaybackOptions? options = null)
    {
        var workDir = Directory.CreateTempSubdirectory("snacks-node-").FullName;
        var cluster = new FakeClusterPlaybackHost(workDir) { MasterUrl = masterUrl?.GetLeftPart(UriPartial.Authority) };
        if (devices != null)
        {
            cluster.Devices.Clear();
            cluster.Devices.AddRange(devices);
        }
        var role = new FakeClusterRoleSource();
        role.SetNodeMode(true);
        var chunkOptions = new NodeChunkOptions();
        tune?.Invoke(chunkOptions);
        var binaries = new TestPlaybackBinaries();
        var host = await MediaServerWebHost.StartAsync(role, services =>
        {
            services.AddSingleton<IClusterPlaybackHost>(cluster);
            services.AddSingleton(options ?? NodePlaybackFakes.Options(environment ?? NodePlaybackFakes.Software));
            services.AddSingleton(chunkOptions);
            binaries.For<NodeChunkService>(services);
            services.AddClusterPlaybackNode();
            services.AddSingleton(ClusterServiceStub.WithConfig(OpenConfig()));
            services.AddScoped<ClusterAuthFilter>();
        });
        var harness = new NodeHarness(host, cluster, workDir, binaries);
        if (open) await harness.OpenAsync(sharedRoot);
        return harness;
    }

    /// <summary> Opens the gate and waits for the (stubbed) self-tests. </summary>
    public async Task OpenAsync(string? sharedRoot = null)
    {
        Cluster.Apply(OpenConfig(sharedRoot));
        await Runtime.ProbeCompletion;
    }

    /// <summary> A client of this node's chunk routes with the right (or another) secret. </summary>
    public NodeChunkClient Client(string secret = Secret) => new(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, BaseAddress, () => secret);

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        try { Directory.Delete(WorkDir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary> Builders of chunk work for tests. </summary>
internal static class ChunkWorks
{
    /// <summary> A transcode <see cref="ChunkWork"/> of <paramref name="spec"/> over <c>[k, k + m)</c>. </summary>
    public static ChunkWork Transcode(PlaybackInput input, SegmentPlan plan, VideoTranscodeSpec spec, int k, int m, double? seekPreroll = null)
        => new()
        {
            Id          = ChunkWork.NewId(),
            Primary     = RenditionDescriptor.ForTranscode(input, plan, spec, "ffmpeg version synthetic"),
            Start       = k,
            End         = k + m,
            SeekPreroll = seekPreroll,
        };

    /// <summary> The producer of <paramref name="encoder"/> in <paramref name="environment"/>. </summary>
    public static NodeChunkProducer Producer(PlaybackEnvironment environment, string encoder = PlaybackEncoders.Libx264)
        => new() { SignatureId = environment.SignatureOf(encoder).Id, Encoder = encoder, DeviceId = ClusterPlaybackProtocol.ClusterDeviceOf(encoder)! };

    /// <summary> A plain libx264 640×360 rung. </summary>
    public static VideoTranscodeSpec Spec360(string encoder = PlaybackEncoders.Libx264) => new()
    {
        Encoder = encoder, Width = 640, Height = 360, Bitrate = 800_000, Level = encoder == PlaybackEncoders.VideoToolboxHevc ? "3.0" : "3.0",
    };

    /// <summary> A wire work for a token source. </summary>
    public static NodeChunkWork Wire(ChunkWork work, PlaybackEnvironment environment, string? token = null, string? sharedPath = null, byte[]? sup = null,
                                     double supOffset = 0, TimeSpan? deadline = null)
        => NodeChunkWire.Create(work, Producer(environment, work.Primary.Transcode!.Encoder), new NodeChunkSource { MediaSourceToken = token, SharedPath = sharedPath },
                                sup, supOffset, deadline ?? TimeSpan.FromSeconds(120));
}
