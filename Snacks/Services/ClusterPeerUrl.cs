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

    /// <summary>
    ///     The peer's web UI (<c>{scheme}://{host}:{port}/</c>) for a link on its cluster card, or null when its address is not
    ///     known (blank, <c>unknown</c>, a wildcard) or its port is not a valid one.
    /// </summary>
    /// <param name="useHttps"> Whether the cluster talks HTTPS. </param>
    /// <param name="host"> The peer's recorded address. </param>
    /// <param name="port"> The peer's port. </param>
    public static string? WebUrl(bool useHttps, string? host, int port)
    {
        var trimmed = host?.Trim();
        if (string.IsNullOrEmpty(trimmed) || port is <= 0 or > 65535) return null;
        if (trimmed is "unknown" or "0.0.0.0" or "::" or "[::]" || trimmed.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#' or '@')) return null;
        return Base(useHttps, trimmed, port) + "/";
    }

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
