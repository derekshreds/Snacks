using System.Text;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.Services;

namespace Snacks.MediaServer.WatchImport;

/// <summary>
///     Finds the Snacks movies and episodes a source's titles are, in this order:
///     <list type="number">
///         <item><b>by file</b> — each Snacks file's path mapped onto the source's library folders with the transcoder's established
///               Docker/bind-mount mapping (<see cref="IntegrationService.MapLibraryPath"/>, the one rescans and Sonarr/Radarr matching
///               use), compared with the source's own path; an episode of a multi-episode file by its number;</item>
///         <item><b>by the title's own ids</b> — TMDB, then IMDb, then TVDB;</item>
///         <item><b>an episode by its show's ids</b> and its season and episode numbers.</item>
///     </list>
///     Built once per run from the catalog (every movie, show and episode, and every video file); then answers from memory.
/// </summary>
public sealed class WatchTitleMatcher
{
    private sealed record Leaf(int Id, CatalogItemType Type, int? SeasonId, int? ShowId, int? Season, int? Episode, double? Duration);

    private readonly Dictionary<string, int> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<int>> _fileItems = new();
    private readonly Dictionary<int, Leaf> _leaves = new();
    private readonly Dictionary<int, int> _movieTmdb = new(), _movieTvdb = new(), _episodeTmdb = new(), _episodeTvdb = new(), _showTmdb = new(), _showTvdb = new();
    private readonly Dictionary<string, int> _movieImdb = new(StringComparer.OrdinalIgnoreCase), _episodeImdb = new(StringComparer.OrdinalIgnoreCase),
                                             _showImdb = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Show, int Season, int Episode), int> _episodes = new();

    private WatchTitleMatcher() { }

    /// <summary> Builds the matcher for a source whose video library folders are <paramref name="roots"/> (as it sees them). </summary>
    /// <param name="db"> A context. </param>
    /// <param name="roots"> The source's library folders (none: no matching by file). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<WatchTitleMatcher> BuildAsync(MediaServerDbContext db, IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(roots);
        var matcher = new WatchTitleMatcher();

        var leaves = await db.CatalogItems.AsNoTracking()
                             .Where(i => i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Episode)
                             .Select(i => new { i.Id, i.Type, i.ParentId, i.GrandparentId, i.ParentIndex, i.Index, i.DurationSeconds, i.TmdbId, i.ImdbId, i.TvdbId })
                             .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var i in leaves)
        {
            var episode = i.Type == CatalogItemType.Episode;
            matcher._leaves[i.Id] = new Leaf(i.Id, i.Type, episode ? i.ParentId : null, episode ? i.GrandparentId : null, i.ParentIndex, i.Index, i.DurationSeconds);
            if (episode)
            {
                Add(matcher._episodeTmdb, i.TmdbId, i.Id);
                Add(matcher._episodeTvdb, i.TvdbId, i.Id);
                Add(matcher._episodeImdb, i.ImdbId, i.Id);
                if (i.GrandparentId is { } show && i.ParentIndex is { } season && i.Index is { } number)
                    matcher._episodes.TryAdd((show, season, number), i.Id);
            }
            else
            {
                Add(matcher._movieTmdb, i.TmdbId, i.Id);
                Add(matcher._movieTvdb, i.TvdbId, i.Id);
                Add(matcher._movieImdb, i.ImdbId, i.Id);
            }
        }

        var shows = await db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Show)
                            .Select(i => new { i.Id, i.TmdbId, i.ImdbId, i.TvdbId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var s in shows)
        {
            Add(matcher._showTmdb, s.TmdbId, s.Id);
            Add(matcher._showTvdb, s.TvdbId, s.Id);
            Add(matcher._showImdb, s.ImdbId, s.Id);
        }

        var links = await (from link in db.CatalogItemFiles.AsNoTracking()
                           join item in db.CatalogItems.AsNoTracking() on link.CatalogItemId equals item.Id
                           where item.Type == CatalogItemType.Movie || item.Type == CatalogItemType.Episode
                           select new { link.LibraryFileId, link.CatalogItemId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var link in links)
        {
            if (!matcher._fileItems.TryGetValue(link.LibraryFileId, out var items)) matcher._fileItems[link.LibraryFileId] = items = [];
            items.Add(link.CatalogItemId);
        }

        if (roots.Count > 0)
        {
            var files = await db.LibraryFiles.AsNoTracking().Where(f => f.Kind == LibraryFileKind.Video)
                                .Select(f => new { f.Id, f.Path }).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var file in files)
            {
                if (!matcher._fileItems.ContainsKey(file.Id)) continue;
                foreach (var root in roots)
                    if (IntegrationService.MapLibraryPath(file.Path, root) is { } mapped)
                        matcher._files.TryAdd(Normalize(mapped), file.Id);
            }
        }
        return matcher;
    }

    /// <summary> Movies and episodes the catalog holds. </summary>
    public int Count => _leaves.Count;

    /// <summary> The planner's view of a matched item, or <see langword="null"/>. </summary>
    /// <param name="itemId"> A movie or episode. </param>
    public PlanItem? Item(int itemId)
        => _leaves.TryGetValue(itemId, out var leaf) ? new PlanItem(leaf.Id, leaf.Type, leaf.SeasonId, leaf.ShowId, leaf.Duration) : null;

    /// <summary> What <paramref name="title"/> is in Snacks (no items: unmatched). </summary>
    /// <param name="title"> A source title. </param>
    public MatchedTitle Match(SourceTitle title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var wanted = title.Kind == SourceTitleKind.Movie ? CatalogItemType.Movie : CatalogItemType.Episode;

        // 1. By file.
        foreach (var path in title.Paths)
        {
            if (!_files.TryGetValue(Normalize(path), out var fileId) || !_fileItems.TryGetValue(fileId, out var linked)) continue;
            var items = linked.Where(id => _leaves.TryGetValue(id, out var leaf) && leaf.Type == wanted).ToList();
            if (items.Count == 0) continue;
            if (wanted == CatalogItemType.Episode && items.Count > 1 && title.Season is { } season && title.Episode is { } number)
            {
                // A multi-episode file: the episode the source names, when it is one of the file's.
                var exact = items.Where(id => _leaves[id].Season == season && _leaves[id].Episode == number).ToList();
                if (exact.Count > 0) items = exact;
            }
            return new MatchedTitle(title, items, fileId);
        }

        // 2. By the title's own ids; 3. an episode by its show's ids and numbers.
        int? found = wanted == CatalogItemType.Movie
            ? Find(_movieTmdb, title.TmdbId) ?? Find(_movieImdb, title.ImdbId) ?? Find(_movieTvdb, title.TvdbId)
            : Find(_episodeTmdb, title.TmdbId) ?? Find(_episodeImdb, title.ImdbId) ?? Find(_episodeTvdb, title.TvdbId) ?? ByShow(title);
        return new MatchedTitle(title, found is { } id ? [id] : [], null);
    }

    private int? ByShow(SourceTitle title)
    {
        if (title.Season is not { } season || title.Episode is not { } number) return null;
        var show = Find(_showTmdb, title.ShowTmdbId) ?? Find(_showImdb, title.ShowImdbId) ?? Find(_showTvdb, title.ShowTvdbId);
        return show is { } id && _episodes.TryGetValue((id, season, number), out var episode) ? episode : null;
    }

    /// <summary> A path compared case-insensitively, with either separator, composed (NFC), without a trailing separator. </summary>
    /// <param name="path"> A file path. </param>
    internal static string Normalize(string path)
        => path.Replace('\\', '/').Normalize(NormalizationForm.FormC).ToLowerInvariant().TrimEnd('/');

    private static void Add(Dictionary<int, int> index, int? key, int id)
    {
        if (key is { } value && value > 0) index.TryAdd(value, id);
    }

    private static void Add(Dictionary<string, int> index, string? key, int id)
    {
        if (!string.IsNullOrWhiteSpace(key)) index.TryAdd(key.Trim(), id);
    }

    private static int? Find(Dictionary<int, int> index, int? key) => key is { } value && index.TryGetValue(value, out var id) ? id : null;

    private static int? Find(Dictionary<string, int> index, string? key) => !string.IsNullOrWhiteSpace(key) && index.TryGetValue(key.Trim(), out var id) ? id : null;
}
