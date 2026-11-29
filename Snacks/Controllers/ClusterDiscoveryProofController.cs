using Microsoft.AspNetCore.Mvc;
using Snacks.Services;

namespace Snacks.Controllers;

/// <summary>
///     Answers the discovery challenge (<see cref="ClusterDiscoveryService.HandshakeWithDiscoveredPeerAsync"/>): a node that
///     heard this instance's UDP announcement asks it to prove it knows the shared secret before sending the secret to the
///     announced address. Deliberately outside <see cref="ClusterController"/> and its <see cref="ClusterAuthFilter"/> — the
///     caller has proven nothing and sends no secret — but under <c>api/cluster/</c>, so <see cref="AuthMiddleware"/> lets
///     it through and the public OpenAPI document leaves it out. It reveals nothing a broadcast announcement does not: an
///     HMAC under the secret over a payload no other cluster message uses, and only to callers on a local network.
/// </summary>
[Route("api/cluster/discovery-proof")]
[ApiController]
public sealed class ClusterDiscoveryProofController : ControllerBase
{
    private readonly ClusterService _clusterService;

    /// <summary> Creates the controller over the cluster service that holds the secret and node id. </summary>
    public ClusterDiscoveryProofController(ClusterService clusterService)
    {
        ArgumentNullException.ThrowIfNull(clusterService);
        _clusterService = clusterService;
    }

    /// <summary> The challenge: 64 lowercase hex characters the requester just drew at random. </summary>
    public sealed class DiscoveryProofRequest
    {
        /// <summary> The requester's fresh nonce. </summary>
        public string? Nonce { get; set; }
    }

    /// <summary>
    ///     Returns <c>{ nodeId, proof }</c>, where <c>proof</c> is <see cref="ClusterDiscoveryService.ComputeDiscoveryProof"/>
    ///     over the nonce, this node's id, and the local address and port the request arrived on. A relaying machine reaches
    ///     this node at this node's own address, so the proof it obtains names that address, not the relay's, and does not
    ///     verify for the requester that dialled the relay.
    /// </summary>
    [HttpPost]
    public IActionResult Prove([FromBody] DiscoveryProofRequest? request)
    {
        if (HttpContext.Connection.RemoteIpAddress == null || !ClientNetwork.IsLocalClient(HttpContext))
            return StatusCode(StatusCodes.Status403Forbidden);

        var config = _clusterService.GetConfig();
        if (!config.Enabled || string.IsNullOrEmpty(config.SharedSecret))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This instance is not in a cluster" });

        if (!ClusterDiscoveryService.IsValidProofNonce(request?.Nonce))
            return BadRequest(new { error = "nonce must be 64 lowercase hex characters" });

        var proof = ClusterDiscoveryService.ComputeDiscoveryProof(
            config.SharedSecret, request!.Nonce!, config.NodeId, HttpContext.Connection.LocalIpAddress, HttpContext.Connection.LocalPort);
        if (proof.Length == 0)
            return BadRequest(new { error = "The request arrived on no local address" });

        return Ok(new { nodeId = config.NodeId, proof });
    }
}
