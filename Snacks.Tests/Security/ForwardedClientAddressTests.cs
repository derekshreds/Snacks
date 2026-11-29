using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Snacks.Controllers;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Cluster;
using Snacks.Tests.Fixtures;
using Snacks.Tests.MediaServer.Catalog;
using Xunit;

namespace Snacks.Tests.Security;

/// <summary>
///     The cluster's address checks — the handshake's node address, completion reports and
///     media-source reads — see a node through a reverse proxy listed in <c>SNACKS_TRUSTED_PROXIES</c> (the right-most
///     <c>X-Forwarded-For</c> hop that is not itself a listed proxy), and only through one: an unlisted peer's header is
///     ignored, loopback counts only when listed, the walk stops at an unparseable hop, and with nothing listed the result
///     is the socket peer itself. A malformed entry's warning names the variable it came from.
/// </summary>
[Collection(GlobalLogSinkCollection.Name)]   // asserts on the global Serilog sink (and sets variables), so it runs alone
public sealed class ForwardedClientAddressTests
{
    /******************************************************************
     *  ClientNetwork.ForwardedClientAddress
     ******************************************************************/

    private static IPAddress? Forwarded(string peer, string? forwardedFor, bool trustLoopback = false, params string[] trusted)
    {
        var headers = new HeaderDictionary();
        if (forwardedFor != null) headers["X-Forwarded-For"] = forwardedFor;
        return ClientNetwork.ForwardedClientAddress(IPAddress.Parse(peer), headers, ClientNetwork.ParseNetworks(string.Join(',', trusted)), trustLoopback);
    }

    [Fact]
    public void An_unlisted_peers_forwarding_header_is_ignored()
    {
        Forwarded("192.168.1.30", "192.0.2.50").Should().Be(IPAddress.Parse("192.168.1.30"));
        Forwarded("192.168.1.30", "192.0.2.50", false, "10.0.5.0/24").Should().Be(IPAddress.Parse("192.168.1.30"));
    }

    [Fact]
    public void With_nothing_listed_the_result_is_the_socket_peer_itself()
    {
        var mapped = IPAddress.Parse("::ffff:192.168.1.30");
        ClientNetwork.ForwardedClientAddress(mapped, new HeaderDictionary { ["X-Forwarded-For"] = "192.0.2.50" }, [], trustLoopback: false)
                     .Should().BeSameAs(mapped, "transcoder-only installs see exactly the peer they saw before");
        Forwarded("127.0.0.1", "192.0.2.50").Should().Be(IPAddress.Loopback, "loopback is not a proxy for the cluster's checks unless listed");
        Forwarded("::1", "192.0.2.50").Should().Be(IPAddress.IPv6Loopback);
    }

    [Fact]
    public void A_listed_proxy_gives_the_right_most_hop_that_is_not_itself_a_listed_proxy()
    {
        Forwarded("172.17.0.2", "203.0.113.9, 192.168.1.40", false, "172.17.0.2").Should().Be(IPAddress.Parse("192.168.1.40"),
            "the client cannot choose the hop the proxy appended; left of it is the client's own claim");
        Forwarded("172.17.0.2", "192.168.1.40, 10.0.5.7", false, "172.17.0.2", "10.0.5.0/24").Should().Be(IPAddress.Parse("192.168.1.40"),
            "a chain of two listed proxies is walked through");
        Forwarded("172.17.0.2", "10.0.5.7", false, "172.17.0.2", "10.0.5.0/24").Should().Be(IPAddress.Parse("10.0.5.7"),
            "every hop is a listed proxy: the left-most one is all that is known");
        Forwarded("172.17.0.2", null, false, "172.17.0.2").Should().Be(IPAddress.Parse("172.17.0.2"), "no header: the proxy itself");
        Forwarded("127.0.0.1", "192.168.1.40", false, "127.0.0.1").Should().Be(IPAddress.Parse("192.168.1.40"), "loopback counts once listed");
    }

    [Fact]
    public void The_walk_stops_at_an_unparseable_hop_and_ipv4_mapped_addresses_are_one_address()
    {
        Forwarded("172.17.0.2", "192.168.1.40, unknown", false, "172.17.0.2").Should().Be(IPAddress.Parse("172.17.0.2"),
            "a hop the proxy did not vouch for in a parseable form stops at the proxy");
        Forwarded("::ffff:172.17.0.2", "::ffff:192.168.1.40", false, "172.17.0.2").Should().Be(IPAddress.Parse("192.168.1.40"));
        Forwarded("172.17.0.2", "[2001:db8::7]:443", false, "172.17.0.2").Should().Be(IPAddress.Parse("2001:db8::7"));
    }

    [Fact]
    public void Sign_in_throttling_still_trusts_loopback_without_a_list()
    {
        var headers = new HeaderDictionary { ["X-Forwarded-For"] = "192.0.2.50" };
        ClientNetwork.GetTrustedClientKey(IPAddress.Loopback, headers, []).Should().Be("192.0.2.50");
        ClientNetwork.GetTrustedClientKey(IPAddress.Parse("192.168.1.30"), headers, []).Should().Be("192.168.1.30");
    }

    /******************************************************************
     *  Call sites (nothing listed in this process)
     ******************************************************************/

    [Fact]
    public void The_handshake_records_a_node_at_its_socket_peer_whatever_a_loopback_caller_forwards()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" });
        var controller = Controller(shell, Request("127.0.0.1", "192.0.2.50"));

        controller.Handshake(new ClusterNode { NodeId = "node-x", Hostname = "synthetic-node", IpAddress = "10.9.9.9", Port = 6767, Role = "node", Version = Snacks.AppVersion.Current })
                  .Should().BeOfType<OkObjectResult>();

        shell.Nodes["node-x"].IpAddress.Should().Be("127.0.0.1", "another process on the master cannot speak for a node");
    }

    [Fact]
    public void A_completion_report_is_matched_by_its_socket_peer_whatever_a_loopback_caller_forwards()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" });
        shell.Nodes["node-x"] = new ClusterNode { NodeId = "node-x", Hostname = "synthetic-node", IpAddress = "192.0.2.50", Port = 6767, Role = "node" };
        var controller = Controller(shell, Request("127.0.0.1", "192.0.2.50"));

        controller.ReportCompletion("job-1", default).Should().BeOfType<UnauthorizedObjectResult>("the report did not come from the node");
    }

    private static DefaultHttpContext Request(string peer, string forwardedFor)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        ctx.Request.Headers["X-Forwarded-For"] = forwardedFor;
        return ctx;
    }

    private static ClusterController Controller(ClusterServiceShell shell, HttpContext ctx)
        => new(shell.Service, null!, new NullHubContext(), null!, new FileService(), null!)
        {
            ControllerContext = new ControllerContext { HttpContext = ctx },
        };

    /******************************************************************
     *  The warning names its variable
     ******************************************************************/

    [Fact]
    public void A_malformed_entry_is_reported_under_the_variable_it_came_from()
    {
        var prior = Environment.GetEnvironmentVariable(ClientNetwork.TrustedProxiesVariable);
        try
        {
            Environment.SetEnvironmentVariable(ClientNetwork.TrustedProxiesVariable, "nginx.lan, 172.17.0.2");
            using (CapturingSerilogSink.Install(out var sink))
            {
                ClientNetwork.FromEnvironment(ClientNetwork.TrustedProxiesVariable).Should().HaveCount(1, "the address parses, the name does not");
                // A failure prints every captured event (level, SourceContext, text).
                var shown = string.Join(" | ", sink.Events.Select(CapturingSerilogSink.Show));
                var warning = sink.Lines.Should().ContainSingle(l => l.Contains("nginx.lan", StringComparison.Ordinal), "events: {0}", shown).Subject;
                warning.Should().Contain(ClientNetwork.TrustedProxiesVariable).And.NotContain(ClientNetwork.LocalNetworksVariable);
                // The entry is reported at WARNING (ClientNetwork.FromEnvironment), not merely logged.
                sink.Events.Should().ContainSingle(e => e.Text.Contains("nginx.lan", StringComparison.Ordinal))
                    .Which.Level.Should().Be(Serilog.Events.LogEventLevel.Warning, "an ignored entry of an operator's variable is a configuration warning; events: {0}", shown);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClientNetwork.TrustedProxiesVariable, prior);
        }
    }
}
