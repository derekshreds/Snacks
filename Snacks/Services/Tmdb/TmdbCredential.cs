using System.Security.Cryptography;
using System.Text;
using Snacks.Models;

namespace Snacks.Services.Tmdb;

/// <summary>
///     The TMDB credential a request uses: the key or token from Settings → Connections → TMDb — a v3 API key (32 hex
///     characters, sent as the <c>api_key</c> query parameter, which TMDB requires for v3 keys) or a v4 read-access
///     token (sent as <c>Authorization: Bearer</c>) — or, when that field is empty, Snacks' built-in v4 token
///     (<see cref="TmdbBuiltInCredential"/>). Every TMDB caller goes through <see cref="Resolve"/>. <see cref="ToString"/>
///     never prints the secret; <see cref="Fingerprint"/> is a SHA-256 prefix used for cache keys and "this key was
///     rejected" bookkeeping.
/// </summary>
internal sealed class TmdbCredential
{
    private TmdbCredential(string secret, bool isV3Key, bool isBuiltIn)
    {
        Secret      = secret;
        IsV3Key     = isV3Key;
        IsBuiltIn   = isBuiltIn;
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)))[..16];
    }

    /// <summary> The key or token. Only ever placed in the outgoing request. </summary>
    public string Secret { get; }

    /// <summary> <see langword="true"/> for a v3 key (query parameter); otherwise a v4 bearer token. </summary>
    public bool IsV3Key { get; }

    /// <summary> <see langword="true"/> for Snacks' built-in token (the user entered none). </summary>
    public bool IsBuiltIn { get; }

    /// <summary> First 16 hex characters of SHA-256(secret). </summary>
    public string Fingerprint { get; }

    /// <summary>
    ///     The credential for a TMDB request: the user's key or token when the field holds one, otherwise Snacks'
    ///     built-in token. <see langword="null"/> when the user's entry cannot be sent (whitespace inside, control
    ///     characters) — a broken entry is never silently replaced by the built-in token — or when no built-in
    ///     token is in effect (tests). The transcoder's "original-language lookup" switch is not read here: that
    ///     caller checks it itself.
    /// </summary>
    /// <param name="config"> The TMDB settings from Settings → Connections. </param>
    /// <param name="builtInToken"> The built-in token; <see cref="TmdbBuiltInCredential.Token"/> by default. </param>
    public static TmdbCredential? Resolve(TmdbIntegration? config, string? builtInToken = null)
    {
        if (!string.IsNullOrWhiteSpace(config?.ApiKey)) return From(config);
        var token = builtInToken ?? TmdbBuiltInCredential.Token;
        return string.IsNullOrWhiteSpace(token) ? null : Parse(token, isBuiltIn: true);
    }

    /// <summary>
    ///     The user's own key or token from the settings, whatever the lookup switch says; <see langword="null"/> when the
    ///     field is empty or holds characters that cannot be sent.
    /// </summary>
    /// <param name="config"> The TMDB settings. </param>
    public static TmdbCredential? From(TmdbIntegration? config) =>
        string.IsNullOrWhiteSpace(config?.ApiKey) ? null : Parse(config.ApiKey, isBuiltIn: false);

    private static TmdbCredential? Parse(string raw, bool isBuiltIn)
    {
        var value = raw.Trim();
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) value = value[7..].Trim();
        if (value.Length is 0 or > 4096 || value.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch > '~')) return null;
        var isV3 = value.Length == 32 && value.All(Uri.IsHexDigit);
        return new TmdbCredential(value, isV3, isBuiltIn);
    }

    /// <inheritdoc/>
    public override string ToString() => $"TMDB {(IsBuiltIn ? "built-in token" : IsV3Key ? "v3 key" : "v4 token")} {Fingerprint}";
}
