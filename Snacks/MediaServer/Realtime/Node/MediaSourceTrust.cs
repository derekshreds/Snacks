using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Snacks.MediaServer.Playback.Ffmpeg;

namespace Snacks.MediaServer.Realtime.Node;

/// <summary>
///     The trust of the node's pre-flight <c>HEAD</c> of an https media source — exactly what its ffmpeg will
///     trust, the CA bundle ffmpeg is given (<c>-ca_file</c>, <see cref="PlaybackHttpInput.SystemCaBundle"/>), never the system
///     store as well. With .NET's own trust (on macOS the Keychain) a master certificate trusted through a private CA or a
///     self-signed certificate would pass the pre-flight and then fail ffmpeg's TLS handshake: the chunk would be charged as a
///     segment failure and the same node kept being chosen. Instead such a node is refused <c>409 source_unavailable</c> before
///     any slot is taken, and the master keeps it off the token route.
/// </summary>
/// <remarks>
///     The host name is still checked as .NET checks it (ffmpeg's OpenSSL verifies it too); only the chain's anchors are the
///     bundle's. No revocation check (ffmpeg's OpenSSL makes none). The bundle is read once per (path, length, write time).
/// </remarks>
internal sealed class MediaSourceTrust
{
    private readonly Func<string?> _bundle;
    private readonly object _sync = new();
    private (string Path, long Length, DateTime Written, X509Certificate2Collection Roots)? _cached;

    /// <summary> Creates the trust. </summary>
    /// <param name="bundle"> Resolves the CA bundle the node's ffmpeg is given (null: none — nothing is trusted). </param>
    public MediaSourceTrust(Func<string?> bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        _bundle = bundle;
    }

    /// <summary> The pre-flight client's <see cref="SslClientAuthenticationOptions.RemoteCertificateValidationCallback"/>. </summary>
    /// <param name="sender"> Unused. </param>
    /// <param name="certificate"> The master's certificate. </param>
    /// <param name="chain"> The chain .NET built (its certificates are used as untrusted intermediates only). </param>
    /// <param name="errors"> .NET's verdict (its chain errors are replaced by the bundle's). </param>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        => Validate(certificate, chain, errors, Roots());

    /// <summary> The bundle's certificates, or null when there is no readable bundle. </summary>
    internal X509Certificate2Collection? Roots()
    {
        var path = _bundle();
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            lock (_sync)
            {
                if (_cached is { } cached && cached.Path == path && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc) return cached.Roots;
                var roots = new X509Certificate2Collection();
                roots.ImportFromPemFile(path);
                _cached = (path, info.Length, info.LastWriteTimeUtc, roots);
                return roots;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Whether <paramref name="certificate"/> chains to one of <paramref name="roots"/> and nothing else is wrong with it (its
    ///     name, its presence). <paramref name="errors"/>' chain part is ignored — whether the system trusts it does not matter.
    /// </summary>
    /// <param name="certificate"> The server's certificate. </param>
    /// <param name="presented"> The chain .NET built, if any (intermediates the server sent). </param>
    /// <param name="errors"> .NET's policy errors. </param>
    /// <param name="roots"> The trust anchors (the CA bundle). </param>
    /// <remarks>
    ///     The chain is built only from what ffmpeg's OpenSSL has with <c>-ca_file</c> — the
    ///     certificates the server sent (<paramref name="presented"/>'s extra store: <c>SslStream</c> puts exactly those there) and the
    ///     bundle's — with certificate downloads off. The certificates of <paramref name="presented"/>'s own chain are not
    ///     used: .NET may have completed it with an intermediate it fetched itself (AIA) or found in a store, which the node's
    ///     ffmpeg never has, so a master that sends only its leaf would pass the pre-flight and then fail every segment's TLS
    ///     handshake. Every element of the built chain but its anchor must also be the leaf, a sent certificate or a bundle
    ///     certificate (<see cref="OnlyKnownCertificates"/>): a store .NET consults on its own (the Linux user CA store, where
    ///     downloaded intermediates are cached) cannot complete it either. The bundle's certificates that are not self-signed
    ///     are path helpers only, as for OpenSSL (a leaf-only master is accepted when the bundle holds its intermediate and root).
    /// </remarks>
    internal static bool Validate(X509Certificate? certificate, X509Chain? presented, SslPolicyErrors errors, X509Certificate2Collection? roots)
    {
        if (certificate == null || roots is not { Count: > 0 }) return false;
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None) return false;
        var anchors = roots.Where(SelfSigned).ToList();
        if (anchors.Count == 0) return false;                              // OpenSSL anchors only at a self-signed bundle certificate
        var leaf = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode      = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;         // ffmpeg never fetches a missing intermediate
            chain.ChainPolicy.CustomTrustStore.AddRange(anchors.ToArray());
            // Untrusted helpers for path building only: the bundle's intermediates and the certificates the server sent.
            foreach (var helper in roots.Where(root => !SelfSigned(root))) chain.ChainPolicy.ExtraStore.Add(helper);
            var sent = presented?.ChainPolicy.ExtraStore ?? [];
            chain.ChainPolicy.ExtraStore.AddRange(sent);
            if (!chain.Build(leaf)) return false;
            // ffmpeg's OpenSSL anchors a chain only at a self-signed certificate of the bundle, so a
            // bundle holding just an intermediate is refused there. .NET's custom-root trust refuses it too on macOS; checking
            // the anchor here keeps the two in agreement on every platform.
            var anchor = chain.ChainElements[^1].Certificate;
            return SelfSigned(anchor)
                   && roots.Any(root => string.Equals(root.Thumbprint, anchor.Thumbprint, StringComparison.OrdinalIgnoreCase))
                   && OnlyKnownCertificates(chain.ChainElements.Select(e => e.Certificate).ToList(), leaf, sent, roots);
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            if (!ReferenceEquals(leaf, certificate)) leaf.Dispose();
        }
    }

    /// <summary>
    ///     Whether every certificate of a built chain but its anchor (the last) is one ffmpeg's OpenSSL has with
    ///     <c>-ca_file</c> — <paramref name="leaf"/>, one of <paramref name="sent"/> (what the server sent) or one of
    ///     <paramref name="bundle"/>. Compared by content.
    /// </summary>
    /// <param name="elements"> The chain's certificates, leaf first, anchor last. </param>
    /// <param name="leaf"> The server's certificate. </param>
    /// <param name="sent"> The certificates the server sent. </param>
    /// <param name="bundle"> The CA bundle. </param>
    internal static bool OnlyKnownCertificates(IReadOnlyList<X509Certificate2> elements, X509Certificate2 leaf, X509Certificate2Collection sent,
                                               X509Certificate2Collection bundle)
    {
        for (var i = 0; i < elements.Count - 1; i++)
        {
            var element = elements[i];
            if (Same(element, leaf) || sent.Any(s => Same(s, element)) || bundle.Any(b => Same(b, element))) continue;
            return false;
        }
        return true;
    }

    /// <summary> Whether <paramref name="certificate"/> names itself as its issuer (a root, the only anchor OpenSSL accepts here). </summary>
    private static bool SelfSigned(X509Certificate2 certificate) => certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

    private static bool Same(X509Certificate2 a, X509Certificate2 b) => a.RawDataMemory.Span.SequenceEqual(b.RawDataMemory.Span);
}
