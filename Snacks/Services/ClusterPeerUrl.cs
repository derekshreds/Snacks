using System.Net;
using System.Net.Sockets;

namespace Snacks.Services;

/// <summary>
///     The base URL <c>{scheme}://{host}:{port}</c> of a cluster peer the cluster knows by its
///     address — a node, the master, a discovery sender. An IPv6 literal is bracketed (<c>http://[2001:db8::5]:6767</c>; a zone
///     id stays as <c>%id</c>, the form .NET resolves): without the brackets the URL was invalid and every call to that peer
///     failed (an IPv6 socket peer, or the IPv6 hop a trusted proxy forwards). An IPv4 address or a host name is written
///     exactly as before.
/// </summary>
public static class ClusterPeerUrl
{
    /// <summary> The peer's base URL, without a trailing slash. </summary>
    /// <param name="useHttps"> Whether the cluster talks HTTPS (<see cref="Models.ClusterConfig.UseHttps"/>). </param>
    /// <param name="host"> The peer's recorded address (IPv4, IPv6 or a host name). </param>
    /// <param name="port"> The peer's port (a missing one is written as nothing, as before). </param>
    public static string Base(bool useHttps, string? host, int? port)
        => $"{(useHttps ? "https" : "http")}://{Host(host)}:{port}";

    /// <summary> <paramref name="host"/> as the host part of a URL: an IPv6 literal in brackets, anything else unchanged. </summary>
    /// <param name="host"> An address or a host name. </param>
    public static string Host(string? host)
    {
        if (string.IsNullOrEmpty(host) || host[0] == '[' || !host.Contains(':')) return host ?? "";
        return IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? "[" + address + "]"
            : host;
    }
}
