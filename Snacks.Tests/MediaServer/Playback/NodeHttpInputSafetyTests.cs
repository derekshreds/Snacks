using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FluentAssertions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     With the real ffmpeg: the node's HTTP source options make ffmpeg read exactly the URL
///     it was given — a <c>302</c> from it is not followed to another host, and an <c>http_proxy</c> in the environment is not used
///     (the token would otherwise reach the redirect target or the proxy's logs), and an https master's certificate is verified —
///     refused when it does not chain to the given CA bundle, accepted when it does. Loopback listeners on ephemeral ports only.
/// </summary>
public sealed class NodeHttpInputSafetyTests
{
    /// <summary> A loopback listener that counts connections and answers each request with <paramref name="answer"/>. </summary>
    private sealed class Listener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _connections;

        public Listener(Func<string, string>? answer = null)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (Exception) { return; }
                    Interlocked.Increment(ref _connections);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                var stream = client.GetStream();
                                var buffer = new byte[8192];
                                var read = await stream.ReadAsync(buffer, _stop.Token);
                                var request = Encoding.ASCII.GetString(buffer, 0, read);
                                var reply = answer?.Invoke(request) ?? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), _stop.Token);
                            }
                            catch (Exception) { /* the test is over */ }
                        }
                    });
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    /// <summary>
    ///     A loopback https listener with a fresh self-signed certificate (SAN 127.0.0.1) that counts completed TLS handshakes and
    ///     the requests received over them (the request line carries the token).
    /// </summary>
    private sealed class TlsListener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _handshakes;
        private int _requests;

        public TlsListener()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            // macOS: an ephemeral key must be re-imported (PKCS#12) before SslStream can use it.
            var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
            Pem = created.ExportCertificatePem();
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (Exception) { return; }
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                await using var tls = new SslStream(client.GetStream());
                                await tls.AuthenticateAsServerAsync(certificate);
                                Interlocked.Increment(ref _handshakes);
                                var buffer = new byte[8192];
                                if (await tls.ReadAsync(buffer, _stop.Token) <= 0) return;
                                Interlocked.Increment(ref _requests);
                                await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);
                            }
                            catch (Exception) { /* the client refused the certificate, or the test is over */ }
                        }
                    });
                }
            });
        }

        public string Pem { get; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Handshakes => Volatile.Read(ref _handshakes);

        public int Requests => Volatile.Read(ref _requests);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    [FfmpegFact]
    public async Task An_https_master_is_verified_and_trusted_through_the_given_ca_bundle()
    {
        using var master = new TlsListener();
        var url = new Uri($"https://127.0.0.1:{master.Port}/api/cluster/media-source/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE");
        var ca = Path.Combine(Directory.CreateTempSubdirectory("snacks-ca-").FullName, "master-ca.pem");
        await File.WriteAllTextAsync(ca, master.Pem);
        try
        {
            var bounded = await PlaybackHttpInput.SupportsBoundedRequestsAsync(PlaybackBinaries.FfmpegPath);
            var (untrustedExit, untrusted) = await RunFfmpegWithErrorAsync(new PlaybackHttpInput(url, boundedRequests: bounded));
            untrustedExit.Should().NotBe(0);
            // Linux CI parity: OpenSSL builds (the macOS one) abort the handshake itself; GnuTLS builds (the Docker
            // image's jellyfin-ffmpeg) finish it and then check the certificate — either way before the request (and its token).
            master.Requests.Should().Be(0, "-tls_verify 1: ffmpeg refuses a certificate it cannot verify before it sends the token");
            untrusted.Should().ContainEquivalentOf("verif", "OpenSSL: \"certificate verify failed\"; GnuTLS: \"failed verification\"");

            var (trustedExit, trusted) = await RunFfmpegWithErrorAsync(new PlaybackHttpInput(url, caFile: ca, boundedRequests: bounded));
            trustedExit.Should().NotBe(0, "the listener answers 404");
            master.Handshakes.Should().BeGreaterThan(0, "with the CA bundle the master's certificate verifies");
            master.Requests.Should().BeGreaterThan(0, "and the request reaches it");
            trusted.Should().NotContainEquivalentOf("verif");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(ca)!, recursive: true);
        }
    }

    private static async Task<(int Exit, string Error)> RunFfmpegWithErrorAsync(PlaybackHttpInput input)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        start.Environment.Remove("SSL_CERT_FILE");
        start.Environment.Remove("SSL_CERT_DIR");
        foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "warning" }) start.ArgumentList.Add(argument);
        foreach (var (name, value) in input.Options)
        {
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }
        foreach (var argument in new[] { "-i", input.Argument, "-f", "null", "-" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        return (process.ExitCode, await stderr);
    }

    private static async Task<int> RunFfmpegAsync(PlaybackHttpInput input, IDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "warning" }) start.ArgumentList.Add(argument);
        foreach (var (name, value) in input.Options)
        {
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }
        foreach (var argument in new[] { "-i", input.Argument, "-f", "null", "-" }) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        await stderr;
        return process.ExitCode;
    }

    [FfmpegFact]
    public async Task A_redirect_from_the_media_source_is_not_followed_to_another_host()
    {
        using var elsewhere = new Listener();
        using var source = new Listener(_ => $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{elsewhere.Port}/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var input = new PlaybackHttpInput(new Uri($"http://127.0.0.1:{source.Port}/api/cluster/media-source/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE"),
                                          boundedRequests: await PlaybackHttpInput.SupportsBoundedRequestsAsync(PlaybackBinaries.FfmpegPath));

        var exit = await RunFfmpegAsync(input);

        exit.Should().NotBe(0, "the source answered only a redirect");
        source.Connections.Should().BeGreaterThan(0);
        elsewhere.Connections.Should().Be(0, "-max_redirects 0: ffmpeg never fetched the redirect target");
    }

    [FfmpegFact]
    public async Task An_http_proxy_in_the_environment_is_not_used()
    {
        using var proxy = new Listener();
        using var source = new Listener();
        var input = new PlaybackHttpInput(new Uri($"http://127.0.0.1:{source.Port}/api/cluster/media-source/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE"),
                                          boundedRequests: await PlaybackHttpInput.SupportsBoundedRequestsAsync(PlaybackBinaries.FfmpegPath));

        await RunFfmpegAsync(input, new Dictionary<string, string> { ["http_proxy"] = $"http://127.0.0.1:{proxy.Port}", ["HTTP_PROXY"] = $"http://127.0.0.1:{proxy.Port}" });

        proxy.Connections.Should().Be(0, "-http_proxy \"\": the token URL never reaches a proxy");
        source.Connections.Should().BeGreaterThan(0, "ffmpeg went to the master directly");
    }
}
