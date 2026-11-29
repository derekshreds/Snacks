using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Snacks.Controllers;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Updates;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     Pins the rotating discovery-token scheme that replaced broadcasting a
///     bare SHA-256 of the cluster shared secret over UDP. The token must be
///     deterministic per (secret, nodeId, bucket), differ across all three
///     inputs, and never equal the legacy direct hash (which an offline
///     attacker could brute-force).
///
///     <para>
///     A token signs only the node id and time bucket, not the address an announcement came from, so a node heard of only
///     by UDP must prove the secret for the exact address it is dialled at before the handshake sends it the secret: a
///     replayed or relayed announcement draws nothing, a peer that cannot prove it is not joined, and an address the
///     configuration names (a worker's Master URL) is handshaken with directly, as before.
///     </para>
/// </summary>
public sealed class DiscoveryTokenTests
{
    private const string Secret = "synthetic-secret";
    private const string Nonce  = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void Token_is_deterministic_for_same_inputs()
    {
        var a = ClusterDiscoveryService.ComputeDiscoveryToken("secret", "node-1", 123);
        var b = ClusterDiscoveryService.ComputeDiscoveryToken("secret", "node-1", 123);
        a.Should().Be(b).And.NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("other-secret", "node-1", 123L)]
    [InlineData("secret",       "node-2", 123L)]
    [InlineData("secret",       "node-1", 124L)]
    public void Token_changes_when_any_input_changes(string secret, string nodeId, long bucket)
    {
        var baseline = ClusterDiscoveryService.ComputeDiscoveryToken("secret", "node-1", 123);
        ClusterDiscoveryService.ComputeDiscoveryToken(secret, nodeId, bucket)
            .Should().NotBe(baseline);
    }

    [Fact]
    public void Token_is_not_the_legacy_secret_hash()
    {
        var token = ClusterDiscoveryService.ComputeDiscoveryToken("secret", "node-1", 123);
        token.Should().NotBe(ClusterDiscoveryService.HashSecret("secret"));
    }

    [Fact]
    public void Empty_secret_yields_empty_token()
    {
        ClusterDiscoveryService.ComputeDiscoveryToken("", "node-1", 123).Should().BeEmpty();
    }

    /******************************************************************
     *  Discovery proof
     ******************************************************************/

    [Fact]
    public void A_proof_is_bound_to_the_nonce_the_node_and_the_exact_address_dialled()
    {
        var address  = IPAddress.Parse("192.0.2.50");
        var baseline = ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce, "tower", address, 6767);

        baseline.Should().MatchRegex("^[0-9a-f]{64}$");
        ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce, "tower", IPAddress.Parse("::ffff:192.0.2.50"), 6767)
            .Should().Be(baseline, "Kestrel reports an IPv4 connection on a dual-stack socket as ::ffff:a.b.c.d");

        ClusterDiscoveryService.ComputeDiscoveryProof("other-secret", Nonce, "tower", address, 6767).Should().NotBe(baseline);
        ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce.Replace('0', '1'), "tower", address, 6767).Should().NotBe(baseline);
        ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce, "other-node", address, 6767).Should().NotBe(baseline);
        ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce, "tower", IPAddress.Parse("192.0.2.66"), 6767).Should().NotBe(baseline);
        ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce, "tower", address, 6768).Should().NotBe(baseline);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde|")]
    public void A_proof_is_only_given_for_a_well_formed_nonce(string nonce)
    {
        ClusterDiscoveryService.IsValidProofNonce(nonce).Should().BeFalse();
        ClusterDiscoveryService.ComputeDiscoveryProof(Secret, nonce, "tower", IPAddress.Parse("192.0.2.50"), 6767).Should().BeEmpty();
    }

    [Fact]
    public void The_proof_endpoint_answers_local_callers_for_the_address_it_was_reached_on()
    {
        using var master = new ClusterServiceShell(Config("master", "tower"));

        var ok = Prove(master, Nonce, remote: "192.168.1.20", local: "::ffff:192.0.2.50", port: 6767)
            .Should().BeOfType<OkObjectResult>().Subject;
        var body = JsonSerializer.SerializeToElement(ok.Value);
        body.GetProperty("nodeId").GetString().Should().Be("tower");
        body.GetProperty("proof").GetString().Should().Be(
            ClusterDiscoveryService.ComputeDiscoveryProof(Secret, Nonce, "tower", IPAddress.Parse("192.0.2.50"), 6767));

        Prove(master, Nonce, remote: "203.0.113.9", local: "192.0.2.50", port: 6767)
            .Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403, "only callers on a local network are answered");
        Prove(master, "not-a-nonce", remote: "192.168.1.20", local: "192.0.2.50", port: 6767)
            .Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task A_discovered_peer_proves_the_secret_before_the_handshake_sends_it()
    {
        using var master = new ClusterServiceShell(Config("master", "tower"));
        var http = new ScriptedHttp { Respond = req => PeerAnswers(req, master, reachedAt: req.RequestUri!.Host) };
        using var worker = new ClusterServiceShell(Config("node", "worker-1"), http);

        var joined = await worker.Discovery.HandshakeWithDiscoveredPeerAsync("tower", "master", Snacks.AppVersion.Current, "192.0.2.50", 6767, CancellationToken.None);

        joined.Should().BeTrue();
        http.Requests.Select(r => r.RequestUri!.AbsolutePath).Should().Equal("/api/cluster/discovery-proof", "/api/cluster/handshake");
        http.Requests[0].Headers.Contains("X-Snacks-Secret").Should().BeFalse("the challenge goes out before the peer has proven anything");
        http.Requests[1].Headers.Contains("X-Snacks-Secret").Should().BeTrue();
        worker.Nodes.Should().ContainKey("tower");
    }

    [Fact]
    public async Task A_replayed_announcement_relaying_the_challenge_to_the_real_node_draws_no_secret()
    {
        // The real master is at 192.0.2.50. A machine at 192.0.2.66 replays its announcement and relays the challenge
        // to it: the real master answers for the address it was reached on, which is not the one the worker dialled.
        using var master = new ClusterServiceShell(Config("master", "tower"));
        var http = new ScriptedHttp { Respond = req => PeerAnswers(req, master, reachedAt: "192.0.2.50") };
        using var worker = new ClusterServiceShell(Config("node", "worker-1"), http);

        var joined = await worker.Discovery.HandshakeWithDiscoveredPeerAsync("tower", "master", Snacks.AppVersion.Current, "192.0.2.66", 6767, CancellationToken.None);

        joined.Should().BeFalse();
        http.Requests.Should().ContainSingle().Which.Headers.Contains("X-Snacks-Secret").Should().BeFalse();
        worker.Nodes.Should().BeEmpty();
        worker.Service.MasterUpdatePolicies.VersionRejection.Should().BeNull("a failed proof is not a reason to update anything");
    }

    [Fact]
    public async Task A_discovered_master_without_the_proof_is_not_joined_and_the_worker_says_it_needs_updating()
    {
        var http = new ScriptedHttp();   // 404 for everything: a master from before the discovery proof
        using var worker = new ClusterServiceShell(Config("node", "worker-1"), http);

        var joined = await worker.Discovery.HandshakeWithDiscoveredPeerAsync("tower", "master", Snacks.AppVersion.Current, "192.0.2.50", 6767, CancellationToken.None);

        joined.Should().BeFalse();
        http.Requests.Should().ContainSingle().Which.Headers.Contains("X-Snacks-Secret").Should().BeFalse();
        worker.Nodes.Should().BeEmpty();
        worker.Service.MasterUpdatePolicies.VersionRejection.Should().Contain("needs updating").And.Contain("Master URL");

        // That master contacting the worker itself, with the secret, is a join on its side; the reason ends with it.
        var master = new ClusterNode { NodeId = "tower", Hostname = "Tower", IpAddress = "192.0.2.50", Port = 6767, Role = "master", Version = Snacks.AppVersion.Current };
        worker.Discovery.RegisterFromHandshake(master).Accepted.Should().BeTrue();
        worker.Service.MasterUpdatePolicies.VersionRejection.Should().BeNull();
    }

    [Fact]
    public async Task A_configured_master_url_is_handshaken_with_directly_even_without_the_proof()
    {
        var http = new ScriptedHttp
        {
            Respond = req => req.RequestUri!.AbsolutePath == "/api/cluster/handshake"
                ? ScriptedHttp.Json(HttpStatusCode.OK, MasterNodeJson("tower"))
                : new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        using var worker = new ClusterServiceShell(Config("node", "worker-1", masterUrl: "http://192.0.2.50:6767"), http);

        var joined = await worker.Discovery.HandshakeWithDiscoveredPeerAsync("tower", "master", Snacks.AppVersion.Current, "192.0.2.50", 6767, CancellationToken.None);

        joined.Should().BeTrue();
        http.Requests.Should().ContainSingle().Which.RequestUri!.AbsolutePath.Should().Be("/api/cluster/handshake");
        worker.Service.MasterUpdatePolicies.VersionRejection.Should().BeNull();
    }

    private static ClusterConfig Config(string role, string nodeId, string? masterUrl = null) => new()
    {
        Enabled = true, Role = role, NodeId = nodeId, NodeName = nodeId, SharedSecret = Secret, AutoDiscovery = false, MasterUrl = masterUrl,
    };

    private static IActionResult Prove(ClusterServiceShell node, string nonce, string remote, string local, int port)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Connection.LocalIpAddress  = IPAddress.Parse(local);
        context.Connection.LocalPort       = port;
        var controller = new ClusterDiscoveryProofController(node.Service) { ControllerContext = new ControllerContext { HttpContext = context } };
        return controller.Prove(new ClusterDiscoveryProofController.DiscoveryProofRequest { Nonce = nonce });
    }

    /// <summary> The master's own endpoint answers the challenge as if reached at <paramref name="reachedAt"/>; its handshake accepts. </summary>
    private static HttpResponseMessage PeerAnswers(HttpRequestMessage request, ClusterServiceShell master, string reachedAt)
    {
        if (request.RequestUri!.AbsolutePath == "/api/cluster/handshake")
            return ScriptedHttp.Json(HttpStatusCode.OK, MasterNodeJson("tower"));

        var nonce  = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.GetProperty("nonce").GetString()!;
        var result = Prove(master, nonce, remote: "192.168.1.20", local: reachedAt, port: request.RequestUri.Port);
        return ScriptedHttp.Json(HttpStatusCode.OK, JsonSerializer.Serialize(((OkObjectResult)result).Value));
    }

    private static string MasterNodeJson(string nodeId) =>
        $$"""{ "nodeId": "{{nodeId}}", "hostname": "Tower", "ipAddress": "192.0.2.50", "port": 6767, "role": "master", "version": "{{Snacks.AppVersion.Current}}" }""";
}
