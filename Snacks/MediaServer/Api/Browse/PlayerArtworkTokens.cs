using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     The player API's artwork URLs: <c>/api/media/v1/artwork/{token}</c>, where the token
///     is the artwork-store content key (the SHA-256 of the image bytes) encrypted under a per-server secret — never the
///     content key itself.
///     <list type="bullet">
///         <item><b>Why:</b> the content key of a public image (a TMDB poster) can be computed by anyone, so a key-addressed
///               route would let a profile probe whether the server holds a title it may not see (200 vs 404). A token can
///               only come from a policy-filtered response.</item>
///         <item><b>Shape:</b> the token keeps the key's shape — 64 lower-case hex — which the player shell's route allow-list
///               requires. Each 16-byte half of the key is one AES-256 block (ECB): a pseudo-random permutation of a
///               uniformly random value, so tokens are unguessable without the secret, and decrypting needs no lookup and
///               no database. A token decrypting to a key the store lacks (a guessed, mixed or raw content key) is simply
///               not found.</item>
///         <item><b>Secret:</b> 32 random bytes in <see cref="FileName"/> next to the database, created on first use and
///               never rotated while the process runs (artwork URLs sit inside response bodies whose ETags do not include
///               it; a restart already moves every ETag through <c>CatalogRevision.Epoch</c>). A database without a file
///               path gets a per-process secret.</item>
///         <item><b>Private family</b>: a resume frame is one profile's picture, so its URL uses a second key
///               derived from the same secret (<c>HMAC-SHA256(secret, "private-artwork")</c>) — same shape, so the shell's
///               allow-list is unchanged — and the route serves what it resolves with <c>Cache-Control: private, no-store</c>
///               (a shared device's disk cache does not keep it across profiles). The route tries the shared family first:
///               every URL issued before keeps working, and a poster costs nothing more.</item>
///     </list>
///     The control panel keeps addressing artwork by content key (<c>/api/media-server/artwork/{key}</c>, admin only).
/// </summary>
public sealed class PlayerArtworkTokens
{
    /// <summary> Name of the secret file beside the media server database. </summary>
    public const string FileName = "mediaserver.artwork.key";

    /// <summary> Path prefix of every player artwork URL. </summary>
    public const string UrlPrefix = "/api/media/v1/artwork/";

    private static readonly ConcurrentDictionary<string, Lazy<PlayerArtworkTokens>> ByDatabase = new(StringComparer.Ordinal);

    /// <summary> The label of the private family's key derivation. </summary>
    private static readonly byte[] PrivateLabel = "private-artwork"u8.ToArray();

    private readonly Aes  _aes;
    private readonly Aes  _private;
    private readonly Lock _lock = new();

    private PlayerArtworkTokens(byte[] secret)
    {
        _aes         = Aes.Create();
        _aes.Key     = secret;
        _private     = Aes.Create();
        _private.Key = HMACSHA256.HashData(secret, PrivateLabel);
    }

    /// <summary> The tokens of the server whose database <paramref name="db"/> opens (no connection is opened; cached). </summary>
    /// <param name="db"> A context of the media server database. </param>
    public static PlayerArtworkTokens For(MediaServerDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var source = db.Database.GetDbConnection().DataSource;
        var path   = string.IsNullOrWhiteSpace(source) || source.Contains(":memory:", StringComparison.OrdinalIgnoreCase) ? "" : Path.GetFullPath(source);
        return ByDatabase.GetOrAdd(path, database => new Lazy<PlayerArtworkTokens>(() => new PlayerArtworkTokens(LoadSecret(database)),
                                                                                   LazyThreadSafetyMode.PublicationOnly)).Value;
    }

    /// <summary> <c>/api/media/v1/artwork/{token}</c> for a content key, or <see langword="null"/> for a missing or malformed key. </summary>
    /// <param name="key"> Artwork-store content key. </param>
    public string? Url(string? key) => ArtworkKeys.IsValid(key) ? UrlPrefix + Encode(key!) : null;

    /// <summary>
    ///     The private-family URL of a content key — one profile's picture (a resume frame), served
    ///     <c>private, no-store</c> — or <see langword="null"/> for a missing or malformed key.
    /// </summary>
    /// <param name="key"> Artwork-store content key. </param>
    public string? PrivateUrl(string? key) => ArtworkKeys.IsValid(key) ? UrlPrefix + Encode(key!, _private) : null;

    /// <summary> The URL token of a content key (64 lower-case hex). </summary>
    /// <param name="key"> A valid content key. </param>
    public string Encode(string key) => Encode(key, _aes);

    /// <summary> The content key a URL token stands for; <see langword="false"/> for anything that is not a token's shape. </summary>
    /// <param name="token"> The URL segment. </param>
    /// <param name="key"> The content key (it may not exist in the store). </param>
    public bool TryResolve(string? token, out string key) => TryResolve(token, _aes, out key);

    /// <summary>
    ///     The content key <paramref name="token"/> stands for in the private family (tried after the shared one
    ///     missed the store); <see langword="false"/> for anything that is not a token's shape.
    /// </summary>
    /// <param name="token"> The URL segment. </param>
    /// <param name="key"> The content key (it may not exist in the store). </param>
    public bool TryResolvePrivate(string? token, out string key) => TryResolve(token, _private, out key);

    private string Encode(string key, Aes family)
    {
        if (!ArtworkKeys.IsValid(key)) throw new ArgumentException("Not an artwork key.", nameof(key));
        var plain = Convert.FromHexString(key);
        byte[] cipher;
        lock (_lock) cipher = family.EncryptEcb(plain, PaddingMode.None);
        return Convert.ToHexStringLower(cipher);
    }

    private bool TryResolve(string? token, Aes family, out string key)
    {
        key = "";
        if (!ArtworkKeys.IsValid(token)) return false;
        var cipher = Convert.FromHexString(token!);
        byte[] plain;
        lock (_lock) plain = family.DecryptEcb(cipher, PaddingMode.None);
        key = Convert.ToHexStringLower(plain);
        return true;
    }

    /******************************************************************
     *  Secret
     ******************************************************************/

    private static byte[] LoadSecret(string databasePath)
    {
        if (databasePath.Length == 0) return RandomNumberGenerator.GetBytes(32);
        var path = Path.Combine(Path.GetDirectoryName(databasePath)!, FileName);
        if (TryRead(path) is { } existing) return existing;

        // Created once: temp file + rename, never overwriting a file another thread or process created meanwhile.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            File.Move(temp, path, overwrite: TryRead(path) == null && File.Exists(path));
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another writer won; use its secret.
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return TryRead(path) ?? throw new IOException($"The artwork URL secret {path} could not be created.");
    }

    private static byte[]? TryRead(string path)
    {
        try
        {
            var text = File.ReadAllText(path).Trim();
            return text.Length == 64 && text.All(Uri.IsHexDigit) ? Convert.FromHexString(text) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
