using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snacks.Services.Updates;

/// <summary> What the running image provides, from the file the Dockerfile writes (<see cref="ContainerRelease.ImageInfoPath"/>). </summary>
public sealed record ImageInfo
{
    /// <summary> Raised in the Dockerfile whenever the image changes in a way a server release may depend on. </summary>
    public int    ImageLevel     { get; init; }
    /// <summary> The .NET runtime's major version (the release is a framework-dependent build). </summary>
    public int    DotnetMajor    { get; init; }
    /// <summary> The jellyfin-ffmpeg package version the image installs, e.g. <c>7.1.4-3</c>. </summary>
    public string JellyfinFfmpeg { get; init; } = "";
    /// <summary> <c>x64</c> or <c>arm64</c>. </summary>
    public string Arch           { get; init; } = "";
}

/// <summary> What a server release needs from the image it runs in. </summary>
public sealed record ReleaseRequirements
{
    public int    ImageLevel     { get; init; }
    public int    DotnetMajor    { get; init; }
    public string JellyfinFfmpeg { get; init; } = "";
}

/// <summary>
///     The signed description of one server release tarball (<c>snacks-server-&lt;version&gt;-linux-&lt;arch&gt;.manifest.json</c>,
///     signed in <c>….manifest.json.sig</c>): the version, the tarball's name, size and SHA-256, and what it needs from the
///     image.
/// </summary>
public sealed record ReleaseManifest
{
    public string Version  { get; init; } = "";
    public string Arch     { get; init; } = "";
    public string File     { get; init; } = "";
    public long   Size     { get; init; }
    public string Sha256   { get; init; } = "";
    public ReleaseRequirements Requires { get; init; } = new();
}

/// <summary>
///     The in-container updater's rules, kept pure for tests. A Docker or Unraid container updates its server app without a
///     new image: the release's framework-dependent build is downloaded into the persisted <c>/app/work/app/&lt;version&gt;/</c>,
///     and the image's entrypoint (a small supervisor) runs the newer of that and the image's own <c>/app</c>. Trust is
///     anchored in the image: a manifest is accepted only with a valid ECDSA P-256 signature by the public key the image
///     carries (<see cref="PublicKeyPath"/>), and the tarball only when it matches the manifest's size and SHA-256.
/// </summary>
public static class ContainerRelease
{
    /// <summary> The app's exit code that asks the supervisor to start the newest version (an update was staged). </summary>
    public const int RestartExitCode = 75;

    /// <summary> Written by the Dockerfile: what the image provides. </summary>
    public const string ImageInfoPath = "/etc/snacks/image.json";

    /// <summary> The release-signing public key (PEM) the image trusts; empty when the image was built without one. </summary>
    public const string PublicKeyPath = "/etc/snacks/release-signing.pub";

    /// <summary> Set by the entrypoint when its supervisor runs the app (an older image's entrypoint does not). </summary>
    public const string SupervisorVariable = "SNACKS_SUPERVISOR";

    /// <summary> <c>false</c> turns the in-container updater off (the notice then gives the image command, as before). </summary>
    public const string OptOutVariable = "SNACKS_CONTAINER_UPDATES";

    /// <summary> Where releases are downloaded from; <c>v&lt;version&gt;/</c> is appended. Overridable for tests. </summary>
    public const string DefaultDownloadBase = "https://github.com/derekshreds/Snacks/releases/download";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented               = true,
    };

    /// <summary> <c>snacks-server-3.1.0-linux-arm64</c>: the release assets' common name. </summary>
    public static string AssetBaseName(string version, string arch) => $"snacks-server-{version}-linux-{arch}";

    /// <summary> Reads the image's description; null when missing or unreadable (an image from before this updater). </summary>
    public static ImageInfo? LoadImageInfo(string path = ImageInfoPath)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<ImageInfo>(File.ReadAllText(path), Json) : null; }
        catch (Exception ex) { Log.Debug(ex, "Updates: unreadable image description {Path}", path); return null; }
    }

    /// <summary> Reads the image's release-signing public key; null when the image carries none. </summary>
    public static string? LoadPublicKey(string path = PublicKeyPath)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var pem = File.ReadAllText(path).Trim();
            return pem.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal) ? pem : null;
        }
        catch { return null; }
    }

    /// <summary> Parses a manifest; null when it is not one. </summary>
    public static ReleaseManifest? ParseManifest(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<ReleaseManifest>(bytes, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary> Serialises a manifest the way the release build writes it (the bytes that are signed). </summary>
    public static byte[] SerializeManifest(ReleaseManifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, Json);

    /// <summary>
    ///     True when <paramref name="signatureDer"/> is an ECDSA P-256 / SHA-256 signature (DER, as <c>openssl dgst -sha256
    ///     -sign</c> writes it) of exactly <paramref name="manifest"/> by <paramref name="publicKeyPem"/>. Never throws.
    /// </summary>
    public static bool VerifySignature(byte[] manifest, byte[] signatureDer, string? publicKeyPem)
    {
        if (string.IsNullOrWhiteSpace(publicKeyPem) || signatureDer.Length == 0) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            if (key.KeySize != 256) return false;
            return key.VerifyData(manifest, signatureDer, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Why this release cannot run in this image — null when it can. The manifest must name the version asked for and
    ///     this image's architecture; it needs this image's .NET major version and jellyfin-ffmpeg build, and an image
    ///     level no higher than this image's. Otherwise only a new image brings it.
    /// </summary>
    public static string? CheckRequirements(ReleaseManifest manifest, ImageInfo image, string expectedVersion)
    {
        if (manifest.Version != expectedVersion) return $"the release describes v{manifest.Version}, not v{expectedVersion}";
        if (!string.Equals(manifest.Arch, image.Arch, StringComparison.Ordinal)) return $"the release is for {manifest.Arch}, this image is {image.Arch}";
        if (string.IsNullOrEmpty(manifest.File) || manifest.File.Contains('/') || manifest.File.Contains('\\') || manifest.File.StartsWith('.'))
            return "the release names no usable file";
        if (!System.Text.RegularExpressions.Regex.IsMatch(manifest.Sha256, "^[0-9a-f]{64}$")) return "the release has no SHA-256";
        var r = manifest.Requires;
        if (r.ImageLevel > image.ImageLevel) return $"v{manifest.Version} needs a newer image (image level {r.ImageLevel}, this one is {image.ImageLevel})";
        if (r.DotnetMajor != image.DotnetMajor) return $"v{manifest.Version} needs a new image (.NET {r.DotnetMajor}, this one has .NET {image.DotnetMajor})";
        if (!string.Equals(r.JellyfinFfmpeg, image.JellyfinFfmpeg, StringComparison.Ordinal))
            return $"v{manifest.Version} needs a new image (jellyfin-ffmpeg {r.JellyfinFfmpeg}, this one has {image.JellyfinFfmpeg})";
        return null;
    }

    /// <summary> True when the file at <paramref name="path"/> has the manifest's size and SHA-256. </summary>
    public static async Task<bool> MatchesAsync(string path, ReleaseManifest manifest, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != manifest.Size) return false;
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(hash), System.Text.Encoding.ASCII.GetBytes(manifest.Sha256));
    }
}
