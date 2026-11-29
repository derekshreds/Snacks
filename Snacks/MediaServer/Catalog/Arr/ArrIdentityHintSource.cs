using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Catalog.Arr;

/// <summary>
///     Identity hint source 300: Sonarr/Radarr cached catalogs. Network-free — it only reads
///     <see cref="ArrIdentityCatalog"/>'s in-memory snapshot — and never throws into the resolver.
///     <list type="bullet">
///         <item>Movies consult Radarr, episodes Sonarr. A file tracked by <i>both</i> is conflicting evidence: no hint.</item>
///         <item>An exactly tracked file → <see cref="IdentityHintConfidence.High"/>. A file only inside a tracked
///         movie/series folder → <see cref="IdentityHintConfidence.Medium"/>; for a movie folder only when the file's
///         own title agrees with Radarr's (a folder can hold an untracked second film).</item>
///         <item>The hint carries the TMDB id when the Arr has one (Radarr always, Sonarr v4), plus IMDb/TVDB ids; with
///         only IMDb/TVDB ids the matcher translates them through <c>find</c>. Episode numbers (incl. multi-episode
///         files) are not part of a hint — the matcher reads them with <see cref="ArrIdentityCatalog.Find"/>.</item>
///     </list>
/// </summary>
/// <param name="catalog"> The cached Arr catalogs. </param>
public sealed class ArrIdentityHintSource(ArrIdentityCatalog catalog) : IIdentityHintSource
{
    /// <inheritdoc/>
    public int Order => 300;

    /// <inheritdoc/>
    public string Name => "arr";

    /// <inheritdoc/>
    public ValueTask<IdentityHint?> GetHintAsync(IdentityHintRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult(request?.Classification is { } classification ? GetHint(classification) : null);

    /// <summary> The synchronous core (also used by tests). Never throws. </summary>
    /// <param name="classification"> The classified file. </param>
    public IdentityHint? GetHint(VideoClassification classification)
    {
        try
        {
            if (classification.Role != VideoFileRole.Main) return null;
            var (source, other) = classification.Kind == VideoItemKind.Movie
                ? (ArrSource.Radarr, ArrSource.Sonarr)
                : (ArrSource.Sonarr, ArrSource.Radarr);

            var match = catalog.Find(classification.Path, source);
            if (match == null || !match.Title.HasAnyId) return null;
            if (catalog.Find(classification.Path, other) is { Kind: ArrMatchKind.File }) return null;
            if (match.Kind == ArrMatchKind.Folder && source == ArrSource.Radarr && !TitleAgrees(classification, match.Title)) return null;

            return new IdentityHint(
                classification.Kind, match.Title.TmdbId, match.Title.ImdbId, match.Title.TvdbId,
                match.Kind == ArrMatchKind.File ? IdentityHintConfidence.High : IdentityHintConfidence.Medium,
                Name, Evidence(match));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Media server: Arr identity hint failed for a file");
            return null;
        }
    }

    /// <summary> The file's parsed title equals Radarr's (normalized) and the years, when both known, are within one. </summary>
    private static bool TitleAgrees(VideoClassification classification, ArrTitle title)
        => TitleAgrees(classification.Title, classification.Year, title);

    /// <summary>
    ///     Whether a local title (and year) is the Arr's title: equal after normalization, and the years, when both are
    ///     known, within one. Folder-only evidence is trusted only then (the hint here, and the matcher's Arr lookup).
    /// </summary>
    /// <param name="title"> The local (parsed) title. </param>
    /// <param name="year"> The local year. </param>
    /// <param name="arr"> The Arr's movie/series. </param>
    internal static bool TitleAgrees(string? title, int? year, ArrTitle arr)
    {
        var local = TitleNormalizer.Normalize(title);
        if (local.Length == 0 || local != TitleNormalizer.Normalize(arr.Title)) return false;
        return year == null || arr.Year == null || Math.Abs(year.Value - arr.Year.Value) <= 1;
    }

    private static string Evidence(ArrIdentityMatch match)
    {
        var source = match.Title.Source == ArrSource.Radarr ? "radarr" : "sonarr";
        var what = match.Kind == ArrMatchKind.File ? "file" : "folder";
        var title = match.Title.Year is { } year ? $"{match.Title.Title} ({year})" : match.Title.Title;
        if (match.Episodes.Count == 0) return $"{source} {what}: {title}";
        var first = match.Episodes[0];
        var episodes = $"S{first.SeasonNumber:00}E{first.EpisodeNumber:00}";
        if (match.Episodes.Count > 1) episodes += $"-E{match.Episodes[^1].EpisodeNumber:00}";
        return $"{source} {what}: {title} {episodes}";
    }
}
