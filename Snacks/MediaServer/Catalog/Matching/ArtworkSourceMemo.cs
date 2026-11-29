using System.Globalization;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;

namespace Snacks.MediaServer.Catalog.Matching;

/// <summary>
///     Names a provider image for the artwork store's source record (<see cref="IArtworkStore.FindSourceAsync"/> /
///     <see cref="IArtworkStore.RememberSourceAsync"/>), so routine refreshes do not download unchanged images again —
///     also after a restart and in libraries of any size (the record lives on disk beside the originals). A TMDB file
///     path never changes content (a new upload gets a new path); a local fixture file is named with its size and
///     modification time, so an edited file is fetched again. An admin Refresh or Fix match ignores the record.
/// </summary>
internal static class ArtworkSourceMemo
{
    /// <summary> Bumped when the naming changes (old records are then simply never found again and age out). </summary>
    private const string Version = "v1";

    /// <summary>
    ///     The source name of <paramref name="image"/> from <paramref name="provider"/>; <see langword="null"/> when it cannot be
    ///     named (a missing file). A TMDB image's name carries the size it is fetched at (<see cref="TmdbImages.SizeFor"/>): a
    ///     record made at another size (episode stills were once fetched at <c>w780</c>, now <c>original</c>) is never found again,
    ///     so the next match downloads the image at the size now asked for.
    /// </summary>
    /// <param name="provider"> Provider name (<c>tmdb</c>, <c>fixtures</c>). </param>
    /// <param name="image"> The image ref. </param>
    public static string? SourceOf(string provider, MetadataImageRef image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Origin == MetadataImageOrigin.Tmdb) return $"{Version}|{provider}|tmdb|{image.Kind}|{TmdbImages.SizeFor(image.Kind)}|{image.Path}";
        try
        {
            var file = new FileInfo(image.Path);
            if (!file.Exists) return null;
            return string.Create(CultureInfo.InvariantCulture, $"{Version}|{provider}|file|{image.Kind}|{image.Path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
