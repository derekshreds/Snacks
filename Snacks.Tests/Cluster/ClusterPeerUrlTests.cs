using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     A cluster peer recorded at an IPv6 literal gets a valid base URL (<c>http://[2001:db8::5]:6767</c>);
///     before, <c>{scheme}://{IpAddress}:{port}</c> gave <c>http://2001:db8::5:6767</c>, which no client can call, so batch dispatch,
///     completions and diagnostics to that node failed. IPv4 addresses and host names are written exactly as before.
/// </summary>
public sealed class ClusterPeerUrlTests
{
    [Theory]
    [InlineData(false, "192.168.1.5", 6767, "http://192.168.1.5:6767")]          // IPv4: byte for byte HEAD's format
    [InlineData(true, "10.0.0.2", 443, "https://10.0.0.2:443")]                  // a default port is still written
    [InlineData(false, "nas.local", 6767, "http://nas.local:6767")]              // a host name
    [InlineData(false, "2001:db8::5", 6767, "http://[2001:db8::5]:6767")]
    [InlineData(true, "2001:0db8:0000:0000:0000:0000:0000:0005", 6767, "https://[2001:db8::5]:6767")]
    [InlineData(false, "[2001:db8::5]", 6767, "http://[2001:db8::5]:6767")]      // already bracketed
    [InlineData(false, "::ffff:192.0.2.1", 6767, "http://[::ffff:192.0.2.1]:6767")]
    [InlineData(false, "fe80::1%4", 6767, "http://[fe80::1%4]:6767")]            // a zone id, as .NET resolves it
    public void A_peer_url_brackets_an_ipv6_literal_and_keeps_everything_else(bool https, string host, int port, string expected)
        => ClusterPeerUrl.Base(https, host, port).Should().Be(expected);

    [Theory]
    [InlineData("2001:db8::5", "2001:db8::5")]
    [InlineData("fe80::1%4", "fe80::1%4")]
    [InlineData("192.168.1.5", "192.168.1.5")]
    public void Every_peer_url_parses_back_to_its_address_and_port(string host, string dnsHost)
    {
        var uri = new Uri(ClusterPeerUrl.Base(false, host, 6767) + "/api/cluster/heartbeat");
        uri.DnsSafeHost.Should().Be(dnsHost);
        uri.Port.Should().Be(6767);
    }

    [Theory]
    [InlineData(false, "192.168.1.5", 6767, "http://192.168.1.5:6767/")]
    [InlineData(true, "192.168.1.5", 8443, "https://192.168.1.5:8443/")]
    [InlineData(false, "2001:db8::5", 6767, "http://[2001:db8::5]:6767/")]
    [InlineData(true, "nas.local", 6767, "https://nas.local:6767/")]
    [InlineData(false, " 10.0.0.2 ", 6767, "http://10.0.0.2:6767/")]
    [InlineData(false, "", 6767, null)]
    [InlineData(false, null, 6767, null)]
    [InlineData(false, "unknown", 6767, null)]
    [InlineData(false, "0.0.0.0", 6767, null)]
    [InlineData(false, "::", 6767, null)]
    [InlineData(false, "192.168.1.5", 0, null)]
    [InlineData(false, "192.168.1.5", 70000, null)]
    [InlineData(false, "evil.example/@x", 6767, null)]
    public void A_node_card_links_to_the_nodes_web_ui_only_at_a_known_address(bool https, string? host, int port, string? expected)
        => ClusterPeerUrl.WebUrl(https, host, port).Should().Be(expected);

    [Fact]
    public void Node_links_name_every_other_node_with_a_known_address_and_never_this_one()
    {
        var config = new ClusterConfig { NodeId = "self", UseHttps = true };
        var links = Snacks.Controllers.ClusterAdminController.NodeLinks(
        [
            new ClusterNode { NodeId = "self", IpAddress = "10.0.0.1", Port = 6767 },
            new ClusterNode { NodeId = "node-a", IpAddress = "10.0.0.2", Port = 6767 },
            new ClusterNode { NodeId = "node-b", IpAddress = "fd00::2", Port = 7000 },
            new ClusterNode { NodeId = "node-c", IpAddress = "", Port = 6767 },
        ], config);

        links.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["node-a"] = "https://10.0.0.2:6767/",
            ["node-b"] = "https://[fd00::2]:7000/",
        });
    }

    [Fact]
    public void A_missing_port_is_written_as_nothing_as_before()
        => ClusterPeerUrl.Base(false, "192.168.1.5", null).Should().Be("http://192.168.1.5:");

    [Fact]
    public void A_master_recorded_at_an_ipv6_literal_is_called_at_a_valid_url()
    {
        using var shell = new ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "node", NodeName = "synthetic-node" });
        shell.Nodes["master-1"] = new ClusterNode { NodeId = "master-1", Hostname = "synthetic-master", IpAddress = "2001:db8::5", Port = 6767, Role = "master" };
        var url = shell.Service.ResolveMasterUrl();
        url.Should().Be("http://[2001:db8::5]:6767");
        new Uri(url! + "/api/cluster/heartbeat").DnsSafeHost.Should().Be("2001:db8::5");

        shell.Nodes["master-1"].IpAddress = "192.168.1.5";
        shell.Service.ResolveMasterUrl().Should().Be("http://192.168.1.5:6767", "an IPv4 master as before");
    }
}
