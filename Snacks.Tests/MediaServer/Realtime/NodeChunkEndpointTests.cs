using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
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
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The node's <c>api/cluster/media-chunks</c> routes over real HTTP — the security matrix (closed gate, missing or
///     wrong secret, malformed ids and indexes, oversized bodies), the caps (<c>503 busy</c> with the reason the master reads),
///     the refusals (signature, capability, source), long-poll semantics, cancellation (the ffmpeg process is gone), the gate
///     closing, output TTL and deadlines — with stand-in producers (shell scripts) so no real encode is needed. Synthetic names.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class NodeChunkEndpointTests : IDisposable
{
    private readonly string _scripts = Directory.CreateTempSubdirectory("snacks-node-scripts-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_scripts, recursive: true); } catch { /* best effort */ }
    }

    /// <summary> A producer stand-in: a bash script (POSIX only, like every real-ffmpeg suite). </summary>
    private string Script(string name, string body)
    {
        var path = Path.Combine(_scripts, name + ".sh");
        File.WriteAllText(path, "#!/bin/bash\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private string Hang => Script("hang", "exec sleep 120");

    /// <summary> Prints its argv (the source URL included) to stderr and fails. </summary>
    private string Fail => Script("fail", "echo \"synthetic producer failure: $*\" >&2\nexit 1");

    private static SegmentPlan Plan()
    {
        var index = new KeyframeIndex { FileId = 9, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = [0, 4, 8, 12, 16, 20] };
        return SegmentPlanner.Plan(index, 24, SegmentPlanMode.Copy, 25);
    }

    /// <summary> A small file under the node's shared root standing in for a source (the stand-in producers never read it). </summary>
    private static PlaybackInput Source(string root, int fileId = 9)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, $"synthetic-{fileId}.mkv");
        if (!File.Exists(path)) File.WriteAllBytes(path, new byte[4096]);
        var info = new FileInfo(path);
        return new PlaybackInput(new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks), path);
    }

    private static NodeChunkWork SharedWork(PlaybackInput input, VideoTranscodeSpec? spec = null, PlaybackEnvironment? environment = null, int k = 1, int m = 2,
                                            int deadline = 120)
        => ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), spec ?? ChunkWorks.Spec360(), k, m), environment ?? NodePlaybackFakes.Software,
                           sharedPath: input.Path, deadline: TimeSpan.FromSeconds(deadline));

    private static HttpRequestMessage Post(NodeHarness node, NodeChunkWork? work, string? secret = NodeHarness.Secret, string? rawBody = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(node.BaseAddress, "api/cluster/media-chunks"))
        {
            Content = rawBody != null ? new StringContent(rawBody, Encoding.UTF8, "application/json") : JsonContent.Create(work, options: NodeChunkWire.Json),
        };
        if (secret != null) request.Headers.Add("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(secret));
        return request;
    }

    private static HttpRequestMessage Get(NodeHarness node, string relative, string? secret = NodeHarness.Secret, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri(node.BaseAddress, relative));
        if (secret != null) request.Headers.Add("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(secret));
        return request;
    }

    private static async Task<(HttpStatusCode Status, NodeChunkErrorBody? Body, string Text)> SendAsync(HttpRequestMessage request)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        NodeChunkErrorBody? body = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/json" && (int)response.StatusCode >= 400)
            body = JsonSerializer.Deserialize<NodeChunkErrorBody>(text, NodeChunkWire.Json);
        return (response.StatusCode, body, text);
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static async Task<int> ProcessOfAsync(NodeHarness node)
    {
        for (var i = 0; i < 100; i++)
        {
            if (node.Chunks.ProcessIds.FirstOrDefault() is > 0 and var pid) return pid;
            await Task.Delay(50);
        }
        throw new TimeoutException("the producer never started");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int milliseconds = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(25);
        condition().Should().BeTrue($"within {milliseconds} ms");
    }

    /******************************************************************
     *  Security matrix
     ******************************************************************/

    [Fact]
    public async Task A_closed_gate_answers_404_on_every_route_with_or_without_the_secret_and_touches_nothing()
    {
        using var work = new TempWorkDir();
        await using var node = await NodeHarness.StartAsync(masterUrl: null, open: false);
        var id = ChunkWork.NewId();
        foreach (var secret in new[] { NodeHarness.Secret, "wrong-secret", null })
        {
            (await SendAsync(Post(node, null, secret, rawBody: "{}"))).Status.Should().Be(HttpStatusCode.NotFound);
            (await SendAsync(Get(node, $"api/cluster/media-chunks/{id}", secret))).Status.Should().Be(HttpStatusCode.NotFound);
            (await SendAsync(Get(node, $"api/cluster/media-chunks/{id}/init", secret))).Status.Should().Be(HttpStatusCode.NotFound);
            (await SendAsync(Get(node, $"api/cluster/media-chunks/{id}/segments/1", secret))).Status.Should().Be(HttpStatusCode.NotFound);
            (await SendAsync(Get(node, $"api/cluster/media-chunks/{id}", secret, HttpMethod.Delete))).Status.Should().Be(HttpStatusCode.NotFound);
        }
        Directory.Exists(node.Chunks.Folder).Should().BeFalse("a closed gate never creates the chunk folder");
        Directory.EnumerateFileSystemEntries(node.WorkDir, "*", SearchOption.AllDirectories).Should().BeEmpty("nothing at all is written while closed");
        node.Host.Services.GetRequiredService<MediaServerFeature>().IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task An_open_gate_needs_the_cluster_secret()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;
        var id = ChunkWork.NewId();
        foreach (var secret in new[] { null, "wrong-secret", "" })
        {
            (await SendAsync(Post(node, SharedWork(Source(root)), secret))).Status.Should().Be(HttpStatusCode.Unauthorized);
            (await SendAsync(Get(node, $"api/cluster/media-chunks/{id}/init", secret))).Status.Should().Be(HttpStatusCode.Unauthorized);
            (await SendAsync(Get(node, $"api/cluster/media-chunks/{id}", secret, HttpMethod.Delete))).Status.Should().Be(HttpStatusCode.Unauthorized);
        }
        node.Chunks.Count.Should().Be(0);
        var accepted = await SendAsync(Post(node, SharedWork(Source(root))));
        accepted.Status.Should().Be(HttpStatusCode.Accepted, accepted.Text);
        accepted.Text.Should().NotContain(NodeHarness.Secret).And.NotContain(root);
    }

    [Theory]
    [InlineData("api/cluster/media-chunks/mc_short/init")]
    [InlineData("api/cluster/media-chunks/MC_AAAAAAAAAAAAAAAAAAAAAA/init")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAA.%2e/init")]
    [InlineData("api/cluster/media-chunks/..%2F..%2Fconfig/init")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA%00/init")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/segments/-1")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/segments/1e3")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/segments/9999999")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/segments/..%2F..%2Finit")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/segments/１")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/init?wait=21")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA/init?wait=-1")]
    [InlineData("api/cluster/media-chunks/mc_AAAAAAAAAAAAAAAAAAAAAA?wait=x")]
    public async Task Malformed_chunk_ids_segment_indexes_and_waits_are_refused_before_any_filesystem_use(string relative)
    {
        using var work = new TempWorkDir();
        await using var node = await NodeHarness.StartAsync(masterUrl: null);
        var (status, body, text) = await SendAsync(Get(node, relative));
        status.Should().Be(HttpStatusCode.BadRequest, text);
        // The action's own refusal (with the error envelope), or Kestrel's for a path it never routes (a NUL).
        if (!relative.Contains("%00")) body!.Error.Should().Be(NodeChunkErrors.BadRequest, "the validators answer, not a lookup");
        Directory.Exists(node.Chunks.Folder).Should().BeFalse("no request reached the filesystem");
        Directory.EnumerateFileSystemEntries(node.WorkDir).Select(Path.GetFileName).Should().BeEquivalentTo(["config"], "only the self-test state exists");
    }

    [Fact]
    public async Task Oversized_and_malformed_bodies_are_refused()
    {
        using var work = new TempWorkDir();
        await using var node = await NodeHarness.StartAsync(masterUrl: null);
        // Announce a body over 4 MB and send none of it: the node answers 413 at once (never reads, never buffers it).
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(node.BaseAddress.Host, node.BaseAddress.Port);
            await using var stream = tcp.GetStream();
            var head = "POST /api/cluster/media-chunks HTTP/1.1\r\nHost: " + node.BaseAddress.Authority + "\r\nX-Snacks-Secret: "
                       + ClusterAuthFilter.EncodeSecretForHeader(NodeHarness.Secret) + "\r\nContent-Type: application/json\r\nContent-Length: "
                       + (NodeChunkLimits.MaxBodyBytes + 1) + "\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            (await reader.ReadLineAsync(timeout.Token)).Should().StartWith("HTTP/1.1 413");
        }
        // And a body over the limit sent in full (chunked, no length) is cut off with 413 too.
        using (var client = new HttpClient())
        {
            var request = Post(node, null, rawBody: "x");
            request.Content = new StreamContent(new MemoryStream(new byte[NodeChunkLimits.MaxBodyBytes + 4096]));
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Headers.TransferEncodingChunked = true;
            try
            {
                using var response = await client.SendAsync(request);
                response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            }
            catch (HttpRequestException)
            {
                // The node answered and closed while the upload was still going: refused either way.
            }
        }
        (await SendAsync(Post(node, null, rawBody: "{not json"))).Should().Match<(HttpStatusCode Status, NodeChunkErrorBody? Body, string Text)>(
            r => r.Status == HttpStatusCode.BadRequest && r.Body!.Error == NodeChunkErrors.BadRequest);
        (await SendAsync(Post(node, null, rawBody: ""))).Status.Should().Be(HttpStatusCode.BadRequest);
        (await SendAsync(Post(node, null, rawBody: "[]"))).Status.Should().Be(HttpStatusCode.BadRequest);
        node.Chunks.Count.Should().Be(0);
    }

    /******************************************************************
     *  Caps
     ******************************************************************/

    [Fact]
    public async Task Caps_answer_503_busy_with_the_reason_the_master_reads()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;
        node.Runtime.MaxConcurrentChunks.Should().Be(1, "the software node advertises cpu × 1");

        var first = SharedWork(Source(root));
        (await SendAsync(Post(node, first))).Status.Should().Be(HttpStatusCode.Accepted);
        var again = await SendAsync(Post(node, first));
        again.Status.Should().Be(HttpStatusCode.Accepted, "a repeated POST of a known chunk starts nothing new");
        again.Text.Should().Contain("\"existing\":true");
        var second = await SendAsync(Post(node, SharedWork(Source(root))));
        second.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        second.Body!.Should().Match<NodeChunkErrorBody>(b => b.Error == NodeChunkErrors.Busy && b.Reason == NodeChunkBusyReasons.Chunks);
        node.Chunks.Running.Should().Be(1);
        await node.Chunks.CancelAsync(first.ChunkId);

        // A device whose session limit binds below its playback cap.
        var limited = NodeHarness.OpenConfig(root);
        limited.PlaybackDevices = new() { ["cpu"] = new PlaybackDeviceSetting { MaxConcurrency = 2, MaxSessions = 1 } };
        node.Cluster.Apply(limited);
        node.Runtime.MaxConcurrentChunks.Should().Be(2);
        (await SendAsync(Post(node, SharedWork(Source(root))))).Status.Should().Be(HttpStatusCode.Accepted);
        var device = await SendAsync(Post(node, SharedWork(Source(root))));
        device.Body!.Reason.Should().Be(NodeChunkBusyReasons.Device);

        // The output disk cap.
        node.Options.MaxOutputBytes = 1;
        var disk = await SendAsync(Post(node, SharedWork(Source(root))));
        disk.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        disk.Body!.Reason.Should().Be(NodeChunkBusyReasons.Disk);
    }

    [Fact]
    public async Task A_node_still_self_testing_is_busy_testing()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        var release = new TaskCompletionSource();
        var options = NodePlaybackFakes.Options(NodePlaybackFakes.Software);
        var pass = options.SelfTestOverride!;
        options.SelfTestOverride = async (registry, ct) => { await release.Task.WaitAsync(ct); await pass(registry, ct); };
        await using var node = await NodeHarness.StartAsync(masterUrl: null, open: false, options: options);
        node.Cluster.Apply(NodeHarness.OpenConfig(root));
        var busy = await SendAsync(Post(node, SharedWork(Source(root))));
        busy.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        busy.Body!.Reason.Should().Be(NodeChunkBusyReasons.Testing);
        release.SetResult();
        await node.Runtime.ProbeCompletion;
    }

    /******************************************************************
     *  Refusals the master acts on
     ******************************************************************/

    [Fact]
    public async Task Work_for_another_signature_an_unusable_encoder_or_an_unvalidated_capability_is_refused()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;

        // The producer of another build (signature id) or of an encoder this node does not offer.
        var other = new PlaybackEnvironment(NodePlaybackFakes.Software.Capabilities, "ffmpeg version other", NodePlaybackFakes.Software.Filters, "fedcba9876543210");
        (await SendAsync(Post(node, SharedWork(Source(root), environment: other)))).Body!.Error.Should().Be(NodeChunkErrors.SignatureMismatch);
        var vt = SharedWork(Source(root), ChunkWorks.Spec360(PlaybackEncoders.VideoToolboxH264), NodePlaybackFakes.VideoToolbox);
        (await SendAsync(Post(node, vt))).Body!.Error.Should().Be(NodeChunkErrors.SignatureMismatch);

        // A tone mapper the node has not validated, burn-in without an overlay, deinterlacing without bwdif.
        var mapper = await SendAsync(Post(node, SharedWork(Source(root), ChunkWorks.Spec360() with { ToneMapper = ToneMapper.VideoToolbox })));
        mapper.Body!.Should().Match<NodeChunkErrorBody>(b => b.Error == NodeChunkErrors.Unsupported);
        var deinterlace = await SendAsync(Post(node, SharedWork(Source(root), ChunkWorks.Spec360() with { Deinterlace = true })));
        node.Runtime.ToneMappers!.Mappers.Should().NotContain(m => m.Mapper == ToneMapper.Tonemapx);
        deinterlace.Body!.Error.Should().Be(NodeChunkErrors.Unsupported, "the synthetic software environment has no bwdif");

        // Another protocol build.
        var incompatible = SharedWork(Source(root));
        incompatible.CompatibilityId = "AAAAAAAAAAAAAAAAAAAAAA";
        var refused = await SendAsync(Post(node, incompatible));
        refused.Status.Should().Be(HttpStatusCode.Conflict);
        refused.Body!.Error.Should().Be(NodeChunkErrors.Incompatible);
        node.Chunks.Count.Should().Be(0, "no refused work holds a slot or a folder");
        node.Runtime.Slots.RunningTotal.Should().Be(0);
    }

    [Fact]
    public async Task A_tone_mapper_whose_filter_exists_but_never_validated_is_unsupported()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        // The node's build lists tonemapx (so the filter check passes), but its validation run fails (Linux CI parity):
        // the failure is the stub's, not the real ffmpeg's — Jellyfin's builds (the Docker image's) do validate tonemapx.
        var withFilter = new PlaybackEnvironment(NodePlaybackFakes.Software.Capabilities, NodePlaybackFakes.Software.FfmpegSignature,
                                                 new HashSet<string>(NodePlaybackFakes.Software.Filters, StringComparer.OrdinalIgnoreCase) { "tonemapx" },
                                                 NodePlaybackFakes.Software.BuildHash);
        var options = NodePlaybackFakes.Options(withFilter);
        var selfTests = options.SelfTestOverride!;
        options.SelfTestOverride = (registry, period) =>
        {
            registry.ToneMapperRunOverride = (mapper, consumer, _) => Task.FromResult(new Snacks.MediaServer.Playback.Encoders.ToneMapperValidation(
                ToneMappers.Name(mapper), consumer, mapper != ToneMapper.Tonemapx, 64, 192, mapper == ToneMapper.Tonemapx ? "synthetic failure" : null, DateTime.UtcNow, 1));
            return selfTests(registry, period);
        };
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root, options: options);
        node.Binaries.Ffmpeg = Hang;
        node.Runtime.ToneMappers!.Mappers.Should().NotContain(m => m.Mapper == ToneMapper.Tonemapx, "precondition: never validated");
        var refused = await SendAsync(Post(node, SharedWork(Source(root), ChunkWorks.Spec360() with { ToneMapper = ToneMapper.Tonemapx }, withFilter)));
        refused.Body!.Error.Should().Be(NodeChunkErrors.Unsupported, "only validated mappers run: the mapper is in the key and never substituted");
        node.Chunks.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_unusable_encoder_is_a_signature_mismatch()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root, options: NodePlaybackFakes.Options(NodePlaybackFakes.Software, pass: false));
        var refused = await SendAsync(Post(node, SharedWork(Source(root))));
        refused.Body!.Error.Should().Be(NodeChunkErrors.SignatureMismatch);
    }

    [Fact]
    public async Task Shared_paths_outside_the_allowlist_or_of_another_version_are_refused()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        var outside = Path.Combine(work.Path, "elsewhere");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        var foreign = await SendAsync(Post(node, SharedWork(Source(outside))));
        foreign.Status.Should().Be(HttpStatusCode.Conflict);
        foreign.Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable);
        foreign.Text.Should().NotContain(outside, "no path is echoed");

        var input = Source(root);
        var changed = SharedWork(input with { Version = input.Version with { Size = input.Version.Size + 1 } });
        (await SendAsync(Post(node, changed))).Body!.Error.Should().Be(NodeChunkErrors.SourceChanged);

        // Shared storage off on the node: the master's path is never used.
        var off = NodeHarness.OpenConfig(root);
        off.SharedStorageEnabled = false;
        node.Cluster.Apply(off);
        (await SendAsync(Post(node, SharedWork(Source(root))))).Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable);
    }

    [Fact]
    public async Task A_token_source_needs_a_master_url_and_a_live_token_of_the_same_version()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, Source(Path.Combine(work.Path, "src")).Path, 51);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!;
        static NodeChunkWork TokenWork(PlaybackInput input, string token)
            => ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 1), NodePlaybackFakes.Software, token: token);

        await using (var lost = await NodeHarness.StartAsync(masterUrl: null))
            (await SendAsync(Post(lost, TokenWork(input, grant.Token)))).Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable, "no master URL to build the source URL from");

        await using var node = await NodeHarness.StartAsync(master.BaseAddress);
        node.Binaries.Ffmpeg = Hang;
        (await SendAsync(Post(node, TokenWork(input, (grant.Token[0] == 'Q' ? "R" : "Q") + grant.Token[1..])))).Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable, "an unknown token reads as 404");
        var accepted = TokenWork(input, grant.Token);
        (await SendAsync(Post(node, accepted))).Status.Should().Be(HttpStatusCode.Accepted);
        await node.Chunks.CancelAsync(accepted.ChunkId);

        // The file changes on disk: the node's pre-flight HEAD gets the master's 409.
        File.SetLastWriteTimeUtc(input.Path, DateTime.UtcNow.AddMinutes(-3));
        var fresh = await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
        fresh.Failure.Should().Be(MediaSourceIssueFailure.SourceChanged, "the master refuses to issue for a version that is gone");
        var refused = await SendAsync(Post(node, TokenWork(input, grant.Token)));
        refused.Body!.Error.Should().Be(NodeChunkErrors.SourceChanged);
        refused.Text.Should().NotContain(grant.Token);
    }

    /******************************************************************
     *  Long-poll, cancellation, failure, gate close
     ******************************************************************/

    [Fact]
    public async Task Long_polls_wait_then_answer_204_and_delete_kills_the_producer_at_once()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;
        var activity = node.Host.Services.GetRequiredService<NodePlaybackActivity>();
        var chunk = SharedWork(Source(root), k: 1, m: 2);
        (await SendAsync(Post(node, chunk))).Status.Should().Be(HttpStatusCode.Accepted);
        var pid = await ProcessOfAsync(node);
        activity.ActiveChunks.Should().Be(1, "a running chunk lowers batch priority on the node");
        node.Runtime.Slots.Running("cpu").Should().Be(1);
        Directory.Exists(Path.Combine(node.Chunks.Folder, chunk.ChunkId)).Should().BeTrue();

        var clock = Stopwatch.StartNew();
        using var client = new HttpClient();
        using (var notYet = await client.SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/init?wait=1")))
        {
            notYet.StatusCode.Should().Be(HttpStatusCode.NoContent);
            notYet.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.Zero);
            clock.ElapsedMilliseconds.Should().BeInRange(900, 8000, "a long-poll waits for its wait");
        }
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/segments/0?wait=0"))).Status.Should().Be(HttpStatusCode.NotFound, "segment 0 is not in [1, 3)");
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/segments/3?wait=0"))).Status.Should().Be(HttpStatusCode.NotFound);
        var status = await node.Client().GetStatusAsync(chunk.ChunkId, TimeSpan.Zero, CancellationToken.None);
        status!.Should().Match<NodeChunkStatusDto>(s => s.State == "running" && s.Start == 1 && s.End == 3 && !s.Init && s.Segments.Count == 0);

        // A long-poll in flight when the master cancels.
        var waiting = client.SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/segments/1?wait=20"));
        await Task.Delay(200);
        var kill = Stopwatch.StartNew();
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}", method: HttpMethod.Delete))).Status.Should().Be(HttpStatusCode.NoContent);
        await WaitUntilAsync(() => !Alive(pid), 3000);
        kill.ElapsedMilliseconds.Should().BeLessThan(3000, "cancellation kills the producer promptly");
        using (var ended = await waiting) ended.StatusCode.Should().Be(HttpStatusCode.NotFound, "the chunk is gone");
        Directory.Exists(Path.Combine(node.Chunks.Folder, chunk.ChunkId)).Should().BeFalse("its outputs are deleted");
        activity.ActiveChunks.Should().Be(0);
        node.Runtime.Slots.RunningTotal.Should().Be(0, "the playback slot is released on every exit path");
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}", method: HttpMethod.Delete))).Status.Should().Be(HttpStatusCode.NoContent, "idempotent");
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/init?wait=0"))).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_failed_chunk_answers_409_failed_with_its_outcome_and_the_token_redacted()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, Source(Path.Combine(work.Path, "src")).Path, 52);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!;
        await using var node = await NodeHarness.StartAsync(master.BaseAddress);
        node.Binaries.Ffmpeg = Fail;
        var chunk = ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 2), NodePlaybackFakes.Software, token: grant.Token);
        (await SendAsync(Post(node, chunk))).Status.Should().Be(HttpStatusCode.Accepted);

        var init = await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/init?wait=10"));
        init.Status.Should().Be(HttpStatusCode.Conflict);
        init.Body!.Error.Should().Be(NodeChunkErrors.Failed);
        init.Body.Outcome!.Kind.Should().Be("failed");
        init.Body.Outcome.Issues.Should().Contain(i => i.Kind == "ProducerFailed");
        init.Body.Outcome.StandardError.Should().Contain("synthetic producer failure").And.Contain("tok_…").And.NotContain(grant.Token, "the token is redacted from stderr");
        init.Text.Should().NotContain(grant.Token);
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/segments/2?wait=0"))).Body!.Error.Should().Be(NodeChunkErrors.Failed);
        var status = await node.Client().GetStatusAsync(chunk.ChunkId, TimeSpan.FromSeconds(5), CancellationToken.None);
        status!.State.Should().Be("ended");
        node.Runtime.Slots.RunningTotal.Should().Be(0);
    }

    /// <summary> No piece of <paramref name="token"/> of 6 characters or more is in <paramref name="text"/>. </summary>
    private static void NoPieceOf(string token, string? text, string what)
    {
        for (var i = 0; i + 6 <= token.Length; i++)
            (text ?? "").Should().NotContain(token.Substring(i, 6), $"{what} keeps no piece of the token (at {i})");
    }

    [Fact]
    public async Task A_failure_text_cut_inside_the_token_keeps_no_piece_of_it()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, Source(Path.Combine(work.Path, "src")).Path, 53);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!;
        await using var node = await NodeHarness.StartAsync(master.BaseAddress);
        // ffmpeg names the input URL in its errors; padded so the token starts at character 480 of the failure text — the 500-character
        // cut lands inside it.
        node.Binaries.Ffmpeg = Script("cut", """
            for a in "$@"; do case "$a" in http*) url="$a";; esac; done
            prefix="Error opening input file ${url%/*}/"
            pad=$((480 - 55 - ${#prefix}))
            printf '%*s' "$pad" '' | tr ' ' 'p' >&2
            echo "${prefix}${url##*/}." >&2
            exit 1
            """);
        var chunk = ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 2), NodePlaybackFakes.Software, token: grant.Token);
        (await SendAsync(Post(node, chunk))).Status.Should().Be(HttpStatusCode.Accepted);

        var init = await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/init?wait=10"));
        init.Status.Should().Be(HttpStatusCode.Conflict);
        var outcome = init.Body!.Outcome!;
        var start = outcome.Error!.IndexOf("media-source/", StringComparison.Ordinal) + "media-source/".Length;
        start.Should().BeInRange(458, 499, "unredacted, the 43-character token would have straddled the 500-character cut");
        outcome.StandardError.Should().Contain("media-source/tok_…" + grant.Token[^4..]);
        NoPieceOf(grant.Token, outcome.Error, "the cut error");
        NoPieceOf(grant.Token, outcome.StandardError, "stderr");
        foreach (var issue in outcome.Issues) NoPieceOf(grant.Token, issue.Message, "an issue");
        NoPieceOf(grant.Token, init.Text, "the response body");
    }

    [Fact]
    public void Redaction_removes_whole_and_cut_tokens_and_is_stable()
    {
        const string token = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE";
        const string other = "ZyXwVuTsRqPoNmLkJiHgFeDcBa9876543210-_ZyXwV";
        var whole = MediaSourceTokenText.Redact("open http://m:1/api/cluster/media-source/" + token + ".", token);
        whole.Should().Be("open http://m:1/api/cluster/media-source/tok_…" + token[^4..] + ".");
        MediaSourceTokenText.Redact(whole, token).Should().Be(whole, "redacting twice changes nothing");
        MediaSourceTokenText.Redact("x media-source/" + other, null).Should().Be("x media-source/tok_…" + other[^4..], "another whole token after the route");
        MediaSourceTokenText.Redact("cut at media-source/" + token[..17], null).Should().Be("cut at media-source/tok_…", "a cut token after the route: nothing of it");
        MediaSourceTokenText.Redact(token[9..] + ". next line", token).Should().Be("tok_…. next line", "a tail that starts inside the token");
        MediaSourceTokenText.Redact("ends inside " + token[..12], token).Should().Be("ends inside tok_…", "a text cut inside the token");
        MediaSourceTokenText.Redact("no token here", token).Should().Be("no token here");
    }

    [Fact]
    public async Task A_media_source_head_without_a_length_is_unavailable_not_a_changed_file()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, Source(Path.Combine(work.Path, "src")).Path, 54);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!;
        await using var node = await NodeHarness.StartAsync(master.BaseAddress);
        node.Options.SourceProbeHandler = () => new LengthlessHead();
        node.Binaries.Ffmpeg = Hang;
        var chunk = ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 1), NodePlaybackFakes.Software, token: grant.Token);
        var refused = await SendAsync(Post(node, chunk));
        refused.Status.Should().Be(HttpStatusCode.Conflict);
        refused.Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable, "a HEAD answer without a length (a proxy) says nothing about the file");
    }

    [Fact]
    public async Task A_node_with_no_ca_bundle_takes_no_https_media_source_chunk_and_says_why()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, Source(Path.Combine(work.Path, "src")).Path, 55);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Grant!;
        await using var node = await NodeHarness.StartAsync(new Uri("https://127.0.0.1:6999/"));
        node.Options.CaBundleOverride = () => null;                                    // Windows without SSL_CERT_FILE
        node.Binaries.Ffmpeg = Hang;
        var chunk = ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 1), NodePlaybackFakes.Software, token: grant.Token);

        var refused = await SendAsync(Post(node, chunk));

        refused.Status.Should().Be(HttpStatusCode.Conflict);
        refused.Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable, "the master then keeps this node off the token route, no segment is charged");
        refused.Body.Detail.Should().Contain("SSL_CERT_FILE");
        node.Chunks.Count.Should().Be(0, "nothing started");
    }

    /// <summary>
    ///     A loopback https "master" with a fresh self-signed certificate (SAN 127.0.0.1) that answers every request
    ///     <c>200</c> with <c>Content-Length</c> = <paramref name="length"/> (the media source's HEAD), counting the requests that got
    ///     past the TLS handshake.
    /// </summary>
    private sealed class TlsMediaSource : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        public TlsMediaSource(long length)
        {
            using var key = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
                                                                                              System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            // macOS: an ephemeral key must be re-imported (PKCS#12) before SslStream can use it.
            var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
                created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
            Pem = created.ExportCertificatePem();
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    System.Net.Sockets.TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (Exception) { return; }
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                await using var tls = new System.Net.Security.SslStream(client.GetStream());
                                await tls.AuthenticateAsServerAsync(certificate);
                                var buffer = new byte[8192];
                                if (await tls.ReadAsync(buffer, _stop.Token) <= 0) return;
                                Interlocked.Increment(ref _requests);
                                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n"),
                                                     _stop.Token);
                            }
                            catch (Exception) { /* the client refused the certificate, or the test is over */ }
                        }
                    });
                }
            });
        }

        /// <summary> Its certificate (PEM). </summary>
        public string Pem { get; }

        public Uri Url => new($"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

        /// <summary> Requests that got past the TLS handshake. </summary>
        public int Requests => Volatile.Read(ref _requests);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    [Fact]
    public async Task The_pre_flight_trusts_an_https_master_exactly_as_ffmpeg_will_through_the_ca_bundle_alone()
    {
        using var work = new TempWorkDir();
        var input = Source(Path.Combine(work.Path, "src"), 56);
        using var master = new TlsMediaSource(input.Version.Size);
        using var stranger = new TlsMediaSource(1);                                    // another self-signed certificate
        var theirs = Path.Combine(work.Path, "master-ca.pem");
        var others = Path.Combine(work.Path, "other-ca.pem");
        File.WriteAllText(theirs, master.Pem);
        File.WriteAllText(others, stranger.Pem);
        var bundle = others;
        await using var node = await NodeHarness.StartAsync(master.Url);
        node.Options.CaBundleOverride = () => bundle;
        node.Binaries.Ffmpeg = Hang;
        const string token = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE";

        // A bundle that does not anchor the master's certificate (what a Keychain-only trust looked like to ffmpeg): refused
        // cleanly before any slot is taken — never accepted and then failed in ffmpeg's TLS handshake.
        var first = ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 1), NodePlaybackFakes.Software, token: token);
        var refused = await SendAsync(Post(node, first));
        refused.Status.Should().Be(HttpStatusCode.Conflict);
        refused.Body!.Error.Should().Be(NodeChunkErrors.SourceUnavailable, "the master then keeps this node off the token route; no segment is charged");
        master.Requests.Should().Be(0, "the HEAD never got past the handshake");
        node.Chunks.Count.Should().Be(0);

        // The bundle that has it: trusted — through the bundle only, as this machine's own store does not know a certificate made a
        // second ago (so the pre-flight's trust really is ffmpeg's, not .NET's).
        bundle = theirs;
        var second = ChunkWorks.Wire(ChunkWorks.Transcode(input, Plan(), ChunkWorks.Spec360(), 1, 1), NodePlaybackFakes.Software, token: token);
        var accepted = await SendAsync(Post(node, second));
        accepted.Status.Should().Be(HttpStatusCode.Accepted, accepted.Text);
        master.Requests.Should().BeGreaterThan(0);
        (await SendAsync(Get(node, $"api/cluster/media-chunks/{second.ChunkId}", method: HttpMethod.Delete))).Status.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary> Answers every request 200 with a body whose length is not known (no Content-Length). </summary>
    private sealed class LengthlessHead : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Lengthless() });

        private sealed class Lengthless : HttpContent
        {
            protected override Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

            protected override bool TryComputeLength(out long length)
            {
                length = -1;
                return false;
            }
        }
    }

    [Fact]
    public async Task A_chunk_admitted_just_before_the_gate_closes_never_starts_and_leaves_no_folder()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;
        node.Options.BeforeStart = async () =>
        {
            // The gate closes between the admission and the start: its stop finds no run to wait for.
            var closed = NodeHarness.OpenConfig(root);
            closed.AcceptPlaybackChunks = false;
            node.Cluster.Apply(closed);
            await WaitUntilAsync(() => !node.Runtime.IsOpen, 5000);
            await Task.Delay(200);                                                   // the stop's own cleanup runs first
        };

        var answer = await SendAsync(Post(node, SharedWork(Source(root))));

        answer.Status.Should().Be(HttpStatusCode.NotFound, "the gate closed: the chunk is refused, not started");
        node.Chunks.Count.Should().Be(0);
        node.Chunks.ProcessIds.Should().BeEmpty("no ffmpeg was started");
        node.Runtime.Slots.RunningTotal.Should().Be(0);
        await WaitUntilAsync(() => !Directory.Exists(node.Chunks.Folder), 5000);
    }

    [Fact]
    public async Task Closing_the_gate_kills_running_chunks_and_removes_the_chunk_folder()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;
        (await SendAsync(Post(node, SharedWork(Source(root))))).Status.Should().Be(HttpStatusCode.Accepted);
        var pid = await ProcessOfAsync(node);
        Directory.Exists(node.Chunks.Folder).Should().BeTrue();

        var closed = NodeHarness.OpenConfig(root);
        closed.AcceptPlaybackChunks = false;
        node.Cluster.Apply(closed);
        await WaitUntilAsync(() => !Alive(pid), 5000);
        await WaitUntilAsync(() => !Directory.Exists(node.Chunks.Folder), 5000);
        node.Chunks.Count.Should().Be(0);
        node.Runtime.Slots.RunningTotal.Should().Be(0);
        node.Host.Services.GetRequiredService<NodePlaybackActivity>().ActiveChunks.Should().Be(0);
        (await SendAsync(Post(node, SharedWork(Source(root))))).Status.Should().Be(HttpStatusCode.NotFound, "the routes are gone with the gate");
    }

    [Fact]
    public async Task A_preference_change_cancels_the_running_chunks_of_the_old_period()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Hang;
        (await SendAsync(Post(node, SharedWork(Source(root))))).Status.Should().Be(HttpStatusCode.Accepted);
        var pid = await ProcessOfAsync(node);
        var software = NodeHarness.OpenConfig(root);
        software.PlaybackEncoder = ClusterConfig.PlaybackEncoderSoftware;
        node.Cluster.Apply(software);
        await WaitUntilAsync(() => !Alive(pid), 5000);
        // The old chunk's runner frees its device slot after its ffmpeg is gone (NodeChunkService: every exit path disposes
        // the slot), so on a loaded host the POST below could find the one slot still held and get a 503.
        await WaitUntilAsync(() => node.Runtime.Slots.RunningTotal == 0, 5000);
        await node.Runtime.ProbeCompletion;
        node.Runtime.IsOpen.Should().BeTrue("a close then an open");
        (await SendAsync(Post(node, SharedWork(Source(root))))).Status.Should().Be(HttpStatusCode.Accepted, "the new period accepts work");
    }

    /******************************************************************
     *  TTL and deadline
     ******************************************************************/

    [Fact]
    public async Task Outputs_expire_two_minutes_after_the_chunk_ended_or_was_last_read()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        var now = DateTime.UtcNow;
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root, tune: o => o.Clock = () => now);
        node.Binaries.Ffmpeg = Fail;
        var chunk = SharedWork(Source(root));
        (await SendAsync(Post(node, chunk))).Status.Should().Be(HttpStatusCode.Accepted);
        (await node.Client().GetStatusAsync(chunk.ChunkId, TimeSpan.FromSeconds(5), CancellationToken.None))!.State.Should().Be("ended");
        var folder = Path.Combine(node.Chunks.Folder, chunk.ChunkId);
        Directory.Exists(folder).Should().BeTrue();

        now += TimeSpan.FromSeconds(90);
        node.Chunks.Sweep();
        node.Chunks.Contains(chunk.ChunkId).Should().BeTrue("within the TTL");
        (await node.Client().GetStatusAsync(chunk.ChunkId, TimeSpan.Zero, CancellationToken.None)).Should().NotBeNull();   // a read extends it
        now += TimeSpan.FromSeconds(90);
        node.Chunks.Sweep();
        node.Chunks.Contains(chunk.ChunkId).Should().BeTrue("90 s after its last read");
        now += TimeSpan.FromSeconds(31);
        node.Chunks.Sweep();
        node.Chunks.Contains(chunk.ChunkId).Should().BeFalse("2 min after its last read");
        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact]
    public async Task A_chunk_past_its_deadline_is_stopped_and_answers_410()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        var now = DateTime.UtcNow;
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root, tune: o => o.Clock = () => now);
        node.Binaries.Ffmpeg = Hang;
        var chunk = SharedWork(Source(root), deadline: 5);
        (await SendAsync(Post(node, chunk))).Status.Should().Be(HttpStatusCode.Accepted);
        var pid = await ProcessOfAsync(node);
        now += TimeSpan.FromSeconds(20);
        node.Chunks.Sweep();
        Alive(pid).Should().BeTrue("within deadline + grace");
        now += TimeSpan.FromSeconds(20);
        node.Chunks.Sweep();
        await WaitUntilAsync(() => !Alive(pid), 3000);
        var stopped = await SendAsync(Get(node, $"api/cluster/media-chunks/{chunk.ChunkId}/init?wait=5"));
        stopped.Status.Should().Be(HttpStatusCode.Gone);
        stopped.Body!.Error.Should().Be(NodeChunkErrors.Stopped);
    }

    /******************************************************************
     *  Transcoder safety: invisible in the OpenAPI document
     ******************************************************************/

    [Theory]
    [InlineData(typeof(NodeMediaChunksController))]
    [InlineData(typeof(ClusterMediaSourceController))]
    public void The_cluster_playback_controllers_never_reach_the_openapi_document(Type controller)
    {
        // ApiExplorer lists a controller only with [ApiController] or an explicit IgnoreApi = false: neither, so a
        // transcoder-only install serves the same /openapi/v1.json as one without cluster playback.
        controller.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.ApiControllerAttribute), true).Should().BeEmpty();
        controller.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.ApiExplorerSettingsAttribute), true)
                  .Cast<Microsoft.AspNetCore.Mvc.ApiExplorerSettingsAttribute>().Should().NotContain(a => !a.IgnoreApi);
        controller.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RouteAttribute), true).Cast<Microsoft.AspNetCore.Mvc.RouteAttribute>()
                  .Single().Template.Should().StartWith("api/cluster/");
    }

    /******************************************************************
     *  Node with the media server off
     ******************************************************************/

    [Fact]
    public async Task A_node_runs_chunks_with_the_media_server_off_and_never_creates_mediaserver_db()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "shared");
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        node.Binaries.Ffmpeg = Fail;
        var chunk = SharedWork(Source(root));
        (await SendAsync(Post(node, chunk))).Status.Should().Be(HttpStatusCode.Accepted);
        await node.Client().GetStatusAsync(chunk.ChunkId, TimeSpan.FromSeconds(5), CancellationToken.None);
        node.Host.Services.GetRequiredService<MediaServerFeature>().IsEnabled.Should().BeFalse();
        foreach (var dir in new[] { node.WorkDir, work.Path })
            Directory.EnumerateFiles(dir, "mediaserver.db*", SearchOption.AllDirectories).Should().BeEmpty("the node path never touches mediaserver.db");
        Directory.Exists(Path.Combine(work.Path, "transcode-cache")).Should().BeFalse();
    }
}
