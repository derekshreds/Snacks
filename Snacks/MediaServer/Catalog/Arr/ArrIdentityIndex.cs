using System.Text;
using Snacks.Services;

namespace Snacks.MediaServer.Catalog.Arr;

/// <summary> Which Arr a record came from. </summary>
public enum ArrSource
{
    /// <summary> Radarr (movies). </summary>
    Radarr,

    /// <summary> Sonarr (series). </summary>
    Sonarr,
}

/// <summary> A Radarr movie or Sonarr series. </summary>
/// <param name="Source"> Radarr or Sonarr. </param>
/// <param name="ArrId"> The Arr's own id. </param>
/// <param name="Title"> Title as the Arr shows it. </param>
/// <param name="Year"> Year (movie release / series premiere). </param>
/// <param name="RootPath"> The movie/series folder as the Arr sees it (may be a container path). </param>
/// <param name="TmdbId"> TMDB id (Radarr always; Sonarr v4). </param>
/// <param name="ImdbId"> IMDb id. </param>
/// <param name="TvdbId"> TVDB id (Sonarr). </param>
public sealed record ArrTitle(ArrSource Source, int ArrId, string Title, int? Year, string RootPath, int? TmdbId, string? ImdbId, int? TvdbId)
{
    /// <summary> <see langword="true"/> when any provider id is known. </summary>
    public bool HasAnyId => TmdbId is > 0 || ImdbId != null || TvdbId is > 0;
}

/// <summary> An episode a Sonarr file holds (Sonarr/TVDB numbering, which may differ from TMDB's). </summary>
/// <param name="SeasonNumber"> Season. </param>
/// <param name="EpisodeNumber"> Episode within the season. </param>
/// <param name="AbsoluteNumber"> Absolute number (anime), when known. </param>
/// <param name="AirDate"> Air date, when known (TMDB lookup by air date when numbering differs). </param>
/// <param name="TvdbEpisodeId"> TVDB episode id, when known (TMDB <c>find</c> → <c>tv_episode_results</c>). </param>
public sealed record ArrEpisode(int SeasonNumber, int EpisodeNumber, int? AbsoluteNumber, DateOnly? AirDate, int? TvdbEpisodeId);

/// <summary> A file an Arr tracks. </summary>
/// <param name="Title"> Its movie/series. </param>
/// <param name="FilePath"> The file as the Arr sees it. </param>
/// <param name="Episodes"> Episodes it holds (Sonarr; several = multi-episode file). </param>
public sealed record ArrFile(ArrTitle Title, string FilePath, IReadOnlyList<ArrEpisode> Episodes);

/// <summary> How a lookup matched. </summary>
public enum ArrMatchKind
{
    /// <summary> The exact file is tracked by the Arr (strong). </summary>
    File,

    /// <summary> Only the movie/series folder is known to the Arr (weaker: the file is not, or not yet, tracked). </summary>
    Folder,
}

/// <summary> A lookup result. </summary>
/// <param name="Title"> The movie/series. </param>
/// <param name="Kind"> File or folder match. </param>
/// <param name="Episodes"> Episodes of the tracked file (empty for movies and folder matches). </param>
public sealed record ArrIdentityMatch(ArrTitle Title, ArrMatchKind Kind, IReadOnlyList<ArrEpisode> Episodes)
{
    /// <summary> <see langword="true"/> when the file holds several episodes. </summary>
    public bool IsMultiEpisode => Episodes.Count > 1;
}

/// <summary>
///     Immutable, indexed lookup from a Snacks file path to the Arr title/file it belongs to — no per-file linear scans
///     (a large library is matched in one pass). Snacks and the Arr usually see different mount points (<c>/mnt/media/Movies/X (2020)/X.mkv</c> vs
///     <c>/movies/X (2020)/X.mkv</c>), so lookups go by trailing path segments and are confirmed with the transcoder's
///     established mapping (<see cref="IntegrationService.MapLibraryPath"/>):
///     <list type="bullet">
///         <item><b>Files</b> are keyed by "last folder segment of their movie/series folder + path below it"
///         (<c>x (2020)/x.mkv</c>, <c>some show/season 01/s01e02.mkv</c>), lower-cased and NFC-normalized. A lookup
///         tries the path's trailing 2…N segments (N = the deepest key), longest first: a handful of hash lookups.</item>
///         <item><b>Folders</b> are keyed by the folder's last segment; a lookup tries each directory segment of the path.</item>
///         <item>Every candidate is confirmed by mapping the Snacks path onto its folder; when several remain, the one
///         sharing the most folder segments with the path wins, and a remaining tie between different titles is
///         ambiguous (no answer).</item>
///     </list>
/// </summary>
public sealed class ArrIdentityIndex
{
    private readonly Dictionary<string, List<ArrFile>> _files;
    private readonly Dictionary<string, List<ArrTitle>> _folders;
    private readonly int _maxKeyDepth;

    private ArrIdentityIndex(Dictionary<string, List<ArrFile>> files, Dictionary<string, List<ArrTitle>> folders, int maxKeyDepth, int titleCount, int fileCount)
    {
        _files       = files;
        _folders     = folders;
        _maxKeyDepth = maxKeyDepth;
        TitleCount   = titleCount;
        FileCount    = fileCount;
    }

    /// <summary> An index with nothing in it. </summary>
    public static ArrIdentityIndex Empty { get; } = new([], [], 0, 0, 0);

    /// <summary> Titles indexed. </summary>
    public int TitleCount { get; }

    /// <summary> Files indexed. </summary>
    public int FileCount { get; }

    /******************************************************************
     *  Build
     ******************************************************************/

    /// <summary> Builds the index. Files outside their title's folder and titles without a folder are skipped. </summary>
    /// <param name="titles"> Movies or series. </param>
    /// <param name="files"> Their tracked files. </param>
    public static ArrIdentityIndex Build(IEnumerable<ArrTitle> titles, IEnumerable<ArrFile> files)
    {
        var folders = new Dictionary<string, List<ArrTitle>>(StringComparer.Ordinal);
        var titleCount = 0;
        foreach (var title in titles)
        {
            var root = Segments(title.RootPath);
            if (root.Count == 0) continue;
            Add(folders, root[^1], title);
            titleCount++;
        }

        var byKey = new Dictionary<string, List<ArrFile>>(StringComparer.Ordinal);
        var maxDepth = 0;
        var fileCount = 0;
        foreach (var file in files)
        {
            var root = Segments(file.Title.RootPath);
            var path = Segments(file.FilePath);
            if (root.Count == 0 || path.Count <= root.Count || !StartsWith(path, root)) continue;
            var keySegments = path.Count - root.Count + 1;
            Add(byKey, Join(path, keySegments), file);
            maxDepth = Math.Max(maxDepth, keySegments);
            fileCount++;
        }
        return new ArrIdentityIndex(byKey, folders, maxDepth, titleCount, fileCount);
    }

    /******************************************************************
     *  Lookup
     ******************************************************************/

    /// <summary>
    ///     The Arr file (strong) or folder (weaker) that <paramref name="snacksPath"/> belongs to, or
    ///     <see langword="null"/> when unknown or ambiguous. An ambiguous exact-file answer never falls back to the
    ///     folder lookup.
    /// </summary>
    /// <param name="snacksPath"> A file path as Snacks sees it. </param>
    public ArrIdentityMatch? Find(string snacksPath)
    {
        if (string.IsNullOrWhiteSpace(snacksPath)) return null;
        var segments = Segments(snacksPath);
        if (segments.Count < 2) return null;
        // MapLibraryPath compares segments case-insensitively but not by Unicode form (macOS shares can report NFD names).
        var path = snacksPath.Normalize(NormalizationForm.FormC);

        var fileHits = new List<(ArrFile File, int Depth)>();
        for (var n = Math.Min(_maxKeyDepth, segments.Count); n >= 2 && fileHits.Count == 0; n--)
        {
            if (!_files.TryGetValue(Join(segments, n), out var candidates)) continue;
            foreach (var file in candidates)
            {
                if (!SameFile(IntegrationService.MapLibraryPath(path, file.Title.RootPath.Normalize(NormalizationForm.FormC)), file.FilePath)) continue;
                fileHits.Add((file, AnchorDepth(segments, segments.Count - n, Segments(file.Title.RootPath))));
            }
        }
        if (fileHits.Count > 0)
        {
            var best = Deepest(fileHits);
            return best.Count == 1 ? new ArrIdentityMatch(best[0].Title, ArrMatchKind.File, best[0].Episodes) : null;
        }

        var folderHits = new List<(ArrTitle Title, int Depth)>();
        for (var index = 0; index < segments.Count - 1; index++)
        {
            if (!_folders.TryGetValue(segments[index], out var titles)) continue;
            foreach (var title in titles)
            {
                if (IntegrationService.MapLibraryPath(path, title.RootPath.Normalize(NormalizationForm.FormC)) == null) continue;
                folderHits.Add((title, AnchorDepth(segments, index, Segments(title.RootPath))));
            }
        }
        if (folderHits.Count == 0) return null;
        var top = folderHits.Max(hit => hit.Depth);
        var winners = folderHits.Where(hit => hit.Depth == top).Select(hit => hit.Title).DistinctBy(Identity).ToList();
        return winners.Count == 1 ? new ArrIdentityMatch(winners[0], ArrMatchKind.Folder, []) : null;
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Files sharing the deepest anchor, deduplicated by title identity (the same file listed twice is fine). </summary>
    private static List<ArrFile> Deepest(List<(ArrFile File, int Depth)> hits)
    {
        var top = hits.Max(hit => hit.Depth);
        return hits.Where(hit => hit.Depth == top).Select(hit => hit.File).DistinctBy(file => Identity(file.Title)).ToList();
    }

    private static (ArrSource, int?, int?, string?, int) Identity(ArrTitle title)
        => (title.Source, title.TmdbId, title.TvdbId, title.ImdbId, title.HasAnyId ? 0 : title.ArrId);

    /// <summary>
    ///     How many trailing segments of <paramref name="root"/> match the Snacks path segments ending at
    ///     <paramref name="rootLastIndex"/> (≥ 1: the last root segment matched by construction).
    /// </summary>
    private static int AnchorDepth(IReadOnlyList<string> segments, int rootLastIndex, IReadOnlyList<string> root)
    {
        var depth = 1;
        while (depth < root.Count && rootLastIndex - depth >= 0 && segments[rootLastIndex - depth] == root[root.Count - 1 - depth])
            depth++;
        return depth;
    }

    private static bool SameFile(string? mapped, string arrPath)
        => mapped != null && string.Equals(Comparable(mapped), Comparable(arrPath), StringComparison.Ordinal);

    private static string Comparable(string path) => string.Join('/', Segments(path));

    /// <summary> Lower-cased, NFC-normalized segments; both separators split (Arr paths may be Windows paths). </summary>
    internal static IReadOnlyList<string> Segments(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return [];
        return path.Normalize(NormalizationForm.FormC)
                   .Replace('\\', '/')
                   .Split('/', StringSplitOptions.RemoveEmptyEntries)
                   .Where(segment => segment != ".")
                   .Select(segment => segment.ToLowerInvariant())
                   .ToArray();
    }

    private static bool StartsWith(IReadOnlyList<string> path, IReadOnlyList<string> prefix)
    {
        for (var i = 0; i < prefix.Count; i++)
            if (path[i] != prefix[i]) return false;
        return true;
    }

    private static string Join(IReadOnlyList<string> segments, int lastCount)
        => string.Join('/', segments.Skip(segments.Count - lastCount));

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }
}
