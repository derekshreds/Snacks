using Microsoft.AspNetCore.Mvc;
using Snacks.Models;
using Snacks.Models.Requests;
using Snacks.Services;
using System.Text.Json;

namespace Snacks.Controllers;

/// <summary>
///     Admin/UI endpoints for managing the cluster from the control panel.
///     Separate from <see cref="ClusterController"/>, which hosts the
///     shared-secret-authenticated inter-node RPC surface.
/// </summary>
[Route("api/cluster-admin")]
[ApiController]
public sealed class ClusterAdminController : ControllerBase
{
    private readonly ClusterService     _clusterService;
    private readonly TranscodingService _transcodingService;
    private readonly AutoScanService    _autoScanService;
    private readonly Snacks.Services.Updates.UpdateCheckService? _updates;

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
    };

    public ClusterAdminController(
        ClusterService clusterService,
        TranscodingService transcodingService,
        AutoScanService autoScanService,
        Snacks.Services.Updates.UpdateCheckService? updates = null)
    {
        ArgumentNullException.ThrowIfNull(clusterService);
        ArgumentNullException.ThrowIfNull(transcodingService);
        ArgumentNullException.ThrowIfNull(autoScanService);
        _clusterService     = clusterService;
        _transcodingService = transcodingService;
        _autoScanService    = autoScanService;
        _updates            = updates;
    }

    /******************************************************************
     *  Cluster Config
     ******************************************************************/

    /// <summary>
    ///     Returns the current cluster configuration. The shared secret is omitted from the
    ///     response; its presence is indicated by the <c>hasSecret</c> flag.
    /// </summary>
    [HttpGet("config")]
    public IActionResult GetConfig()
    {
        var options = HttpContext?.RequestServices?.GetService<Microsoft.Extensions.Options.IOptions<JsonOptions>>()?.Value.JsonSerializerOptions ?? _jsonOpts;
        var view = ConfigView(_clusterService.GetConfig(), options);
        // A node's playback chunks are managed by the master: the form shows what applies instead of the switch.
        if (_clusterService.GetManagedPlayback() is not { } managed) return new JsonResult(view);
        var json = JsonSerializer.SerializeToNode(view, options)!.AsObject();
        json["managedPlayback"] = JsonSerializer.SerializeToNode(managed, options);
        return new JsonResult(json);
    }

    /// <summary>
    ///     The body of <c>GET config</c>: every <see cref="ClusterConfig"/> setting except the shared secret, whose presence
    ///     <c>hasSecret</c> reports. The settings form and API callers post this object back, so a setting left out here
    ///     would be reset to its default by every save (<c>useHttps</c> and <c>staleReceiveTimeoutSeconds</c> were,
    ///     which turned HTTPS off on every save; they follow the original members, whose order is unchanged).
    ///     The playback-chunk settings are appended last and only when set (the settings form reads a missing member as off /
    ///     default and posts back what it got).
    /// </summary>
    /// <param name="config"> The cluster configuration. </param>
    /// <param name="options"> The serializer options of the response. </param>
    internal static object ConfigView(ClusterConfig config, JsonSerializerOptions options)
    {
        var view = new
        {
            config.Enabled,
            config.Role,
            config.NodeName,
            hasSecret = !string.IsNullOrEmpty(config.SharedSecret),
            config.AutoDiscovery,
            config.LocalEncodingEnabled,
            config.MasterUrl,
            config.NodeTempDirectory,
            config.ManualNodes,
            config.HeartbeatIntervalSeconds,
            config.NodeTimeoutSeconds,
            config.NodeId,
            config.SharedStorageEnabled,
            config.SharedStorageInputPaths,
            config.SharedStorageOutputPaths,
            config.SharedStoragePathRewriteFrom,
            config.SharedStoragePathRewriteTo,
            config.SharedStoragePathRewrites,
            config.UseHttps,
            config.StaleReceiveTimeoutSeconds,
        };
        if (!config.AcceptPlaybackChunks && config.PlaybackDevices == null && config.PlaybackEncoder == null) return view;

        // Playback-chunk settings, echoed so the settings form's save (which posts this object back) keeps them.
        var json = JsonSerializer.SerializeToNode(view, options)!.AsObject();
        if (config.AcceptPlaybackChunks) json["acceptPlaybackChunks"] = true;
        if (config.PlaybackDevices != null) json["playbackDevices"] = JsonSerializer.SerializeToNode(config.PlaybackDevices, options);
        if (config.PlaybackEncoder != null) json["playbackEncoder"] = config.PlaybackEncoder;
        return json;
    }

    /// <summary>
    ///     Saves and applies updated cluster configuration. A shared secret is required
    ///     when enabling non-standalone cluster mode. A body without a shared secret keeps
    ///     the stored one; a body without a <c>nodeId</c>, or with a blank one, keeps this
    ///     instance's identity.
    /// </summary>
    /// <param name="config"> The new cluster configuration to apply. </param>
    [HttpPost("config")]
    public async Task<IActionResult> SaveConfig([FromBody] ClusterConfig config)
    {
        try
        {
            var stored = _clusterService.GetConfig();
            if (string.IsNullOrEmpty(config.SharedSecret))
                config.SharedSecret = stored.SharedSecret;

            // A body that omits nodeId still carries one: every new ClusterConfig mints a GUID. Taking it would give this
            // instance a new identity on each such save and leave its old self entry in the node list as a ghost that the
            // heartbeat keeps probing. Only a nodeId the body actually names replaces the stored one.
            if (!config.NodeIdAssigned || string.IsNullOrWhiteSpace(config.NodeId))
                config.NodeId = stored.NodeId;

            if (config.Enabled && config.Role != "standalone" && string.IsNullOrEmpty(config.SharedSecret))
                return new JsonResult(new { success = false, error = "A shared secret is required to enable cluster mode." });

            await _clusterService.SaveConfigAndApplyAsync(config);
            return new JsonResult(new { success = true });
        }
        catch (Exception ex)
        {
            return new JsonResult(new { success = false, error = ex.Message });
        }
    }

    /******************************************************************
     *  Cluster Status
     ******************************************************************/

    /// <summary>
    ///     Returns the current cluster operational status including node capabilities,
    ///     local job counters, and the list of connected nodes.
    ///
    ///     <para>When this instance is running as a worker node, the
    ///     <c>nodes</c> list is proxied from the master's authoritative
    ///     <c>/api/cluster/cluster-state</c> endpoint instead of the worker's
    ///     local <c>_nodes</c> map. The worker only ever heartbeats with the
    ///     master directly, so its local map is missing peer workers and
    ///     contains stale concurrency caps and busy/online state. Fetching
    ///     from the master gives the browser viewing the worker's UI the
    ///     same view the master has — true effective concurrency, correct
    ///     per-device slot fill, accurate paused/online status, and the
    ///     version of every peer. On master-fetch failure the call falls
    ///     back to the worker's local view so the page still loads during
    ///     a transient master outage.</para>
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus()
    {
        var config = _clusterService.GetConfig();

        IReadOnlyList<ClusterNode> nodes = _clusterService.GetNodes();
        if (config.Enabled && config.Role == "node")
        {
            // Prefer the background-refreshed cache (kept current by the
            // worker's heartbeat-tick poll of master's cluster-state). On
            // cold start the cache hasn't been populated yet — fall back
            // to a one-shot proxy fetch so the first page load is correct.
            var (cachedNodes, _) = _clusterService.GetCachedMasterClusterState();
            if (cachedNodes != null)
            {
                nodes = cachedNodes;
            }
            else
            {
                var proxied = await TryFetchMasterClusterStateAsync();
                if (proxied?.Nodes != null) nodes = proxied.Nodes;
            }
        }

        // localActiveJobs source: workers route encodes through the node-job
        // service, which tracks both encoding-in-progress and the
        // upload-in-flight phase. Using ClusterService.GetActiveJobs here on
        // workers makes the self-card chips reflect a slot the moment a file
        // starts uploading — not only once encoding begins.
        var localActive = config.Role == "node"
            ? _clusterService.GetActiveJobs()
            : _transcodingService.GetActiveLocalJobs();

        var status = new
        {
            enabled              = config.Enabled,
            role                 = config.Role,
            nodeName             = config.NodeName,
            nodeId               = config.NodeId,
            selfVersion          = ClusterDiscoveryService.ClusterVersion,
            localEncodingEnabled = config.LocalEncodingEnabled,
            selfCapabilities     = _clusterService.GetCapabilities(),
            // Whether the master/self is currently outside its configured
            // schedule windows. Remote workers carry this on ClusterNode
            // itself (refreshed on every dispatch tick) — the master/self
            // card has to read it explicitly here since it's not in _nodes.
            selfOffSchedule      = !_clusterService.IsNodeWithinScheduleById(config.NodeId),
            // Multi-slot self status: one ActiveJobInfo per local slot the
            // master is currently encoding on. Mirrors the activeJobs[] shape
            // surfaced on remote nodes so the dashboard renders the master's
            // self-card with the same per-device chips and progress bars.
            localActiveJobs      = localActive,
            localCompletedJobs   = _transcodingService.LocalCompletedJobs,
            localFailedJobs      = _transcodingService.LocalFailedJobs,
            nodeCount            = nodes.Count + 1,
            nodes                = nodes,
        };

        // While this master's media server runs, the playback-chunk slots it books for itself and its nodes are shown
        // beside the batch chips. Otherwise (always on a transcoder-only install) the response is exactly the one above.
        var options = HttpContext?.RequestServices?.GetService<Microsoft.Extensions.Options.IOptions<JsonOptions>>()?.Value.JsonSerializerOptions ?? _jsonOpts;
        var result  = WithPlaybackSlots(status, _clusterService.GetPlaybackSlotUsage(), options);

        // A master lists which nodes differ from it, which are behind it or the latest release, and which it turned
        // away for their major version (with the reason and how to update each one).
        if (_clusterService.IsMasterMode && _updates != null)
            result = WithMember(result, "versionReport", BuildVersionReport(nodes), options);

        // Each other node's own web UI (its name on the card opens it in a new tab); none for this machine or an unknown address.
        var links = NodeLinks(nodes, config);
        if (links.Count > 0) result = WithMember(result, "nodeLinks", links, options);

        return new JsonResult(result);
    }

    /// <summary> The web UI address of every node but this one whose address is known (<see cref="ClusterPeerUrl.WebUrl"/>). </summary>
    /// <param name="nodes"> The nodes the dashboard shows. </param>
    /// <param name="config"> This instance's cluster configuration (its id, the cluster's scheme). </param>
    internal static Dictionary<string, string> NodeLinks(IEnumerable<ClusterNode> nodes, ClusterConfig config)
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node == null || node.NodeId == config.NodeId) continue;
            if (ClusterPeerUrl.WebUrl(config.UseHttps, node.IpAddress, node.Port) is { } url) links[node.NodeId] = url;
        }
        return links;
    }

    /// <summary> The master's update overview for the dashboard. </summary>
    private Snacks.Services.Updates.ClusterVersionReport BuildVersionReport(IReadOnlyList<ClusterNode> nodes)
    {
        var policy = _updates!.GetPolicyForWorkers();
        return Snacks.Services.Updates.ClusterVersionReport.Build(
            masterVersion:     ClusterDiscoveryService.ClusterVersion,
            latestVersion:     policy.LatestVersion,
            targetVersion:     policy.TargetVersion,
            nodes:             nodes,
            rejected:          _clusterService.GetRejectedNodes(),
            workersAutoUpdate: policy.AutoUpdate,
            masterNodeId:      _clusterService.GetConfig().NodeId);
    }

    /// <summary> <paramref name="body"/>'s JSON with one more trailing member. </summary>
    internal static object WithMember(object body, string name, object value, JsonSerializerOptions options)
    {
        var json = body as System.Text.Json.Nodes.JsonObject
                   ?? JsonSerializer.SerializeToNode(body, body.GetType(), options)!.AsObject();
        json[name] = JsonSerializer.SerializeToNode(value, value.GetType(), options);
        return json;
    }

    /// <summary>
    ///     <paramref name="status"/> itself when <paramref name="playbackSlots"/> is null (the transcoder's status, byte for
    ///     byte), else its JSON with a trailing <c>playbackSlots</c> member.
    /// </summary>
    /// <param name="status"> The status object. </param>
    /// <param name="playbackSlots"> The media server's playback-chunk slots, or null. </param>
    /// <param name="options"> The serializer options of the response. </param>
    internal static object WithPlaybackSlots(object status, IReadOnlyList<NodePlaybackSlotUsage>? playbackSlots, JsonSerializerOptions options)
    {
        if (playbackSlots == null) return status;
        var json = JsonSerializer.SerializeToNode(status, status.GetType(), options)!.AsObject();
        json["playbackSlots"] = JsonSerializer.SerializeToNode(playbackSlots, options);
        return json;
    }

    /// <summary> Returns the list of connected cluster worker nodes. </summary>
    [HttpGet("workers")]
    public IActionResult GetWorkers() => new JsonResult(_clusterService.GetNodes());

    /******************************************************************
     *  Node Management
     ******************************************************************/

    /// <summary> Remotely pauses or resumes encoding on a specific cluster node. </summary>
    /// <param name="request"> Node ID and the desired paused state. </param>
    [HttpPost("node-paused")]
    public async Task<IActionResult> SetNodePaused([FromBody] NodePauseRequest request)
    {
        try
        {
            await _clusterService.SetRemoteNodePausedAsync(request.NodeId, request.Paused);
            return new JsonResult(new { success = true });
        }
        catch (Exception ex)
        {
            return new JsonResult(new { success = false, error = ex.Message });
        }
    }

    /// <summary> Enables or disables local encoding on the master node. </summary>
    /// <param name="request"> Contains the desired paused state for local encoding. </param>
    [HttpPost("local-encoding-paused")]
    public IActionResult SetLocalEncodingPaused([FromBody] PauseRequest request)
    {
        try
        {
            _clusterService.SetLocalEncodingEnabled(!request.Paused);
            return new JsonResult(new { success = true });
        }
        catch (Exception ex)
        {
            return new JsonResult(new { success = false, error = ex.Message });
        }
    }

    /******************************************************************
     *  Node and Folder Settings
     ******************************************************************/

    /// <summary>
    ///     Returns all per-node encoding override configurations.
    ///
    ///     <para>On worker nodes the master's config is proxied through —
    ///     workers don't carry NodeSettings in their own state, and the UI
    ///     needs the master's overrides to render correct concurrency caps
    ///     on every node card. Falls back to the worker's empty local view
    ///     if the master can't be reached.</para>
    /// </summary>
    [HttpGet("node-settings")]
    public async Task<IActionResult> GetNodeSettings()
    {
        var config = _clusterService.GetConfig();
        if (config.Enabled && config.Role == "node")
        {
            var (_, cachedSettings) = _clusterService.GetCachedMasterClusterState();
            if (cachedSettings != null) return new JsonResult(cachedSettings);

            var proxied = await TryFetchMasterClusterStateAsync();
            if (proxied?.NodeSettings != null) return new JsonResult(proxied.NodeSettings);
        }
        return new JsonResult(_clusterService.GetNodeSettingsConfig());
    }

    /******************************************************************
     *  Master-state proxy (worker mode)
     ******************************************************************/

    private sealed class MasterClusterState
    {
        public List<ClusterNode>?    Nodes        { get; set; }
        public NodeSettingsConfig?   NodeSettings { get; set; }
    }

    /// <summary>
    ///     Fetches the master's full cluster view via the shared-secret
    ///     <c>/api/cluster/cluster-state</c> endpoint. Returns <see langword="null"/>
    ///     if the master URL isn't resolvable, the call fails, the response
    ///     isn't valid JSON, or the round trip exceeds the short timeout.
    ///     Callers fall back to the worker's local view in any of those cases
    ///     so the UI still loads during a master outage.
    /// </summary>
    private async Task<MasterClusterState?> TryFetchMasterClusterStateAsync()
    {
        var masterUrl = _clusterService.ResolveMasterUrl();
        if (string.IsNullOrEmpty(masterUrl)) return null;

        try
        {
            using var client = _clusterService.CreateClusterClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var resp = await client.GetAsync($"{masterUrl.TrimEnd('/')}/api/cluster/cluster-state");
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<MasterClusterState>(body, _jsonOpts);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     Saves settings for one cluster node, <b>merging</b> them into what is stored: only the members the body names
    ///     change (a member sent as <c>null</c> is cleared), every other member keeps its stored value — so the Hardware
    ///     Devices dialog (4K rules, encoding overrides, <c>deviceSettings</c>, <c>acceptPlaybackChunks</c>) and the
    ///     Scheduling panel (<c>schedule</c>) never undo each other, and an API client that posts the whole object gets
    ///     exactly what it posted. <c>deviceSettings</c> is one member: a body that names it replaces every device's entry.
    ///     The <c>Only4K</c> and <c>Exclude4K</c> flags are mutually exclusive (checked on the merged result); Library jobs
    ///     and Streams can't be more than Max encodes.
    /// </summary>
    /// <param name="settings"> The node settings to save (any subset of <see cref="NodeSettings"/>; <c>nodeId</c> required). </param>
    [HttpPost("node-settings")]
    [BufferBody]
    public async Task<IActionResult> SaveNodeSettings([FromBody] NodeSettings settings)
    {
        // Never fall back to replacing the whole entry: a schedule-only post would wipe the device numbers.
        if (await SentMembersAsync() is not { } members) return BadRequest("The request body must be a JSON object.");
        return SaveNodeSettings(settings, members);
    }

    /// <summary> The top-level members the request body named, or null when it cannot be read again (the save is then refused). </summary>
    private async Task<IReadOnlySet<string>?> SentMembersAsync()
    {
        var request = HttpContext?.Request;
        if (request?.Body is not { CanSeek: true } body) return null;
        try
        {
            body.Position = 0;
            using var document = await JsonDocument.ParseAsync(body);
            return SentMembers(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary> The member names of a JSON object (case-insensitive, as the app binds them), or null for anything else. </summary>
    /// <param name="body"> The request body. </param>
    internal static IReadOnlySet<string>? SentMembers(JsonElement body)
        => body.ValueKind == JsonValueKind.Object
            ? body.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

    /// <summary>
    ///     <paramref name="sent"/> merged into <paramref name="stored"/>: every member <paramref name="members"/> names (and
    ///     the node id) from what was sent, the rest as stored. Without a stored entry or a member list, what was sent.
    /// </summary>
    /// <param name="stored"> The node's stored settings, if any. </param>
    /// <param name="sent"> The settings the body bound to. </param>
    /// <param name="members"> The members the body named. </param>
    internal static NodeSettings MergeNodeSettings(NodeSettings? stored, NodeSettings sent, IReadOnlySet<string>? members)
    {
        if (stored == null || members == null) return sent;
        var merged = new NodeSettings();
        foreach (var property in typeof(NodeSettings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanWrite || !property.CanRead) continue;
            var fromSent = property.Name == nameof(NodeSettings.NodeId) || members.Contains(property.Name);
            property.SetValue(merged, property.GetValue(fromSent ? sent : stored));
        }
        return merged;
    }

    /// <summary> <see cref="SaveNodeSettings(NodeSettings)"/> with the members the body named (null = all of them). </summary>
    /// <param name="settings"> The settings the body bound to. </param>
    /// <param name="members"> The members the body named. </param>
    internal IActionResult SaveNodeSettings(NodeSettings settings, IReadOnlySet<string>? members)
    {
        if (string.IsNullOrEmpty(settings.NodeId)) return BadRequest("NodeId is required");
        if (ClusterCapacityPolicy.ValidateDeviceSettings(settings.DeviceSettings) is { } invalid)
            return BadRequest(invalid);

        if (settings.Schedule != null)
        {
            for (int i = 0; i < settings.Schedule.Count; i++)
            {
                var w = settings.Schedule[i];
                if (w.Days == null || w.Days.Count == 0)
                    return BadRequest($"Schedule window {i + 1} must list at least one day.");

                foreach (var d in w.Days)
                {
                    if (d < DayOfWeek.Sunday || d > DayOfWeek.Saturday)
                        return BadRequest($"Schedule window {i + 1} contains an invalid day-of-week value.");
                }

                if (!IsValidHHmm(w.Start) || !IsValidHHmm(w.End))
                    return BadRequest($"Schedule window {i + 1} has an invalid time. Use 24-hour HH:mm (e.g. 22:00).");
            }
        }

        var merged = MergeNodeSettings(_clusterService.GetNodeSettings(settings.NodeId), settings, members);
        if (merged.Only4K == true && merged.Exclude4K == true)
            return BadRequest("Only4K and Exclude4K are mutually exclusive");

        _clusterService.SaveNodeSettings(merged);
        return new JsonResult(new { success = true });
    }

    /// <summary> Buffers the request body so the action can read which members it named after model binding read it. </summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class BufferBodyAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IResourceFilter
    {
        public void OnResourceExecuting(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext context) => context.HttpContext.Request.EnableBuffering();

        public void OnResourceExecuted(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutedContext context)
        {
        }
    }

    private static bool IsValidHHmm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Split(':');
        if (parts.Length != 2) return false;
        return int.TryParse(parts[0], out int h) && h >= 0 && h <= 23
            && int.TryParse(parts[1], out int m) && m >= 0 && m <= 59;
    }

    /// <summary>
    ///     Returns the master server's current local time and timezone so the
    ///     scheduling UI can display a live clock and warn when the server is
    ///     running on UTC. This is the same clock the dispatcher uses to
    ///     evaluate schedule windows (<c>DateTime.Now</c>), so what the user
    ///     sees here matches the gate they're configuring.
    /// </summary>
    [HttpGet("master-time")]
    public IActionResult GetMasterTime()
    {
        var tz  = TimeZoneInfo.Local;
        var now = DateTime.Now;
        return new JsonResult(new
        {
            timeZoneId       = tz.Id,
            displayName      = tz.IsDaylightSavingTime(now) ? tz.DaylightName : tz.StandardName,
            utcOffsetMinutes = (int)tz.GetUtcOffset(now).TotalMinutes,
            localTimeIso     = now.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss", System.Globalization.CultureInfo.InvariantCulture),   // parsed by Date.parse
            isUtc            = tz.BaseUtcOffset == TimeSpan.Zero && !tz.SupportsDaylightSavingTime,
        });
    }

    /// <summary> Deletes the per-node encoding override for a specific cluster node. </summary>
    /// <param name="request"> Contains the node ID whose settings should be deleted. </param>
    [HttpDelete("node-settings")]
    public IActionResult DeleteNodeSettings([FromBody] DeleteNodeSettingsRequest request)
    {
        if (string.IsNullOrEmpty(request.NodeId)) return BadRequest("NodeId is required");
        _clusterService.DeleteNodeSettings(request.NodeId);
        return new JsonResult(new { success = true });
    }

    /// <summary> Saves per-folder encoding overrides for a watched directory. </summary>
    /// <param name="request"> Folder path and the encoder overrides to apply. </param>
    [HttpPost("folder-settings")]
    public IActionResult SaveFolderSettings([FromBody] SaveFolderSettingsRequest request)
    {
        if (string.IsNullOrEmpty(request.Path)) return BadRequest("Path is required");
        if (request.EncodingOverrides?.AdvancedVideoPolicy == AdvancedVideoFolderPolicy.Profile)
        {
            if (!request.EncodingOverrides.AdvancedVideoProfileId.HasValue)
                return BadRequest("A profile must be selected when the folder policy is Profile.");

            var current = _transcodingService.GetLastOptions();
            if (current != null && !(current.AdvancedVideo?.Profiles ?? []).Any(profile =>
                    profile.Id == request.EncodingOverrides.AdvancedVideoProfileId.Value))
                return BadRequest("The selected advanced video profile no longer exists.");
        }
        _autoScanService.SaveFolderSettings(request.Path, request.EncodingOverrides);
        return new JsonResult(new { success = true });
    }

    /******************************************************************
     *  Integration Sync (worker-only UI)
     ******************************************************************/

    /// <summary>
    ///     Returns the integration-pull sync status for this worker. Used by the
    ///     "Integration Sync" tab that is only visible when the role is <c>node</c>.
    /// </summary>
    [HttpGet("integration-sync")]
    public IActionResult GetIntegrationSyncStatus()
    {
        var cfg = _clusterService.GetConfig();
        var lastAt = _clusterService.LastIntegrationSyncAt;
        return new JsonResult(new
        {
            masterUrl  = cfg.MasterUrl,
            lastSyncAt = lastAt?.ToString("o"),
            status     = _clusterService.LastIntegrationSyncStatus,
        });
    }

    /// <summary>
    ///     Triggers an on-demand integration-credentials pull from the master. Surfaces
    ///     the same code path the pre-encode hook uses; useful for verifying the
    ///     master connection without waiting for a queued job.
    /// </summary>
    [HttpPost("integration-sync/refresh")]
    public async Task<IActionResult> RefreshIntegrationSync()
    {
        await _clusterService.PullIntegrationsFromMasterAsync(HttpContext.RequestAborted);
        return new JsonResult(new
        {
            lastSyncAt = _clusterService.LastIntegrationSyncAt?.ToString("o"),
            status     = _clusterService.LastIntegrationSyncStatus,
        });
    }
}
