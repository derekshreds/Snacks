using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Catalog.Providers.Tmdb;

/// <summary>
///     TMDB image paths and URLs. The only image URLs the server ever builds for TMDB are
///     <c>https://image.tmdb.org/t/p/{size}{path}</c> with a size from a fixed list and a path that passed
///     <see cref="IsValidPath"/> (a single <c>/name.ext</c> segment of safe characters, raster extensions only) —
///     so a provider response can never point the server at another host, scheme, port or path. SVG is never
///     accepted (no SVG anywhere); logos must be PNG.
/// </summary>
public static partial class TmdbImages
{
    /// <summary> The only image host. </summary>
    public const string Host = "image.tmdb.org";

    /// <summary> Base of every image URL. </summary>
    public const string BaseUrl = "https://" + Host + "/t/p/";

    [GeneratedRegex(@"^/[A-Za-z0-9_-]{1,100}\.(jpg|jpeg|png|webp)$", RegexOptions.CultureInvariant)]
    private static partial Regex SafePath();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeYouTubeKey();

    /// <summary> Sizes TMDB serves that this server requests. </summary>
    public static IReadOnlyList<string> Sizes { get; } = ["w92", "w185", "w342", "w500", "w780", "h632", "w1280", "original"];

    /// <summary> <see langword="true"/> for a TMDB raster file path (<c>/abc.jpg</c>); SVG and anything with a host, query or traversal is rejected. </summary>
    /// <param name="path"> The <c>file_path</c> / <c>poster_path</c> value. </param>
    public static bool IsValidPath(string? path) => path != null && SafePath().IsMatch(path);

    /// <summary> <see langword="true"/> for a valid PNG path (the only format accepted for title logos). </summary>
    /// <param name="path"> The logo's <c>file_path</c>. </param>
    public static bool IsValidLogoPath(string? path) => IsValidPath(path) && path!.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    /// <summary> <see langword="true"/> for an 11-character YouTube video id. </summary>
    /// <param name="key"> The video <c>key</c>. </param>
    public static bool IsValidYouTubeKey(string? key) => key != null && SafeYouTubeKey().IsMatch(key);

    /// <summary>
    ///     The size requested per image kind: posters <c>w780</c>, backdrops, logos and episode stills <c>original</c>
    ///     (heroes and Continue tiles on 4K screens; TMDB's still sizes stop at <c>w300</c> below it), portraits
    ///     <c>h632</c>. The artwork store resizes to its own variant widths.
    /// </summary>
    /// <param name="kind"> What the image depicts. </param>
    public static string SizeFor(MetadataImageKind kind) => kind switch
    {
        MetadataImageKind.Poster   => "w780",
        MetadataImageKind.Backdrop => "original",
        MetadataImageKind.Logo     => "original",
        MetadataImageKind.Still    => "original",
        MetadataImageKind.Profile  => "h632",
        _                          => "original",
    };

    /// <summary> Builds the https URL for a validated path; throws for anything else. </summary>
    /// <param name="path"> A path that passed <see cref="IsValidPath"/>. </param>
    /// <param name="size"> One of <see cref="Sizes"/>. </param>
    public static Uri Url(string path, string size)
    {
        if (!IsValidPath(path)) throw new ArgumentException("Not a TMDB image path.", nameof(path));
        if (!Sizes.Contains(size)) throw new ArgumentException("Not a TMDB image size.", nameof(size));
        var uri = new Uri(BaseUrl + size + path, UriKind.Absolute);
        // Defence in depth: the path regex already excludes anything that could change the authority.
        if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, Host, StringComparison.Ordinal) || !uri.IsDefaultPort)
            throw new ArgumentException("TMDB image URLs must use https://image.tmdb.org.", nameof(path));
        return uri;
    }

    /// <summary> A ref for a TMDB path, or <see langword="null"/> when the path is invalid (or not PNG for a logo). </summary>
    /// <param name="path"> The provider's file path. </param>
    /// <param name="kind"> What it depicts. </param>
    /// <param name="language"> ISO 639-1 language of text in the image. </param>
    /// <param name="width"> Original width. </param>
    /// <param name="height"> Original height. </param>
    public static MetadataImageRef? Ref(string? path, MetadataImageKind kind, string? language = null, int? width = null, int? height = null)
    {
        var valid = kind == MetadataImageKind.Logo ? IsValidLogoPath(path) : IsValidPath(path);
        return valid
            ? new MetadataImageRef(MetadataImageOrigin.Tmdb, path!, kind)
            {
                Language = string.IsNullOrWhiteSpace(language) ? null : language,
                Width    = width is > 0 ? width : null,
                Height   = height is > 0 ? height : null,
            }
            : null;
    }
}
