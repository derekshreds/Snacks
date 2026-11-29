namespace Snacks.Services;

using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
///     Handles UDP discovery, handshake negotiation, and node registration for
///     the distributed encoding cluster. Created and owned by
///     <see cref="ClusterService"/>, which delegates all discovery-related
///     responsibilities here.
///
///     <para><b>Responsibilities:</b></para>
///     <list type="bullet">
///       <item><description>UDP broadcast announcements every 15 seconds</description></item>
///       <item><description>Listening for peer announcements and initiating handshakes</description></item>
///       <item><description>Manual node connection and master registration</description></item>
///       <item><description>Node identity construction and capability reporting</description></item>
///       <item><description>Shared-secret hashing and version compatibility checks</description></item>
///     </list>
/// </summary>
public sealed class ClusterDiscoveryService
{
    private readonly IHubContext<TranscodingHub> _hubContext;
    private readonly IHttpClientFactory         _httpClientFactory;
    private readonly TranscodingService         _transcodingService;
    private readonly FfmpegCapabilityService    _ffmpegCapabilities;
    private readonly ConcurrentDictionary<string, ClusterNode> _nodes;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented               = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase
    };

    /// <summary> Protocol version for cluster inter-node communication. </summary>
    internal static readonly string ClusterVersion = AppVersion.Current;

    private volatile ClusterConfig       _config;
    private UdpClient?                   _udpListener;
    private CancellationTokenSource?     _cts;
    private CancellationTokenSource?     _linkedCts;
    private Task?                        _discoveryTask;
    private Task?                        _manualNodesTask;
    private Task?                        _registerTask;
    private volatile string?             _detectedGpuVendor;
    private volatile List<string>?       _supportedEncoders;
    private volatile int                 _resolvedPort;

    /******************************************************************
     *  Properties
     ******************************************************************/

    /// <summary> The shared node registry, passed in from <see cref="ClusterService"/>. </summary>
    internal ConcurrentDictionary<string, ClusterNode> Nodes => _nodes;

    /// <summary> The current cluster configuration. Settable so <see cref="ClusterService"/> can push config changes. </summary>
    internal ClusterConfig Config
    {
        get => _config;
        set => _config = value;
    }

    /// <summary>
    ///     This instance's playback-chunk advertisement, read into <see cref="WorkerCapabilities.Playback"/> by
    ///     <see cref="GetCapabilities"/>. Set once by <see cref="ClusterService"/>; null (no advertisement ever) when the host
    ///     registered none.
    /// </summary>
    internal Snacks.Services.Cluster.ClusterPlaybackAdvertisement? PlaybackAdvertisement { get; set; }

    /// <summary>
    ///     A worker's copy of its master's update policy, filled from handshake replies that turn it away for its version.
    ///     <see cref="ClusterService"/> replaces this in-memory default with one saved in the config folder.
    /// </summary>
    internal Updates.MasterUpdatePolicyStore PolicyStore { get; set; } = new(null);

    /// <summary>
    ///     Raised when a handshake of an already registered node is turned away for its major version (the node was
    ///     upgraded or downgraded under a running master). The entry has been removed; <see cref="ClusterService"/> requeues
    ///     whatever it was running.
    /// </summary>
    internal event Action<ClusterNode>? IncompatibleNodeEvicted;

    /// <summary> Peers turned away for their major version, keyed by node id, for the dashboard. </summary>
    private readonly ConcurrentDictionary<string, RejectedClusterNode> _rejected = new(StringComparer.Ordinal);

    /// <summary> When each newer-major master was last asked for its policy (rate limit for <see cref="ProbeNewerMaster"/>). </summary>
    private readonly ConcurrentDictionary<string, DateTime> _newerMasterProbes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The last version rejection logged at warning level, so a retry loop logs it once. </summary>
    private volatile string? _lastLoggedRejection;

    /// <summary> Discovered peers whose proof and handshake are under way (one at a time per address). </summary>
    private readonly ConcurrentDictionary<string, byte> _discoveryInFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The last discovery-proof outcome logged per address, so a peer announcing every 15 s logs a change once. </summary>
    private readonly ConcurrentDictionary<string, DiscoveryProofOutcome> _proofOutcomes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> How long a turned-away peer stays listed without trying again. </summary>
    internal static readonly TimeSpan RejectedNodeRetention = TimeSpan.FromMinutes(30);

    /// <summary> How often a worker asks a newer-major master it heard of for its update policy. </summary>
    internal static readonly TimeSpan NewerMasterProbeInterval = TimeSpan.FromMinutes(5);

    /// <summary> The HTTP status of a handshake turned away for its version (426 Upgrade Required). </summary>
    public const int VersionRejectedStatus = 426;

    /// <summary> The <c>code</c> member of a version rejection's body. </summary>
    public const string VersionRejectedCode = "version-incompatible";

    /******************************************************************
     *  Constructor
     ******************************************************************/

    /// <summary>
    ///     Initializes the discovery service with shared dependencies from <see cref="ClusterService"/>.
    ///     The node dictionary is shared by reference so both services see the same state.
    /// </summary>
    /// <param name="config">Initial cluster configuration (owned by ClusterService).</param>
    /// <param name="hubContext">SignalR hub for broadcasting node events to connected clients.</param>
    /// <param name="httpClientFactory">Factory for creating HTTP clients used in handshakes.</param>
    /// <param name="transcodingService">Provides hardware detection and active work item state.</param>
    /// <param name="nodes">Shared node dictionary, owned and passed in by ClusterService.</param>
    public ClusterDiscoveryService(
        ClusterConfig config,
        IHubContext<TranscodingHub> hubContext,
        IHttpClientFactory httpClientFactory,
        TranscodingService transcodingService,
        FfmpegCapabilityService ffmpegCapabilities,
        ConcurrentDictionary<string, ClusterNode> nodes)
    {
        _config             = config;
        _hubContext         = hubContext;
        _httpClientFactory  = httpClientFactory;
        _transcodingService = transcodingService;
        _ffmpegCapabilities = ffmpegCapabilities;
        _nodes              = nodes;
    }

    /******************************************************************
     *  Lifecycle
     ******************************************************************/

    /// <summary>
    ///     Starts UDP discovery, manual node connections, and master registration
    ///     based on the current configuration.
    /// </summary>
    /// <param name="ct">Cancelled when the owning <see cref="ClusterService"/> is stopping.</param>
    public void Start(CancellationToken ct)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        _linkedCts?.Dispose();
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);

        bool needsDiscovery = _config.AutoDiscovery ||
            (_config.Role == "node" && string.IsNullOrEmpty(_config.MasterUrl));

        if (needsDiscovery)
            _discoveryTask = Task.Run(() => RunDiscoveryAsync(_linkedCts.Token));

        if (_config.ManualNodes.Count > 0)
            _manualNodesTask = Task.Run(() => ConnectToManualNodesAsync(_linkedCts.Token));

        if (_config.Role == "node" && !string.IsNullOrEmpty(_config.MasterUrl))
            _registerTask = Task.Run(() => RegisterWithMasterAsync(_linkedCts.Token));

        var localIp = GetLocalIpAddress();
        var port    = GetListeningPort();
        Log.Information($"ClusterDiscovery: Started — localIp={localIp}, port={port}, udp={needsDiscovery}");
    }

    /// <summary> Stops all discovery operations, closes the UDP socket, and awaits pending tasks. </summary>
    public async Task StopAsync()
    {
        _cts?.Cancel();

        if (_discoveryTask != null)
        {
            try { await _discoveryTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
            _discoveryTask = null;
        }

        if (_manualNodesTask != null)
        {
            try { await _manualNodesTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
            _manualNodesTask = null;
        }

        if (_registerTask != null)
        {
            try { await _registerTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
            _registerTask = null;
        }

        _udpListener?.Close();
        _udpListener?.Dispose();
        _udpListener = null;

        _cts?.Dispose();
        _cts = null;
        _linkedCts?.Dispose();
        _linkedCts = null;

        Log.Information("ClusterDiscovery: Stopped");
    }

    /******************************************************************
     *  UDP Discovery
     ******************************************************************/

    /// <summary> Binds the UDP socket and runs the broadcast and listen loops in parallel. </summary>
    /// <param name="ct">Cancelled when the cluster is stopping.</param>
    private async Task RunDiscoveryAsync(CancellationToken ct)
    {
        try
        {
            _udpListener = new UdpClient();
            _udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, 6768));
            _udpListener.EnableBroadcast = true;

            Log.Information("ClusterDiscovery: UDP listening on port 6768");

            var broadcastTask = BroadcastLoopAsync(ct);
            var listenTask    = ListenLoopAsync(ct);
            await Task.WhenAll(broadcastTask, listenTask);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warning($"ClusterDiscovery: Discovery error: {ex.Message}");
        }
    }

    /// <summary>
    ///     Announces this node's presence via UDP every 15 seconds, sending to all subnet
    ///     broadcast addresses to maximise reachability across multi-adapter hosts.
    /// </summary>
    /// <param name="ct">Cancelled when the cluster is stopping.</param>
    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        using var broadcastClient = new UdpClient();
        broadcastClient.EnableBroadcast = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // secretToken (not secretHash): never broadcast a direct hash of
                // the shared secret — see ComputeDiscoveryToken. Older peers that
                // only understand secretHash won't verify this announcement, but
                // newer nodes still accept THEIR legacy announcements, and the
                // resulting handshake registers both sides, so mixed-version
                // discovery still converges.
                var announcement = new
                {
                    proto       = "snacks-v1",
                    nodeId      = _config.NodeId,
                    role        = _config.Role,
                    port        = GetListeningPort(),
                    version     = ClusterVersion,
                    secretToken = ComputeDiscoveryToken(_config.SharedSecret, _config.NodeId, CurrentDiscoveryBucket())
                };

                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(announcement, _jsonOptions));

                var broadcastAddresses = GetBroadcastAddresses();
                foreach (var addr in broadcastAddresses)
                {
                    try
                    {
                        await broadcastClient.SendAsync(bytes, bytes.Length, new IPEndPoint(addr, 6768));
                    }
                    catch { }
                }

                try
                {
                    await broadcastClient.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, 6768));
                }
                catch { }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning($"ClusterDiscovery: Broadcast error: {ex.Message}");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    /// <summary>
    ///     Listens for UDP announcements from peer nodes and, for a newly discovered node whose token verifies, has it
    ///     prove the secret for its address before the handshake (<see cref="HandshakeWithDiscoveredPeerAsync"/>).
    /// </summary>
    /// <param name="ct">Cancelled when the cluster is stopping.</param>
    private async Task ListenLoopAsync(CancellationToken ct)
    {
        Log.Information("ClusterDiscovery: Listening for UDP announcements on port 6768");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udpListener!.ReceiveAsync(ct);
                var json   = Encoding.UTF8.GetString(result.Buffer);

                JsonElement announcement;
                try
                {
                    announcement = JsonSerializer.Deserialize<JsonElement>(json);
                }
                catch
                {
                    continue;
                }

                if (!announcement.TryGetProperty("proto", out var proto) || proto.GetString() != "snacks-v1")
                    continue;

                var nodeId = announcement.GetProperty("nodeId").GetString();
                if (nodeId == _config.NodeId)
                    continue;

                // Prefer the HMAC token; fall back to the legacy bare-hash field so
                // announcements from older nodes are still accepted during upgrades.
                bool secretOk;
                if (announcement.TryGetProperty("secretToken", out var tokenProp))
                {
                    secretOk = VerifyDiscoveryToken(tokenProp.GetString(), nodeId ?? "");
                }
                else if (announcement.TryGetProperty("secretHash", out var hashProp))
                {
                    secretOk = hashProp.GetString() == HashSecret(_config.SharedSecret);
                }
                else
                {
                    secretOk = false;
                }

                if (!secretOk)
                {
                    Log.Warning($"ClusterDiscovery: Ignored announcement from {result.RemoteEndPoint} — secret mismatch");
                    continue;
                }

                var port          = announcement.GetProperty("port").GetInt32();
                var role          = announcement.TryGetProperty("role", out var roleProp) ? roleProp.GetString() : "unknown";
                var remoteVersion = announcement.TryGetProperty("version", out var versionProp) ? versionProp.GetString() : null;
                var senderIp      = result.RemoteEndPoint.Address.ToString();

                if (!IsVersionCompatible(remoteVersion))
                {
                    Log.Information($"ClusterDiscovery: Ignored announcement from {senderIp} — incompatible version {remoteVersion ?? "unknown"} (ours: {ClusterVersion})");
                    if (port >= 1 && port <= 65535)
                        NoteIncompatibleAnnouncement(nodeId ?? "", role ?? "", remoteVersion, senderIp, port, ct);
                    continue;
                }

                if (_nodes.ContainsKey(nodeId!))
                    continue;

                if (port < 1 || port > 65535)
                    continue;

                // Reject second master via discovery
                if (role == "master" && (_config.Role == "master" || _nodes.Values.Any(n => n.Role == "master")))
                {
                    Log.Information($"ClusterDiscovery: Ignoring master announcement from {senderIp}:{port} — a master already exists in the cluster");
                    continue;
                }

                Log.Information($"ClusterDiscovery: Discovered {role} at {senderIp}:{port} — asking it to prove the secret before the handshake");
                _ = Task.Run(() => HandshakeWithDiscoveredPeerAsync(nodeId!, role ?? "", remoteVersion, senderIp, port, ct));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Warning($"ClusterDiscovery: Listen error: {ex.Message}");
            }
        }
    }

    /// <summary>
    ///     Gets the directed broadcast address for each active network interface.
    ///     For example, 192.168.1.0/24 yields 192.168.1.255.
    /// </summary>
    private static List<IPAddress> GetBroadcastAddresses()
    {
        var addresses = new List<IPAddress>();
        try
        {
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (iface.NetworkInterfaceType is NetworkInterfaceType.Loopback)
                    continue;

                foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var ipBytes        = unicast.Address.GetAddressBytes();
                    var maskBytes      = unicast.IPv4Mask.GetAddressBytes();
                    var broadcastBytes = new byte[4];
                    for (int i = 0; i < 4; i++)
                        broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                    addresses.Add(new IPAddress(broadcastBytes));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"ClusterDiscovery: Error enumerating network interfaces: {ex.Message}");
        }
        return addresses;
    }

    /******************************************************************
     *  Manual Nodes and Master Registration
     ******************************************************************/

    /// <summary> Attempts a handshake with each manually configured node URL. </summary>
    /// <param name="ct">Cancelled when the cluster is stopping.</param>
    private async Task ConnectToManualNodesAsync(CancellationToken ct)
    {
        foreach (var node in _config.ManualNodes)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                await PerformHandshakeAsync(node.Url, ct);
            }
            catch (Exception ex)
            {
                Log.Warning($"ClusterDiscovery: Manual node connect to {node.Name} failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    ///     Keeps re-handshaking with the configured master on a loop.
    ///     Retries every 10 seconds while unregistered, then slows to every
    ///     30 seconds to re-announce in case the master restarted and lost
    ///     its in-memory node list.
    /// </summary>
    /// <param name="ct">Cancelled when the cluster is stopping.</param>
    private async Task RegisterWithMasterAsync(CancellationToken ct)
    {
        bool registered = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // PerformHandshakeAsync swallows network errors internally and
                // reports success via its return value — keying off exceptions
                // here would flip `registered` to true on the very first attempt
                // even when the master is unreachable.
                bool ok = await PerformHandshakeAsync(_config.MasterUrl!, ct);
                if (ok && !registered)
                {
                    registered = true;
                    Log.Information("ClusterDiscovery: Registered with master — switching to periodic re-handshake");
                }
                else if (!ok && registered)
                {
                    Log.Information("ClusterDiscovery: Lost contact with master — retrying at the fast cadence");
                    registered = false;
                }
                await Task.Delay(TimeSpan.FromSeconds(registered ? 30 : 10), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (registered)
                {
                    Log.Information($"ClusterDiscovery: Lost contact with master — {ex.Message}");
                    registered = false;
                }
                else
                {
                    Log.Warning($"ClusterDiscovery: Failed to register with master: {ex.Message}");
                }
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    /******************************************************************
     *  Handshake
     ******************************************************************/

    /// <summary>
    ///     Posts this node's info to the remote node's handshake endpoint and registers
    ///     the remote node's response locally. Returns <see langword="true"/> only when
    ///     the handshake actually succeeded — network failures are logged and swallowed,
    ///     so callers that need to know (e.g. the register-with-master loop) must check
    ///     the return value rather than relying on the absence of an exception.
    /// </summary>
    /// <param name="baseUrl">Base URL of the remote node (e.g. <c>http://192.168.1.5:6767</c>).</param>
    /// <param name="ct">Cancelled when the cluster is stopping.</param>
    public async Task<bool> PerformHandshakeAsync(string baseUrl, CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/api/cluster/handshake";
        try
        {
            var client   = CreateAuthenticatedClient();
            var selfNode = BuildSelfNode();

            var content = new StringContent(
                JsonSerializer.Serialize(selfNode, _jsonOptions),
                Encoding.UTF8, "application/json");

            var response = await client.PostAsync(url, content, ct);

            if ((int)response.StatusCode == VersionRejectedStatus)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                HandleVersionRejectionReply(baseUrl, body);
                return false;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                Log.Warning($"ClusterDiscovery: Handshake rejected by {baseUrl} — {body}");
                Log.Information("ClusterDiscovery: Another master exists in the cluster. Reconfigure this node as 'node' or 'standalone'.");
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                Log.Warning($"ClusterDiscovery: Handshake with {baseUrl} failed — {response.StatusCode}: {body}");
                return false;
            }

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            var remoteNode   = JsonSerializer.Deserialize<ClusterNode>(responseBody, _jsonOptions);

            if (remoteNode != null)
            {
                // The peer's self-reported IP may be unreachable (e.g. an internal
                // container IP from Docker Desktop on Windows). The URL we just used
                // to reach them works by definition — trust it over the self-report.
                try
                {
                    var uri = new Uri(baseUrl);
                    if (!string.IsNullOrEmpty(uri.Host))
                    {
                        if (!string.Equals(uri.Host, remoteNode.IpAddress, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Information(
                                $"ClusterDiscovery: Overriding self-reported IP {remoteNode.IpAddress} " +
                                $"with {uri.Host} from handshake URL");
                            remoteNode.IpAddress = uri.Host;
                        }
                        remoteNode.Port = uri.Port;
                    }
                }
                catch { }

                var (accepted, rejectReason, _) = RegisterFromHandshake(remoteNode);
                if (!accepted)
                {
                    Log.Warning($"ClusterDiscovery: Handshake with {remoteNode.Hostname} ({baseUrl}) refused here — {rejectReason}");
                    return false;
                }

                // The master took this worker: any earlier version rejection is over, and this is the address it trusts
                // for a later newer-master probe (IsTrustedMasterAddress).
                if (remoteNode.Role == "master")
                {
                    PolicyStore.SetVersionRejection(null);
                    PolicyStore.SetMasterAddress(baseUrl);
                }

                Log.Information($"ClusterDiscovery: Handshake with {remoteNode.Hostname} ({baseUrl}) successful");
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning($"ClusterDiscovery: Handshake with {baseUrl} failed — {ex.Message}");
            return false;
        }
    }

    /******************************************************************
     *  Discovery Proof
     ******************************************************************/

    /// <summary> The unauthenticated route every instance answers the discovery challenge on. </summary>
    public const string DiscoveryProofPath = "/api/cluster/discovery-proof";

    /// <summary> What a discovered peer's answer to the challenge showed. </summary>
    internal enum DiscoveryProofOutcome
    {
        /// <summary> It proved the secret for the address this instance dialled and the node id it announced. </summary>
        Proven,
        /// <summary> It has no proof endpoint (404/405): it predates the discovery proof. </summary>
        Unsupported,
        /// <summary> It answered with a proof that does not verify: a relay, a forgery, or a peer behind NAT. </summary>
        Invalid,
        /// <summary> It refused (another status) or could not be reached. </summary>
        Unanswered,
    }

    /// <summary>
    ///     Contacts a peer this instance only heard of by UDP. An announcement proves the secret for its node id and time
    ///     bucket, but its source address and port are not signed, so a captured announcement replayed from another machine
    ///     would otherwise draw the handshake — and with it the shared secret — to that machine. The peer must first answer
    ///     a fresh challenge (<see cref="RequestDiscoveryProofAsync"/>) for the exact address dialled; only then is the
    ///     secret sent. A configured or previously joined master address (<see cref="IsTrustedMasterAddress"/>) skips the
    ///     challenge, as the <see cref="ClusterConfig.MasterUrl"/> and manual-node paths do.
    /// </summary>
    /// <returns> Whether the handshake succeeded. </returns>
    internal async Task<bool> HandshakeWithDiscoveredPeerAsync(string nodeId, string role, string? version, string ip, int port, CancellationToken ct)
    {
        var baseUrl = ClusterPeerUrl.Base(_config.UseHttps, ip, port);
        if (IsTrustedMasterAddress(baseUrl)) return await PerformHandshakeAsync(baseUrl, ct);
        if (!_discoveryInFlight.TryAdd(baseUrl, 0)) return false;
        try
        {
            var outcome = await RequestDiscoveryProofAsync(baseUrl, nodeId, ip, port, ct);
            var changed = !_proofOutcomes.TryGetValue(baseUrl, out var previous) || previous != outcome;
            _proofOutcomes[baseUrl] = outcome;

            switch (outcome)
            {
                case DiscoveryProofOutcome.Proven:
                    return await PerformHandshakeAsync(baseUrl, ct);

                case DiscoveryProofOutcome.Unsupported when role == "master" && _config.Role == "node":
                    if (changed) Log.Warning($"ClusterDiscovery: Master {baseUrl} (v{version ?? "?"}) has no discovery proof — not sending it the cluster secret");
                    PolicyStore.SetVersionRejection(
                        $"Master {ip}:{port} (v{version ?? "unknown"}) needs updating: this worker found it by discovery and sends the " +
                        "cluster secret only to a master that first proves it knows it. Update the master, or enter its address as " +
                        "this worker's Master URL");
                    return false;

                case DiscoveryProofOutcome.Unsupported:
                    if (changed) Log.Information($"ClusterDiscovery: {role} {baseUrl} (v{version ?? "?"}) has no discovery proof — not contacting it (it can still join by contacting this instance)");
                    return false;

                case DiscoveryProofOutcome.Invalid:
                    if (changed) Log.Warning($"ClusterDiscovery: {baseUrl} announced itself as {nodeId} but could not prove the cluster secret for that address — not sending it the secret (a relayed or forged announcement, or a peer behind NAT: add a genuine one by URL)");
                    return false;

                default:
                    if (changed) Log.Information($"ClusterDiscovery: {baseUrl} did not answer the discovery proof — will try again on its next announcement");
                    return false;
            }
        }
        finally
        {
            _discoveryInFlight.TryRemove(baseUrl, out _);
        }
    }

    /// <summary>
    ///     Challenges a discovered peer: a fresh random nonce goes to <see cref="DiscoveryProofPath"/> on a client that carries
    ///     no secret, and the answer must equal <see cref="ComputeDiscoveryProof"/> for that nonce, the node id the peer
    ///     announced, and the address and port this instance dialled. The peer computes it over the address its socket was
    ///     reached on, so a machine that relays the challenge to the real node gets a proof for the real node's address, which
    ///     does not verify here.
    /// </summary>
    internal async Task<DiscoveryProofOutcome> RequestDiscoveryProofAsync(string baseUrl, string nodeId, string ip, int port, CancellationToken ct)
    {
        var secret = _config.SharedSecret;
        if (string.IsNullOrEmpty(secret)) return DiscoveryProofOutcome.Unanswered;

        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        try
        {
            using var client = _httpClientFactory.CreateClient();   // no X-Snacks-Secret: the peer has proven nothing yet
            client.Timeout = TimeSpan.FromSeconds(10);
            using var content  = new StringContent(JsonSerializer.Serialize(new { nonce }), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(baseUrl.TrimEnd('/') + DiscoveryProofPath, content, ct);

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                return DiscoveryProofOutcome.Unsupported;
            if (!response.IsSuccessStatusCode)
                return DiscoveryProofOutcome.Unanswered;

            string? proof;
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                proof = doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("proof", out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString()
                    : null;
            }
            catch (JsonException)
            {
                return DiscoveryProofOutcome.Invalid;
            }

            var expected = IPAddress.TryParse(ip, out var dialled) ? ComputeDiscoveryProof(secret, nonce, nodeId, dialled, port) : "";
            return expected.Length > 0 && proof != null
                   && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(proof))
                ? DiscoveryProofOutcome.Proven
                : DiscoveryProofOutcome.Invalid;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Debug(ex, "ClusterDiscovery: discovery proof request to {Peer} failed", baseUrl);
            return DiscoveryProofOutcome.Unanswered;
        }
    }

    /// <summary>
    ///     The answer to a discovery challenge: an HMAC under the shared secret over the requester's nonce, the answering
    ///     node's id, and the address and port the request reached it on. Its label cannot collide with a discovery token's
    ///     (<see cref="ComputeDiscoveryToken"/>), so the unauthenticated endpoint can never mint an announcement.
    /// </summary>
    /// <returns> Lowercase hex; empty when there is no secret, the nonce is malformed, or there is no address. </returns>
    public static string ComputeDiscoveryProof(string secret, string nonce, string nodeId, IPAddress? address, int port)
    {
        if (string.IsNullOrEmpty(secret) || !IsValidProofNonce(nonce) || address == null || port is < 1 or > 65535) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var payload = $"snacks-discovery-proof|v1|{nonce}|{nodeId}|{address}|{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary> A challenge nonce is exactly 64 lowercase hex characters (32 random bytes): nothing else is signed. </summary>
    public static bool IsValidProofNonce(string? nonce) =>
        nonce is { Length: 64 } && nonce.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /******************************************************************
     *  Node Registration
     ******************************************************************/

    /// <summary>
    ///     Registers a new node or refreshes an existing one. A handshake always updates
    ///     <see cref="ClusterNode.LastHeartbeat"/>; a non-handshake update preserves the
    ///     existing timestamp so only successful HTTP heartbeats advance it.
    /// </summary>
    /// <param name="node">The node data received from the remote peer.</param>
    /// <param name="fromHandshake">
    ///     When <see langword="true"/>, resets <see cref="ClusterNode.LastHeartbeat"/> to now
    ///     because a successful handshake confirms the node is alive.
    /// </param>
    public (bool Accepted, string? RejectReason) RegisterOrUpdateNode(ClusterNode node, bool fromHandshake = false)
    {
        // Reject a second master joining the cluster
        if (node.Role == "master")
        {
            if (_config.Role == "master")
            {
                Log.Information($"ClusterDiscovery: Rejecting master {node.Hostname} ({node.IpAddress}:{node.Port}) — this node is already a master");
                return (false, "A master already exists in the cluster");
            }

            var existingMaster = _nodes.Values.FirstOrDefault(n => n.Role == "master");
            if (existingMaster != null && existingMaster.NodeId != node.NodeId)
            {
                Log.Information($"ClusterDiscovery: Rejecting master {node.Hostname} — master {existingMaster.Hostname} already in cluster");
                return (false, $"A master already exists in the cluster: {existingMaster.Hostname}");
            }
        }

        var isNew = !_nodes.TryGetValue(node.NodeId, out var existingNode);
        if (isNew || fromHandshake)
            node.LastHeartbeat = DateTime.UtcNow;
        else
            node.LastHeartbeat = existingNode!.LastHeartbeat;

        // Stamp RegisteredAt on first join so the dispatch warm-up filter
        // can hold off on sending work for a few seconds. The payload's
        // RegisteredAt is whatever the remote serialised — useless to us;
        // master-side wall clock is what the warm-up gate compares against.
        if (isNew)
            node.RegisteredAt = DateTime.UtcNow;
        else
            node.RegisteredAt = existingNode!.RegisteredAt;

        _nodes[node.NodeId] = node;

        if (isNew)
        {
            Log.Information($"ClusterDiscovery: Node joined — {node.Hostname} ({node.IpAddress}:{node.Port}) [{node.Role}]");
            _ = _hubContext.Clients.All.SendAsync("WorkerConnected", node);
        }
        else
        {
            _ = _hubContext.Clients.All.SendAsync("WorkerUpdated", node);
        }

        return (true, null);
    }

    /******************************************************************
     *  Version Rule for Handshakes
     ******************************************************************/

    /// <summary>
    ///     Registers a node that introduced itself in a handshake — an incoming one (<c>POST /api/cluster/handshake</c>) or
    ///     the reply to one of ours — after the same major-version rule UDP discovery applies, so a manually added node of
    ///     another major version cannot join either. A turned-away node is listed for the dashboard with the reason, and an
    ///     entry it already had (it was upgraded or downgraded under a running master) is removed. Nodes recovered from the
    ///     database carry no version and never come through here.
    /// </summary>
    /// <param name="node"> The node from the handshake. </param>
    /// <returns> Whether it was accepted; why not; and whether the reason is its version. </returns>
    public (bool Accepted, string? RejectReason, bool VersionMismatch) RegisterFromHandshake(ClusterNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (!IsVersionCompatible(node.Version))
        {
            var reason = VersionMismatchReason(node.Role, node.Version, _config.Role, ClusterVersion);
            var key    = string.IsNullOrEmpty(node.NodeId) ? $"{node.IpAddress}:{node.Port}" : node.NodeId;
            RecordRejection(key, new RejectedClusterNode
            {
                NodeId         = node.NodeId,
                Hostname       = string.IsNullOrEmpty(node.Hostname) ? node.IpAddress : node.Hostname,
                IpAddress      = node.IpAddress,
                Port           = node.Port,
                Role           = node.Role,
                Version        = node.Version ?? "",
                InstallKind    = Updates.InstallKind.Normalize(node.InstallKind) ?? "",
                Reason         = reason,
                LastAttemptUtc = DateTime.UtcNow,
            });
            EvictIncompatible(node.NodeId, node.Version);

            // A newer master announced itself to this worker: ask it for its policy so the worker can follow it.
            if (node.Role == "master" && _config.Role == "node" && IsNewerMajor(node.Version))
                ProbeNewerMaster(ClusterPeerUrl.Base(_config.UseHttps, node.IpAddress, node.Port), _linkedCts?.Token ?? CancellationToken.None);

            return (false, reason, true);
        }

        var (accepted, rejectReason) = RegisterOrUpdateNode(node, fromHandshake: true);
        if (accepted && !string.IsNullOrEmpty(node.NodeId) && _rejected.TryRemove(node.NodeId, out _))
            _ = _hubContext.Clients.All.SendAsync(VersionsChangedEvent);
        // A master this worker joined — its own handshake, or one the master sent with the secret — ends any earlier
        // "can't join" reason (a version rejection, or a discovered master that could not prove the secret).
        if (accepted && node.Role == "master" && _config.Role == "node")
            PolicyStore.SetVersionRejection(null);
        return (accepted, rejectReason, false);
    }

    /// <summary> Hub event: the master's version overview changed (a node turned away, or one turned away joined). </summary>
    public const string VersionsChangedEvent = "ClusterVersionsChanged";

    /// <summary>
    ///     Lists a turned-away peer. Logs and tells the dashboards only when it is new or its version or reason changed, so
    ///     a peer retrying every few seconds neither floods the log nor the UI.
    /// </summary>
    private void RecordRejection(string key, RejectedClusterNode entry)
    {
        var changed = !_rejected.TryGetValue(key, out var previous)
                      || previous.Reason != entry.Reason
                      || previous.Version != entry.Version
                      || previous.Hostname != entry.Hostname;
        _rejected[key] = entry;
        if (!changed) return;

        Log.Warning($"ClusterDiscovery: Turned away {entry.Hostname} ({entry.IpAddress}:{entry.Port}) — {entry.Reason}");
        _ = _hubContext.Clients.All.SendAsync(VersionsChangedEvent);
    }

    /// <summary>
    ///     Removes a registered node that now runs another major version (it was updated or rolled back while registered,
    ///     or was recovered from the database): it must not keep receiving work. <see cref="ClusterService"/> requeues
    ///     what it had.
    /// </summary>
    private void EvictIncompatible(string? nodeId, string? version)
    {
        if (string.IsNullOrEmpty(nodeId) || nodeId == _config.NodeId || !_nodes.TryRemove(nodeId, out var evicted)) return;

        Log.Warning($"ClusterDiscovery: Removed {evicted.Hostname} from the cluster — it now runs v{version}");
        _ = _hubContext.Clients.All.SendAsync("WorkerDisconnected", evicted.NodeId);
        try { IncompatibleNodeEvicted?.Invoke(evicted); }
        catch (Exception ex) { Log.Warning($"ClusterDiscovery: eviction handler failed: {ex.Message}"); }
    }

    /// <summary>
    ///     The dashboard's wording for a peer of another major version, e.g.
    ///     "Worker v2.4.1 can't join a v3.x master — update it to 3.x". The fix always moves the older side forward:
    ///     an older worker is updated, and a newer worker waits for the master to be updated first.
    /// </summary>
    /// <param name="peerRole"> The peer's role. </param>
    /// <param name="peerVersion"> The peer's version (null or empty when it sent none). </param>
    /// <param name="localRole"> This instance's role. </param>
    /// <param name="localVersion"> This instance's version. </param>
    public static string VersionMismatchReason(string? peerRole, string? peerVersion, string? localRole, string localVersion)
    {
        var local     = Updates.ReleaseVersion.Parse(localVersion);
        var peer      = Updates.ReleaseVersion.Parse(peerVersion);
        var localMaj  = local?.Major.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? localVersion.Split('.')[0];
        var peerText  = string.IsNullOrWhiteSpace(peerVersion) ? "(unknown version)" : $"v{peerVersion}";
        var peerNewer = peer != null && local != null && peer.Value.Major > local.Value.Major;
        var peerMaj   = peer?.Major.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (peerRole == "master")
        {
            return peerNewer
                ? $"Master {peerText} can't take this v{localMaj}.x worker — update this worker to {peerMaj}.x"
                : $"Master {peerText} can't take this v{localMaj}.x worker — update the master to {localMaj}.x";
        }

        var noun  = peerRole == "node" ? "Worker" : "Node";
        var where = localRole == "master" ? "master" : "cluster";
        return peerNewer
            ? $"{noun} {peerText} can't join a v{localMaj}.x {where} — update the master to {peerMaj}.x first"
            : $"{noun} {peerText} can't join a v{localMaj}.x {where} — update it to {localMaj}.x";
    }

    /// <summary> Peers turned away for their version in the last <see cref="RejectedNodeRetention"/>. </summary>
    public IReadOnlyList<RejectedClusterNode> GetRejectedNodes()
    {
        var cutoff = DateTime.UtcNow - RejectedNodeRetention;
        foreach (var kvp in _rejected)
            if (kvp.Value.LastAttemptUtc < cutoff) _rejected.TryRemove(kvp.Key, out _);
        return _rejected.Values.OrderBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary> True when <paramref name="remoteVersion"/> has a newer major version than this instance. </summary>
    private static bool IsNewerMajor(string? remoteVersion)
    {
        var remote = Updates.ReleaseVersion.Parse(remoteVersion);
        var local  = Updates.ReleaseVersion.Parse(ClusterVersion);
        return remote != null && local != null && remote.Value.Major > local.Value.Major;
    }

    /// <summary>
    ///     A secret-verified UDP announcement of another major version. A registered entry of that node is removed (a
    ///     discovery-only node never handshakes again with an incompatible peer, so the handshake rule alone would leave it
    ///     dispatchable). On a master, an announcing worker is listed as turned away (older workers never handshake with an
    ///     incompatible master, so this is the only sign of them). On a worker, a newer-major master is asked for its
    ///     policy, so the worker learns what to update to.
    /// </summary>
    internal void NoteIncompatibleAnnouncement(string nodeId, string role, string? version, string ip, int port, CancellationToken ct)
    {
        // An announcement's token proves the secret for its node id and time bucket only: its version, role, port and
        // source address are not signed, and a captured announcement can be replayed with any of them changed. So it
        // never changes cluster state here — no eviction (the heartbeat does that, from the node's own answer at its
        // registered address) — and a probe goes only to a master address this worker already trusts.
        // A registered node is judged by its own heartbeat answers instead; listing it from a possibly forged
        // announcement would show a healthy node as turned away.
        if (_config.Role == "master" && role == "node" && nodeId.Length > 0 && !_nodes.ContainsKey(nodeId))
        {
            var existing = _rejected.TryGetValue(nodeId, out var r) ? r : null;
            RecordRejection(nodeId, new RejectedClusterNode
            {
                NodeId         = nodeId,
                // An announcement carries no name; a handshake (if one ever came) did.
                Hostname       = existing?.Hostname is { Length: > 0 } name ? name : ip,
                IpAddress      = ip,
                Port           = port,
                Role           = role,
                Version        = version ?? "",
                InstallKind    = existing?.InstallKind ?? "",
                Reason         = VersionMismatchReason(role, version, _config.Role, ClusterVersion),
                LastAttemptUtc = DateTime.UtcNow,
            });
        }
        else if (_config.Role == "node" && role == "master" && IsNewerMajor(version))
        {
            var candidate = ClusterPeerUrl.Base(_config.UseHttps, ip, port);
            if (IsTrustedMasterAddress(candidate)) ProbeNewerMaster(candidate, ct);
        }
    }

    /// <summary>
    ///     Whether <paramref name="baseUrl"/> is a master address this worker already trusts: its configured
    ///     <see cref="ClusterConfig.MasterUrl"/>, or the master it last completed a handshake with. Only those receive the
    ///     probe (which carries the shared-secret header) that an unsigned UDP field could otherwise point anywhere.
    /// </summary>
    internal bool IsTrustedMasterAddress(string baseUrl)
    {
        static string? Normalize(string? url) =>
            Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u)
                ? $"{u.Scheme}://{u.Host}:{u.Port}".ToLowerInvariant()
                : null;

        var candidate = Normalize(baseUrl);
        if (candidate == null) return false;
        return candidate == Normalize(_config.MasterUrl) || candidate == Normalize(PolicyStore.MasterAddress);
    }

    /// <summary>
    ///     A registered node answered its heartbeat with another major version (it was updated or rolled back under this
    ///     master). Its own answer at its registered address, on the secret-authenticated channel: it is turned away and
    ///     removed, and its jobs requeued (<see cref="IncompatibleNodeEvicted"/>).
    /// </summary>
    internal void RejectFromHeartbeat(ClusterNode node, string version)
    {
        RecordRejection(node.NodeId, new RejectedClusterNode
        {
            NodeId         = node.NodeId,
            Hostname       = string.IsNullOrEmpty(node.Hostname) ? node.IpAddress : node.Hostname,
            IpAddress      = node.IpAddress,
            Port           = node.Port,
            Role           = node.Role,
            Version        = version,
            InstallKind    = Updates.InstallKind.Normalize(node.InstallKind) ?? "",
            Reason         = VersionMismatchReason(node.Role, version, _config.Role, ClusterVersion),
            LastAttemptUtc = DateTime.UtcNow,
        });
        EvictIncompatible(node.NodeId, version);
    }

    /// <summary>
    ///     Handshakes with a newer-major master at most every <see cref="NewerMasterProbeInterval"/>. A master of a newer
    ///     major version always applies the version rule, so it turns this worker away with its policy in the reply
    ///     (<see cref="HandleVersionRejectionReply"/>) and never registers it.
    /// </summary>
    private void ProbeNewerMaster(string baseUrl, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_newerMasterProbes.TryGetValue(baseUrl, out var last) && now - last < NewerMasterProbeInterval) return;
        _newerMasterProbes[baseUrl] = now;
        _ = Task.Run(async () =>
        {
            try { await PerformHandshakeAsync(baseUrl, ct); }
            catch (Exception ex) { Log.Debug(ex, "ClusterDiscovery: newer master probe failed"); }
        }, CancellationToken.None);
    }

    /// <summary>
    ///     A peer turned this instance's handshake away for its version (HTTP 426). From a master the reply carries its
    ///     update policy, which a worker keeps so it can follow the master; either way the reason is kept for the UI.
    /// </summary>
    /// <param name="baseUrl"> The peer's address. </param>
    /// <param name="body"> The reply body: <c>{ error, code, role, hostname, nodeId, version, installKind, updatePolicy }</c>. </param>
    internal void HandleVersionRejectionReply(string baseUrl, string body)
    {
        string? error = null, role = null, hostname = null, nodeId = null, version = null, installKind = null;
        MasterUpdatePolicy? policy = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            error       = Str(root, "error");
            role        = Str(root, "role");
            hostname    = Str(root, "hostname");
            nodeId      = Str(root, "nodeId");
            version     = Str(root, "version");
            installKind = Str(root, "installKind");
            if (root.TryGetProperty("updatePolicy", out var p) && p.ValueKind == JsonValueKind.Object)
                policy = JsonSerializer.Deserialize<MasterUpdatePolicy>(p.GetRawText(), _jsonOptions);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "ClusterDiscovery: unreadable version rejection from {Peer}", baseUrl);
        }

        var reason = error ?? $"{baseUrl} runs another major version";
        if (_lastLoggedRejection != baseUrl + reason)
        {
            _lastLoggedRejection = baseUrl + reason;
            Log.Warning($"ClusterDiscovery: Handshake rejected by {baseUrl} — {reason}");
        }

        if (role == "master" && _config.Role == "node")
        {
            if (policy != null) PolicyStore.SetPolicy(policy);
            PolicyStore.SetVersionRejection(reason);
            return;
        }

        // A worker (manually added on this master) turned the master away: list it like an incoming rejection.
        if (_config.Role == "master" && !string.IsNullOrEmpty(nodeId))
        {
            Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri);
            RecordRejection(nodeId, new RejectedClusterNode
            {
                NodeId         = nodeId,
                Hostname       = string.IsNullOrEmpty(hostname) ? uri?.Host ?? baseUrl : hostname,
                IpAddress      = uri?.Host ?? "",
                Port           = uri?.Port ?? 0,
                Role           = role ?? "node",
                Version        = version ?? "",
                InstallKind    = Updates.InstallKind.Normalize(installKind) ?? "",
                Reason         = VersionMismatchReason(role ?? "node", version, _config.Role, ClusterVersion),
                LastAttemptUtc = DateTime.UtcNow,
            });
            EvictIncompatible(nodeId, version);
        }

        static string? Str(JsonElement root, string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /******************************************************************
     *  Self-Description
     ******************************************************************/

    /// <summary>
    ///     Builds a <see cref="ClusterNode"/> representing this instance.
    ///     Used during handshake and heartbeat responses.
    /// </summary>
    public ClusterNode BuildSelfNode()
    {
        return new ClusterNode
        {
            NodeId        = _config.NodeId,
            Hostname      = _config.NodeName,
            IpAddress     = GetLocalIpAddress(),
            Port          = GetListeningPort(),
            Role          = _config.Role,
            // Multi-slot worker: the master tracks per-device occupancy and
            // can still dispatch when some slots are busy. We only mark
            // "Online" — the master infers "Busy" itself from active-jobs
            // count when every slot is full.
            Status        = NodeStatus.Online,
            Version       = ClusterVersion,
            InstallKind   = Updates.InstallKind.Current,
            // A re-handshake must not make a winding-down worker look free between two heartbeats.
            IsUpdating    = _transcodingService?.UpdateHold.IsActive == true,
            LastHeartbeat = DateTime.UtcNow,
            Capabilities  = GetCapabilities()
        };
    }

    /// <summary>
    ///     Returns the hardware and software capabilities of this node.
    ///     Re-checks hardware detection each time since eager detection
    ///     may not have finished on first call.
    /// </summary>
    public WorkerCapabilities GetCapabilities()
    {
        var hw = _transcodingService.GetDetectedHardware();
        if (hw != null && hw != _detectedGpuVendor)
        {
            _detectedGpuVendor = hw;
            _supportedEncoders = null;
        }

        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snacks", "work");

        var diskSpace = GetAvailableDiskSpace(workDir);

        // Cards go out twice: per card for masters of this build, and folded per vendor in
        // Devices for masters that predate cards (they then send vendor ids, which
        // ClusterNodeJobService maps to a free card of that vendor).
        var devices = BuildDevicesWithMusic();
        var hasCards = devices.Any(d => Hardware.HardwareCards.IsCardId(d.DeviceId));

        return new WorkerCapabilities
        {
            AdvancedVideoProtocolVersion = VideoJobPlan.CurrentProtocolVersion,
            GpuVendor              = _detectedGpuVendor ?? "none",
            // Recompose on every heartbeat. The underlying FFmpeg inventory is
            // cheaply cached, while device tests and reconnect state remain live.
            SupportedEncoders      = BuildSupportedEncodersList(),
            OsPlatform             = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows"
                                   : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)     ? "macOS"
                                   : "Linux",
            AvailableDiskSpaceBytes = diskSpace,
            // CanAcceptJobs is now a coarse "any device free" hint; the master
            // is the authoritative scheduler and uses per-device slot accounting.
            // For legacy masters that still consult this single boolean, fall
            // back to the singleton "any local job running" check so they keep
            // their current dispatch behaviour.
            CanAcceptJobs          = _transcodingService.GetActiveWorkItem() == null,
            Devices                = Hardware.HardwareCards.LegacyVendorDevices(devices),
            Cards                  = hasCards ? devices : null,
            SupportsMusic          = true,
            // A cached snapshot the node's playback runtime publishes (null — omitted from the JSON — while its gate
            // is closed). Never probed here: this runs on the heartbeat path.
            Playback               = PlaybackAdvertisement?.Current,
        };
    }

    /// <summary>
    ///     Returns the worker's hardware devices augmented with a synthetic
    ///     <c>music</c> device so the master's existing per-device slot
    ///     accounting can track music dispatches uniformly. The device
    ///     advertises a single supported codec (<c>music</c>) so the video
    ///     dispatcher's codec-match scoring rejects it for video work; the
    ///     master's music dispatcher routes only music jobs to it.
    /// </summary>
    private List<Models.HardwareDevice> BuildDevicesWithMusic()
    {
        var devices = _transcodingService.GetDetectedDevices();
        if (!devices.Any(d => d.DeviceId == "music"))
        {
            devices.Add(new Models.HardwareDevice
            {
                DeviceId           = "music",
                DisplayName        = "Music (CPU)",
                SupportedCodecs    = new() { "music" },
                Encoders           = new() { "libmp3lame", "aac", "libopus", "libvorbis", "flac" },
                DefaultConcurrency = 2,
                IsHardware         = false,
            });
        }
        return devices;
    }

    /// <summary> Builds and caches the list of encoder identifiers supported by this node's hardware. </summary>
    private List<string> BuildSupportedEncodersList()
    {
        try
        {
            var inventory = _ffmpegCapabilities.GetVideoEncodersAsync().GetAwaiter().GetResult();
            var devices = _transcodingService.GetDetectedDevices();
            var testedHardware = devices.Where(d => d.IsHardware)
                .SelectMany(d => d.Encoders)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var detected = inventory
                .Where(e => e.DeviceId == "cpu" || testedHardware.Contains(e.Encoder))
                .Select(e => e.Encoder)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (detected.Count > 0)
            {
                _supportedEncoders = detected;
                return detected;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"FFmpeg capability catalog unavailable; using compatibility fallback: {ex.Message}");
        }

        // Inventory failure must not turn assumptions into advertised protocol
        // capabilities. Hardware device lists contain only encoders whose probes
        // actually passed, so they remain the safe last-resort source of truth.
        var tested = _transcodingService.GetDetectedDevices()
            .SelectMany(device => device.Encoders)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _supportedEncoders = tested;
        return tested;
    }

    /******************************************************************
     *  Authentication
     ******************************************************************/

    /// <summary> Creates an <see cref="HttpClient"/> with the shared secret set in the authentication header. </summary>
    public HttpClient CreateAuthenticatedClient()
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(30);
        client.DefaultRequestHeaders.Add("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(_config.SharedSecret));
        return client;
    }

    /******************************************************************
     *  Utilities
     ******************************************************************/

    /// <summary> Returns the lowercase hex SHA-256 hash of the shared secret for safe logging and comparison. </summary>
    public static string HashSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hash).ToLower();
    }

    /// <summary>
    ///     Length of the discovery-token time bucket, in minutes. Receivers accept
    ///     the current bucket ±1 so modest clock skew between nodes is tolerated.
    /// </summary>
    private const long DiscoveryTokenBucketMinutes = 10;

    /// <summary> The current discovery-token time bucket. </summary>
    private static long CurrentDiscoveryBucket() =>
        DateTimeOffset.UtcNow.ToUnixTimeSeconds() / (DiscoveryTokenBucketMinutes * 60);

    /// <summary>
    ///     Time-bucketed HMAC discovery token. Replaces broadcasting a bare
    ///     SHA-256 of the shared secret: that gave any passive LAN listener a
    ///     fast, unsalted hash to brute-force offline. An HMAC over a rotating,
    ///     non-secret payload proves knowledge of the secret without exposing
    ///     anything attackable, and a captured token expires within minutes.
    /// </summary>
    public static string ComputeDiscoveryToken(string secret, string nodeId, long bucket)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var payload = $"snacks-discovery|{nodeId}|{bucket}";
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLower();
    }

    /// <summary> Verifies a received discovery token against the current bucket ±1 (clock-skew tolerance). </summary>
    private bool VerifyDiscoveryToken(string? token, string nodeId)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(_config.SharedSecret)) return false;
        var bucket = CurrentDiscoveryBucket();
        for (long b = bucket - 1; b <= bucket + 1; b++)
        {
            var expected = ComputeDiscoveryToken(_config.SharedSecret, nodeId, b);
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token)))
                return true;
        }
        return false;
    }

    /// <summary>
    ///     Checks whether a remote node's version is compatible with ours.
    ///     Compatible means the same major version — breaking protocol changes bump major.
    /// </summary>
    /// <param name="remoteVersion">The version string reported by the remote node, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the major versions match.</returns>
    public static bool IsVersionCompatible(string? remoteVersion)
    {
        if (string.IsNullOrEmpty(remoteVersion)) return false;
        var localMajor  = ClusterVersion.Split('.')[0];
        var remoteMajor = remoteVersion.Split('.')[0];
        return localMajor == remoteMajor;
    }

    /// <summary>
    ///     Resolves the machine's primary outbound IPv4 address by opening a UDP socket toward a
    ///     public DNS server. Falls back to <c>127.0.0.1</c> if the network is unavailable.
    /// </summary>
    public static string GetLocalIpAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            var endpoint = socket.LocalEndPoint as IPEndPoint;
            return endpoint?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    /// <summary>
    ///     Returns the HTTP port this instance is listening on.
    ///     Checks <c>ASPNETCORE_URLS</c> first, then falls back to <c>appsettings.json</c> Kestrel config,
    ///     then defaults to 6767.
    /// </summary>
    public int GetListeningPort()
    {
        if (_resolvedPort > 0) return _resolvedPort;

        var urls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        if (!string.IsNullOrEmpty(urls))
        {
            try
            {
                var raw = urls.Split(';')[0].Replace("://+", "://0.0.0.0").Replace("://*", "://0.0.0.0");
                var uri = new Uri(raw);
                _resolvedPort = uri.Port;
                return _resolvedPort;
            }
            catch { }
        }

        try
        {
            var appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (File.Exists(appSettingsPath))
            {
                var json = File.ReadAllText(appSettingsPath);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("Kestrel", out var kestrel) &&
                    kestrel.TryGetProperty("Endpoints", out var endpoints) &&
                    endpoints.TryGetProperty("Http", out var http) &&
                    http.TryGetProperty("Url", out var url))
                {
                    var uri = new Uri(url.GetString()!);
                    _resolvedPort = uri.Port;
                    return _resolvedPort;
                }
            }
        }
        catch { }

        _resolvedPort = 6767;
        return _resolvedPort;
    }

    /// <summary>
    ///     Free bytes on the filesystem that holds this node's job scratch directory, or 0 on error.
    ///     A worker receives each source into that directory and encodes into it too
    ///     (<see cref="ClusterNodeJobService.GetNodeTempDirectory"/>; <c>EncodeDirectory</c> is pinned
    ///     there), so it is the space the master's "free &gt;= 2.5 x source size" slot check is about.
    /// </summary>
    /// <param name="workDir">The working directory; its <c>remote-jobs</c> folder is the default scratch directory.</param>
    private long GetAvailableDiskSpace(string workDir)
    {
        try
        {
            // Same base as ClusterNodeJobService.GetNodeTempDirectory.
            var dir = string.IsNullOrWhiteSpace(_config.NodeTempDirectory)
                ? Path.Combine(workDir, "remote-jobs")
                : _config.NodeTempDirectory;
            Directory.CreateDirectory(dir);
            return DiskSpace.AvailableBytes(dir);
        }
        catch
        {
            return 0;
        }
    }
}
