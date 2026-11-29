using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Snacks.MediaServer.Realtime.Node;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The node's pre-flight <c>HEAD</c> of an https media source trusts exactly what its ffmpeg will — the CA
///     bundle ffmpeg is given — whatever this machine's own store (the macOS Keychain) says. A certificate the system trusts but
///     the bundle does not anchor is refused (it would fail ffmpeg's handshake after the pre-flight passed); one the bundle anchors
///     is trusted even when the system does not; a wrong name is refused either way. Synthetic certificates only.
/// </summary>
public sealed class MediaSourceTrustTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-trust-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private static X509Certificate2 Authority(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }

    private static X509Certificate2 Leaf(X509Certificate2 issuer)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var serial = RandomNumberGenerator.GetBytes(12);
        return request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-4), DateTimeOffset.UtcNow.AddMinutes(50), serial);
    }

    /// <summary> The chain as .NET would hand it to the callback for a server it trusts through <paramref name="trustedBy"/> (its "Keychain"). </summary>
    private static X509Chain Presented(X509Certificate2 leaf, X509Certificate2 trustedBy)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.Add(trustedBy);
        chain.Build(leaf).Should().BeTrue("the test's stand-in for the system store anchors it");
        return chain;
    }

    [Fact]
    public void Only_the_ca_bundle_anchors_the_masters_certificate()
    {
        using var privateCa = Authority("synthetic private ca");
        using var publicCa = Authority("synthetic bundle ca");
        using var leaf = Leaf(privateCa);
        using var presented = Presented(leaf, privateCa);
        var bundleWithout = new X509Certificate2Collection { publicCa };
        var bundleWith = new X509Certificate2Collection { publicCa, privateCa };

        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.None, bundleWithout)
                        .Should().BeFalse("the system trusts it (a Keychain-trusted private CA), the bundle ffmpeg gets does not: ffmpeg would refuse it");
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, bundleWith)
                        .Should().BeTrue("the bundle anchors it, whatever the system says");
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.None, bundleWith).Should().BeTrue();
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateNameMismatch, bundleWith)
                        .Should().BeFalse("the host name is still checked");
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateNotAvailable, bundleWith).Should().BeFalse();
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.None, null).Should().BeFalse("no bundle: nothing is trusted");
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.None, new X509Certificate2Collection()).Should().BeFalse();
        MediaSourceTrust.Validate(null, presented, SslPolicyErrors.None, bundleWith).Should().BeFalse();
    }

    /// <summary> An intermediate CA issued by <paramref name="root"/> (may sign leaves, not other CAs). </summary>
    private static X509Certificate2 Intermediate(X509Certificate2 root, string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var serial = RandomNumberGenerator.GetBytes(12);
        using var issued = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(55), serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }

    /// <summary>
    ///     The chain as <c>SslStream</c> hands it to the validation callback for a server that sent its leaf and its intermediate:
    ///     the sent certificates are the chain policy's extra store, and the chain .NET built from them (against a system store
    ///     that knows neither CA here) holds the leaf and the intermediate.
    /// </summary>
    private static X509Chain SentWithIntermediate(X509Certificate2 leaf, X509Certificate2 intermediate)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ExtraStore.Add(intermediate);
        chain.Build(leaf);                                                // untrusted root: false, but the elements are built
        chain.ChainElements.Select(e => e.Certificate.Thumbprint).Should().Contain(intermediate.Thumbprint, "the path to the intermediate is built from the sent certificates");
        return chain;
    }

    [Fact]
    public void A_leaf_sent_with_its_intermediate_is_trusted_through_a_bundle_that_holds_only_the_root_and_never_through_the_intermediate_alone()
    {
        // The usual layout — a leaf issued by an intermediate CA, the master sending both,
        // the node's bundle holding the root. ffmpeg's OpenSSL builds the path through the sent intermediate and accepts it; the
        // pre-flight must too, or the node would refuse every chunk of a correctly configured master and stay excluded. A bundle
        // holding only the intermediate is refused by OpenSSL (it wants a self-signed anchor) and must be refused here as well.
        using var root = Authority("synthetic root ca");
        using var intermediate = Intermediate(root, "synthetic intermediate ca");
        using var leaf = Leaf(intermediate);
        using var presented = SentWithIntermediate(leaf, intermediate);

        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { root })
                        .Should().BeTrue("the root anchors the path the server-sent intermediate completes");
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { intermediate })
                        .Should().BeFalse("an intermediate is no anchor: ffmpeg's OpenSSL refuses such a bundle");
        MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { intermediate, root })
                        .Should().BeTrue("both in the bundle: the root still anchors it");
        MediaSourceTrust.Validate(leaf, null, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { root })
                        .Should().BeFalse("without the sent intermediate no path reaches the root");
    }

    [Fact]
    public void The_bundle_is_read_once_per_version_and_a_missing_one_trusts_nothing()
    {
        using var first = Authority("synthetic first ca");
        using var second = Authority("synthetic second ca");
        var path = Path.Combine(_work, "bundle.pem");
        File.WriteAllText(path, first.ExportCertificatePem() + "\n");
        string? bundle = path;
        var trust = new MediaSourceTrust(() => bundle);

        var roots = trust.Roots()!;
        roots.Should().ContainSingle();
        trust.Roots().Should().BeSameAs(roots, "unchanged: not parsed again");

        File.WriteAllText(path, first.ExportCertificatePem() + "\n" + second.ExportCertificatePem() + "\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        trust.Roots()!.Count.Should().Be(2, "a changed bundle is read again");

        bundle = Path.Combine(_work, "absent.pem");
        trust.Roots().Should().BeNull();
        bundle = null;
        trust.Roots().Should().BeNull();
    }

    /******************************************************************
     *  Only what ffmpeg's OpenSSL has with -ca_file
     ******************************************************************/

    /// <summary> A leaf issued by <paramref name="issuer"/> whose AIA names <paramref name="caIssuers"/> (where its issuer can be fetched). </summary>
    private static X509Certificate2 LeafWithAia(X509Certificate2 issuer, string caIssuers)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [caIssuers]));
        return request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-4), DateTimeOffset.UtcNow.AddMinutes(50), RandomNumberGenerator.GetBytes(12));
    }

    /// <summary>
    ///     The chain <c>SslStream</c> hands the callback for a master that sent only its leaf, when .NET completed it with an
    ///     intermediate it obtained itself (AIA, a store): the intermediate is in the chain, the extra store (what was sent) is empty.
    /// </summary>
    private static X509Chain CompletedByTheClient(X509Certificate2 leaf, X509Certificate2 intermediate)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ExtraStore.Add(intermediate);
        chain.Build(leaf);
        chain.ChainPolicy.ExtraStore.Clear();                              // what the server sent: nothing beyond the leaf
        chain.ChainElements.Select(e => e.Certificate.Thumbprint).Should().Contain(intermediate.Thumbprint);
        return chain;
    }

    [Fact]
    public void A_leaf_only_master_whose_intermediate_the_client_found_itself_is_refused_as_ffmpeg_refuses_it()
    {
        using var root = Authority("synthetic root ca");
        using var intermediate = Intermediate(root, "synthetic intermediate ca");
        using var leaf = Leaf(intermediate);
        using var completed = CompletedByTheClient(leaf, intermediate);

        MediaSourceTrust.Validate(leaf, completed, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { root })
                        .Should().BeFalse("ffmpeg's OpenSSL has only the sent leaf and the bundle's root: no path (OpenSSL matrix row 3)");
        MediaSourceTrust.Validate(leaf, completed, SslPolicyErrors.None, new X509Certificate2Collection { root })
                        .Should().BeFalse("whatever .NET's own verdict was");
        using var sent = SentWithIntermediate(leaf, intermediate);
        MediaSourceTrust.Validate(leaf, sent, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { root })
                        .Should().BeTrue("the master sent its intermediate (row 1)");
        MediaSourceTrust.Validate(leaf, completed, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { root, intermediate })
                        .Should().BeTrue("a bundle holding the intermediate and its root completes a leaf-only master, as for OpenSSL (row 4)");
        MediaSourceTrust.Validate(leaf, null, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { intermediate, root })
                        .Should().BeTrue();
    }

    [Fact]
    public void Every_certificate_of_the_built_chain_but_its_anchor_must_be_the_leaf_a_sent_one_or_a_bundle_one()
    {
        using var root = Authority("synthetic root ca");
        using var intermediate = Intermediate(root, "synthetic intermediate ca");
        using var stranger = Intermediate(root, "synthetic cached ca");
        using var leaf = Leaf(intermediate);
        var none = new X509Certificate2Collection();
        var bundle = new X509Certificate2Collection { root };

        MediaSourceTrust.OnlyKnownCertificates([leaf, intermediate, root], leaf, new X509Certificate2Collection { intermediate }, bundle)
                        .Should().BeTrue("sent intermediate, bundle root");
        MediaSourceTrust.OnlyKnownCertificates([leaf, intermediate, root], leaf, none, new X509Certificate2Collection { intermediate, root })
                        .Should().BeTrue("the bundle's intermediate");
        MediaSourceTrust.OnlyKnownCertificates([leaf, intermediate, root], leaf, none, bundle)
                        .Should().BeFalse("an intermediate from nowhere ffmpeg looks (an AIA fetch, a cache)");
        MediaSourceTrust.OnlyKnownCertificates([leaf, intermediate, root], leaf, new X509Certificate2Collection { stranger }, bundle)
                        .Should().BeFalse("compared by content, not by issuer");
        MediaSourceTrust.OnlyKnownCertificates([leaf, root], leaf, none, bundle).Should().BeTrue("a leaf the root signed");
        MediaSourceTrust.OnlyKnownCertificates([root], root, none, bundle).Should().BeTrue("a self-signed leaf in the bundle");
    }

    [Fact]
    public async Task A_leaf_whose_aia_names_its_intermediate_is_refused_without_a_download()
    {
        // A tiny HTTP server that answers every request with the intermediate (DER) and counts them: the leaf's AIA points at it.
        // .NET on Linux completes a chain by AIA when downloads are allowed (the shape that passed the pre-flight there); with
        // downloads off nothing is fetched and the leaf-only master is refused on every platform.
        using var root = Authority("synthetic root ca");
        using var intermediate = Intermediate(root, "synthetic aia intermediate ca");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var fetches = 0;
        using var stop = new CancellationTokenSource();
        var der = intermediate.RawData;
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (OperationCanceledException) { return; }
                using (client)
                {
                    Interlocked.Increment(ref fetches);
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer, stop.Token);
                    var head = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/pkix-cert\r\nContent-Length: {der.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, stop.Token);
                    await stream.WriteAsync(der, stop.Token);
                }
            }
        });
        try
        {
            using var leaf = LeafWithAia(intermediate, $"http://127.0.0.1:{port}/int.der");
            using var presented = new X509Chain();
            presented.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            presented.ChainPolicy.DisableCertificateDownloads = true;    // the presented chain's own downloads are not under test
            presented.Build(leaf);

            MediaSourceTrust.Validate(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection { root })
                            .Should().BeFalse("ffmpeg would refuse the leaf-only master");
            Volatile.Read(ref fetches).Should().Be(0, "the pre-flight never downloads a certificate ffmpeg would not have");
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await server;
        }
    }
}
