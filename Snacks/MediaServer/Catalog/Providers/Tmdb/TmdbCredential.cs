using System.Security.Cryptography;
using System.Text;
using Snacks.Models;

namespace Snacks.MediaServer.Catalog.Providers.Tmdb;

/// <summary>
///     The TMDB credential from Settings → Integrations: a v3 API key (32 hex characters, sent as the
///     <c>api_key</c> query parameter, which TMDB requires for v3 keys) or a v4 read-access token (sent as
///     <c>Authorization: Bearer</c>). <see cref="ToString"/> never prints the secret; <see cref="Fingerprint"/> is a
///     SHA-256 prefix used for cache keys and "this key was rejected" bookkeeping.
/// </summary>
internal sealed class TmdbCredential
{
    private TmdbCredential(string secret, bool isV3Key)
    {
        Secret      = secret;
        IsV3Key     = isV3Key;
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)))[..16];
    }

    /// <summary> The key or token. Only ever placed in the outgoing request. </summary>
    public string Secret { get; }

    /// <summary> <see langword="true"/> for a v3 key (query parameter); otherwise a v4 bearer token. </summary>
    public bool IsV3Key { get; }

    /// <summary> First 16 hex characters of SHA-256(secret). </summary>
    public string Fingerprint { get; }

    /// <summary>
    ///     Reads the integration config; <see langword="null"/> when TMDB is disabled, has no key, or the key contains
    ///     characters that cannot be sent (whitespace inside, control characters).
    /// </summary>
    /// <param name="config"> The TMDB integration settings. </param>
    public static TmdbCredential? From(TmdbIntegration? config)
    {
        if (config is not { Enabled: true } || string.IsNullOrWhiteSpace(config.ApiKey)) return null;
        var value = config.ApiKey.Trim();
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) value = value[7..].Trim();
        if (value.Length is 0 or > 4096 || value.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch > '~')) return null;
        var isV3 = value.Length == 32 && value.All(Uri.IsHexDigit);
        return new TmdbCredential(value, isV3);
    }

    /// <inheritdoc/>
    public override string ToString() => $"TMDB {(IsV3Key ? "v3 key" : "v4 token")} {Fingerprint}";
}
