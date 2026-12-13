using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary>
///     Find-or-create of catalog items and file links. Roots are found by their
///     unique <c>IdentityKey</c>; children by index under the partial unique indexes (unnumbered
///     episodes and number-less tracks are matched in code, because SQLite treats NULL indexes as
///     distinct). A create that loses a uniqueness race re-reads the winner. Every method marks the
///     items it touched in <see cref="CatalogWriteSession.Dirty"/>; the caller commits.
/// </summary>
public sealed class CatalogWriter
{
    private readonly IdentityHintResolver _hints;
    private readonly CatalogIdentityService _identity;

    /// <summary> Creates the writer. </summary>
    /// <param name="hints"> Network-free identity hints, asked before creating a new local root. </param>
    /// <param name="identity"> Merge / re-key primitives (album and artist re-keys). </param>
    public CatalogWriter(IdentityHintResolver hints, CatalogIdentityService identity)
    {
        ArgumentNullException.ThrowIfNull(hints);
        ArgumentNullException.ThrowIfNull(identity);
        _hints    = hints;
        _identity = identity;
    }

    /******************************************************************
     *  Video (phase 1, path classification)
     ******************************************************************/

    /// <summary>
    ///     Binds an unbound video file to its leaf item(s): movie, or one episode per covered number
    ///     (multi-episode files get N links). The root is looked up by its local key first; only when
    ///     none exists are the identity hints asked, so a <c>{tmdb-N}</c> tag or a bound sibling yields a
    ///     <c>tmdb</c> key directly. Non-main files (extras, trailers, samples) are left unbound.
    /// </summary>
    /// <param name="session"> The unit of work. </param>
    /// <param name="libraryId"> The scanned library (hint scope). </param>
    /// <param name="fileId"> The file to link. </param>
    /// <param name="classification"> Its path classification. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> The linked leaf ids (empty when the file is not cataloged). </returns>
    public async Task<IReadOnlyList<int>> BindVideoAsync(CatalogWriteSession session, int libraryId, int fileId,
                                                         VideoClassification classification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(classification);
        if (classification.Role != VideoFileRole.Main) return [];

        var root = await ResolveVideoRootAsync(session, libraryId, classification, cancellationToken);
        if (classification.Kind == VideoItemKind.Movie)
        {
            await LinkAsync(session, root.Id, fileId, cancellationToken);
            return [root.Id];
        }

        var episode = classification.Episode!;
        var season  = await EnsureSeasonAsync(session, root, episode.Season, cancellationToken);
        var linked  = new List<int>();
        var single  = classification.EpisodeIdentities.Count == 1;
        foreach (var identity in classification.EpisodeIdentities)
        {
            var title = identity.Number == null
                ? episode.Title ?? classification.ContentBaseName
                : single && !string.IsNullOrWhiteSpace(episode.Title) ? episode.Title! : $"Episode {identity.Number}";
            var item = await EnsureEpisodeAsync(session, root, season, identity, title, episode.AirDate, cancellationToken);
            await LinkAsync(session, item.Id, fileId, cancellationToken);
            linked.Add(item.Id);
        }
        return linked;
    }

    /// <summary> The movie/show root a classification resolves to, creating it when needed. </summary>
    private async Task<CatalogItem> ResolveVideoRootAsync(CatalogWriteSession session, int libraryId, VideoClassification c,
                                                          CancellationToken cancellationToken)
    {
        var type = c.Kind == VideoItemKind.Movie ? CatalogItemType.Movie : CatalogItemType.Show;
        var existing = await FindRootAsync(session, c.LocalRootKey, cancellationToken);
        if (existing != null) return existing;

        // The session's context: a sibling bound earlier in this (uncommitted) batch must be visible.
        await session.FlushLinksAsync(cancellationToken);
        var hint = await _hints.ResolveAsync(new IdentityHintRequest(libraryId, c) { Db = session.Db }, cancellationToken);
        var key  = c.RootKeyFor(hint.TmdbId);
        if (key != c.LocalRootKey)
        {
            existing = await FindRootAsync(session, key, cancellationToken);
            if (existing != null) return existing;
        }

        return await EnsureRootAsync(session, new RootSpec(type, key, c.Title, c.Year, MatchState.Unmatched)
        {
            TmdbId = hint.TmdbId,
            ImdbId = hint.Best?.ImdbId ?? c.Ids.ImdbId,
            TvdbId = hint.Best?.TvdbId ?? c.Ids.TvdbId,
        }, cancellationToken);
    }

    /******************************************************************
     *  Find-or-create primitives (also for the catalog matcher)
     ******************************************************************/

    /// <summary> What to create when a root key is not found. </summary>
    /// <param name="Type"> movie, show, artist or album. </param>
    /// <param name="IdentityKey"> The root key. </param>
    /// <param name="Title"> Display title. </param>
    /// <param name="Year"> Year. </param>
    /// <param name="MatchState"> Initial match state (video: unmatched; music: local). </param>
    public sealed record RootSpec(CatalogItemType Type, string IdentityKey, string Title, int? Year, MatchState MatchState)
    {
        /// <summary> TMDB id known up front (hint). </summary>
        public int? TmdbId { get; init; }

        /// <summary> IMDb id known up front. </summary>
        public string? ImdbId { get; init; }

        /// <summary> TVDB id known up front. </summary>
        public int? TvdbId { get; init; }

        /// <summary> MusicBrainz id (artist / release). </summary>
        public string? MusicBrainzId { get; init; }

        /// <summary> Parent (albums: the album artist). </summary>
        public int? ParentId { get; init; }
    }

    /// <summary>
    ///     Finds a root by identity key (session cache — hits and misses — then database). A caller that changes
    ///     identity keys or the hierarchy with raw SQL inside the session calls
    ///     <see cref="CatalogWriteSession.InvalidateCaches"/> (the identity primitives do).
    /// </summary>
    public async Task<CatalogItem?> FindRootAsync(CatalogWriteSession session, string identityKey, CancellationToken cancellationToken)
    {
        if (session.Roots.TryGetValue(identityKey, out var cached)) return cached;
        if (session.MissingRoots.Contains(identityKey)) return null;
        var found = await session.Db.CatalogItems.FirstOrDefaultAsync(i => i.IdentityKey == identityKey, cancellationToken);
        if (found != null) session.Roots[identityKey] = found;
        else session.MissingRoots.Add(identityKey);
        return found;
    }

    /// <summary>
    ///     Loads the roots of <paramref name="identityKeys"/> into the session in one query per 500 keys (absent
    ///     keys are remembered as absent), plus the seasons and numbered episodes of the shows among them — so
    ///     binding a batch of new files costs no per-file root or child lookup.
    /// </summary>
    /// <param name="session"> The unit of work. </param>
    /// <param name="identityKeys"> Root keys the batch may resolve to. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task PreloadRootsAsync(CatalogWriteSession session, IEnumerable<string> identityKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(identityKeys);
        var wanted = identityKeys.Where(k => !session.Roots.ContainsKey(k) && !session.MissingRoots.Contains(k))
                                 .Distinct(StringComparer.Ordinal).ToList();
        var shows = new List<int>();
        foreach (var chunk in wanted.Chunk(500))
        {
            var found = await session.Db.CatalogItems.Where(i => i.IdentityKey != null && chunk.Contains(i.IdentityKey)).ToListAsync(cancellationToken);
            foreach (var item in found)
            {
                session.Roots[item.IdentityKey!] = item;
                if (item.Type == CatalogItemType.Show) shows.Add(item.Id);
            }
            foreach (var key in chunk.Where(k => !session.Roots.ContainsKey(k))) session.MissingRoots.Add(key);
        }

        foreach (var chunk in shows.Where(id => !session.ChildrenCached.Contains(id)).Chunk(200))
        {
            // Untracked: they are only read (ids), and thousands of tracked episodes would slow every save of the batch.
            foreach (var season in await session.Db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Season && i.ParentId != null && chunk.Contains(i.ParentId.Value) && i.Index != null)
                                                 .ToListAsync(cancellationToken))
                session.Seasons[(season.ParentId!.Value, season.Index!.Value)] = season;
            foreach (var episode in await session.Db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId != null && chunk.Contains(i.GrandparentId.Value)
                                                                             && i.ParentIndex != null && i.Index != null)
                                                  .ToListAsync(cancellationToken))
                session.Episodes[(episode.GrandparentId!.Value, episode.ParentIndex!.Value, episode.Index!.Value)] = episode;
            session.ChildrenCached.UnionWith(chunk);
        }
    }

    /// <summary> Finds or creates a root (movie, show, artist, album). </summary>
    public async Task<CatalogItem> EnsureRootAsync(CatalogWriteSession session, RootSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var existing = await FindRootAsync(session, spec.IdentityKey, cancellationToken);
        if (existing != null) return existing;

        var item = NewItem(session, spec.Type, spec.Title, spec.MatchState);
        item.IdentityKey   = spec.IdentityKey;
        item.Year          = spec.Year;
        item.TmdbId        = spec.TmdbId;
        item.ImdbId        = spec.ImdbId;
        item.TvdbId        = spec.TvdbId;
        item.MusicBrainzId = spec.MusicBrainzId;
        item.ParentId      = spec.ParentId;
        var created = await InsertOrReloadAsync(session, item,
            () => session.Db.CatalogItems.FirstOrDefaultAsync(i => i.IdentityKey == spec.IdentityKey, cancellationToken), cancellationToken);
        session.Roots[spec.IdentityKey] = created;
        session.MissingRoots.Remove(spec.IdentityKey);
        // A root this unit created has no seasons or episodes but the ones it adds (and caches) itself.
        if (ReferenceEquals(created, item)) session.ChildrenCached.Add(created.Id);
        return created;
    }

    /// <summary> Finds or creates season <paramref name="index"/> of <paramref name="show"/>. </summary>
    public async Task<CatalogItem> EnsureSeasonAsync(CatalogWriteSession session, CatalogItem show, int index, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(show);
        var showId = show.Id;
        if (session.Seasons.TryGetValue((showId, index), out var cached)) return cached;
        Task<CatalogItem?> Find() => session.Db.CatalogItems.FirstOrDefaultAsync(
            i => i.Type == CatalogItemType.Season && i.ParentId == showId && i.Index == index, cancellationToken);
        var existing = session.ChildrenCached.Contains(showId) ? null : await Find();
        if (existing == null)
        {
            var season = NewItem(session, CatalogItemType.Season, index == 0 ? "Specials" : $"Season {index}", show.MatchState == MatchState.Local ? MatchState.Local : MatchState.Unmatched);
            season.ParentId = showId;
            season.Index    = index;
            InheritRating(season, show);
            existing = await InsertOrReloadAsync(session, season, Find, cancellationToken);
        }
        session.Seasons[(showId, index)] = existing;
        return existing;
    }

    /// <summary> Finds or creates an episode of <paramref name="show"/> in <paramref name="season"/>. </summary>
    public async Task<CatalogItem> EnsureEpisodeAsync(CatalogWriteSession session, CatalogItem show, CatalogItem season, EpisodeIdentity identity,
                                                      string title, DateOnly? airDate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(season);
        ArgumentNullException.ThrowIfNull(identity);
        var showId = show.Id;
        var seasonIndex = identity.Season;
        var number = identity.Number;
        var normalized = identity.NormalizedTitle ?? TitleNormalizer.Normalize(title);

        async Task<CatalogItem?> Find()
        {
            if (number != null)
                return await session.Db.CatalogItems.FirstOrDefaultAsync(
                    i => i.Type == CatalogItemType.Episode && i.GrandparentId == showId && i.ParentIndex == seasonIndex && i.Index == number, cancellationToken);
            // Unnumbered: matched in code (NULL Index never collides in the unique index).
            var candidates = await session.Db.CatalogItems.Where(
                i => i.Type == CatalogItemType.Episode && i.GrandparentId == showId && i.ParentIndex == seasonIndex && i.Index == null).ToListAsync(cancellationToken);
            return candidates.FirstOrDefault(i => i.NormalizedTitle == normalized);
        }

        if (number != null && session.Episodes.TryGetValue((showId, seasonIndex, number.Value), out var cached)) return cached;
        // Unnumbered episodes are not cached (matched by title), so they are always looked up.
        var existing = number != null && session.ChildrenCached.Contains(showId) ? null : await Find();
        if (existing == null)
        {
            var episode = NewItem(session, CatalogItemType.Episode, title, show.MatchState == MatchState.Local ? MatchState.Local : MatchState.Unmatched);
            episode.ParentId        = season.Id;
            episode.GrandparentId   = showId;
            episode.ParentIndex     = seasonIndex;
            episode.Index           = number;
            episode.NormalizedTitle = number == null ? normalized : episode.NormalizedTitle;
            episode.ReleaseDate     = airDate;
            InheritRating(episode, show);
            existing = await InsertOrReloadAsync(session, episode, Find, cancellationToken);
        }
        if (number != null) session.Episodes[(showId, seasonIndex, number.Value)] = existing;
        return existing;
    }

    /// <summary>
    ///     Finds or creates an artist: by its preferred key (<c>artist:mb:</c> when tagged), then by its
    ///     name key — re-keying a name-keyed row to the MusicBrainz key (merge on collision) when it has no
    ///     other MusicBrainz id. A name-only ref falls back to the only MusicBrainz-keyed artist of that name
    ///     (see the overload).
    /// </summary>
    public Task<CatalogItem> EnsureArtistAsync(CatalogWriteSession session, MusicArtistRef artist, CancellationToken cancellationToken)
        => EnsureArtistAsync(session, artist, null, cancellationToken);

    /// <summary>
    ///     <see cref="EnsureArtistAsync(CatalogWriteSession, MusicArtistRef, CancellationToken)"/> with the reverse
    ///     fallback for a name-only ref (no MusicBrainz id: an untagged file, or a re-encode whose container
    ///     dropped the <c>MUSICBRAINZ_*</c> tags — the transcoder's default m4a output does). When no
    ///     <c>artist:name:</c> row exists, the artist <paramref name="currentArtistId"/> (the one the album's files
    ///     are bound under now) is reused if its normalized name matches, else the only MusicBrainz-keyed artist
    ///     with that normalized name — so a re-encode never duplicates an artist or moves its albums.
    /// </summary>
    /// <param name="session"> The unit of work. </param>
    /// <param name="artist"> The artist as tagged. </param>
    /// <param name="currentArtistId"> The artist the files' album sits under now, if known. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task<CatalogItem> EnsureArtistAsync(CatalogWriteSession session, MusicArtistRef artist, int? currentArtistId,
                                                     CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(artist);
        var found = await FindRootAsync(session, artist.Key, cancellationToken);
        if (found != null)
        {
            // A joined credit may already have been filed under its first performer's MusicBrainz
            // id. Correct only that exact credit, keeping the artist's id, artwork and manual edits.
            if (artist.JoinedCredit != null && found.Title == artist.JoinedCredit && found.MusicBrainzId == artist.MusicBrainzId
                && !found.MatchLocked && found.MatchState != MatchState.Manual)
            {
                (found.Title, found.SortTitle) = CleanTitle(artist.Name);
                found.NormalizedTitle = TitleNormalizer.Normalize(found.Title);
                found.UpdatedAt = session.Now;
                if (found.PosterKey == null) found.NextMatchAttemptAt = session.Now;
                session.ChangedItems.Add(found.Id);
                await session.Db.SaveChangesAsync(cancellationToken);
            }
            return found;
        }

        if (artist.Key != artist.NameKey)
        {
            var byName = await FindRootAsync(session, artist.NameKey, cancellationToken);
            if (byName != null && byName.MusicBrainzId == null && !byName.MatchLocked)
            {
                await session.Db.CatalogItems.Where(i => i.Id == byName.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.MusicBrainzId, artist.MusicBrainzId), cancellationToken);
                var survivor = Require(await _identity.ReKeyCoreAsync(session, byName.Id, artist.Key, allowLocked: false, cancellationToken),
                                       byName.Id, artist.Key);
                return await session.Db.CatalogItems.FirstAsync(i => i.Id == survivor, cancellationToken);
            }
        }
        else if (!artist.IsVariousArtists)
        {
            var byNormalizedName = await FindArtistByNameAsync(session, artist.Name, currentArtistId, cancellationToken);
            if (byNormalizedName != null) return byNormalizedName;
        }

        return await EnsureRootAsync(session, new RootSpec(CatalogItemType.Artist, artist.Key, artist.Name, null, MatchState.Local)
        {
            MusicBrainzId = artist.MusicBrainzId,
        }, cancellationToken);
    }

    /// <summary>
    ///     The artist a name-only ref means when no <c>artist:name:</c> row exists: <paramref name="currentArtistId"/>
    ///     when its normalized name matches (disambiguates two MusicBrainz artists of one name), else the only
    ///     MusicBrainz-tagged artist of that normalized name. Artist rows keep <c>NormalizedTitle</c> =
    ///     the normalized tag name, which is exactly what <see cref="IdentityKeys.ArtistName"/> hashes.
    /// </summary>
    private static async Task<CatalogItem?> FindArtistByNameAsync(CatalogWriteSession session, string name, int? currentArtistId,
                                                                  CancellationToken cancellationToken)
    {
        var normalized = TitleNormalizer.Normalize(name.Trim());
        if (normalized.Length == 0) return null;
        if (currentArtistId is { } currentId)
        {
            var current = await session.Db.CatalogItems.FirstOrDefaultAsync(i => i.Id == currentId && i.Type == CatalogItemType.Artist, cancellationToken);
            if (current != null && current.NormalizedTitle == normalized) return current;
        }
        var tagged = await session.Db.CatalogItems
            .Where(i => i.Type == CatalogItemType.Artist && i.NormalizedTitle == normalized && i.MusicBrainzId != null)
            .OrderBy(i => i.Id).Take(2).ToListAsync(cancellationToken);
        return tagged.Count == 1 ? tagged[0] : null;
    }

    /// <summary>
    ///     Creates (unless present) the <c>CatalogItemFile</c> link. A link to a file this unit inserted
    ///     (<see cref="CatalogWriteSession.NewFileIds"/>) needs no existence query and is saved with the unit's next
    ///     write; every other link is looked up and saved at once.
    /// </summary>
    public async Task LinkAsync(CatalogWriteSession session, int itemId, int fileId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.NewFileIds.Contains(fileId))
        {
            if (session.NewFileLinks.Add((itemId, fileId)))
            {
                session.Db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = itemId, LibraryFileId = fileId });
                session.HasUnsavedLinks = true;
            }
            session.Dirty.Add(itemId);
            return;
        }

        var exists = await session.Db.CatalogItemFiles.AnyAsync(l => l.CatalogItemId == itemId && l.LibraryFileId == fileId, cancellationToken)
                     || session.Db.ChangeTracker.Entries<CatalogItemFile>().Any(e => e.State == EntityState.Added
                                                                                    && e.Entity.CatalogItemId == itemId && e.Entity.LibraryFileId == fileId);
        if (!exists)
        {
            session.Db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = itemId, LibraryFileId = fileId });
            await session.Db.SaveChangesAsync(cancellationToken);
        }
        session.Dirty.Add(itemId);
    }

    /// <summary>
    ///     Removes the link between <paramref name="itemId"/> and <paramref name="fileId"/>. User state stays on
    ///     the item; a <c>LastFileId</c> that pointed at this file for this item is cleared (the file is no
    ///     longer a version of it).
    /// </summary>
    public static Task UnlinkAsync(CatalogWriteSession session, int itemId, int fileId, CancellationToken cancellationToken)
        => UnlinkAsync(session, itemId, fileId, clearLastFile: true, cancellationToken);

    private static async Task UnlinkAsync(CatalogWriteSession session, int itemId, int fileId, bool clearLastFile, CancellationToken cancellationToken)
    {
        await session.Db.SaveChangesAsync(cancellationToken);
        session.HasUnsavedLinks = false;
        session.NewFileLinks.Remove((itemId, fileId));
        await session.Db.CatalogItemFiles.Where(l => l.CatalogItemId == itemId && l.LibraryFileId == fileId).ExecuteDeleteAsync(cancellationToken);
        if (clearLastFile)
            await session.Db.UserItemStates.Where(s => s.CatalogItemId == itemId && s.LastFileId == fileId)
                         .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastFileId, (int?)null), cancellationToken);
        session.Dirty.Add(itemId);
    }

    /******************************************************************
     *  Music (phase 2, per disc-root folder)
     ******************************************************************/

    /// <summary>
    ///     Writes one classified disc-root folder: album artist → album → tracks, <c>TrackArtist</c> links and
    ///     album genres.
    ///     <para>Album lookup: <c>IdentityKey</c>, then <c>LocalIdentityKey</c> (re-keyed to the MusicBrainz
    ///     key), then the album the folder's files are already bound to (re-keyed when its key changed, e.g. a
    ///     compilation flag appeared) — so ids and user state survive tag edits.</para>
    ///     <para>Versions of one track are grouped by position — (disc, number, normalized title), the shape of
    ///     the track unique index — with the recording MBID only as a tiebreak, so a tagged FLAC and its
    ///     tag-stripped <c>[snacks]</c> re-encode are one track and its performer links are written once.</para>
    ///     <para>Re-tags are planned over the whole folder before any link moves. A group's track is
    ///     found by position, or by recording MBID at the same position. When none exists and the group's files
    ///     are all bound to one unlocked track that would otherwise be left with no file, that track is
    ///     re-identified <b>in place</b> (same id, state and history). Files then follow their tags (a file bound
    ///     to a <c>MatchLocked</c> item stays), and a track that lost its last file is merged into the track that
    ///     took most of its files — so no play count, completion, My List entry or history is ever stranded on an
    ///     invisible track. A <c>LastFileId</c> is cleared only where it no longer points at a version of its
    ///     item.</para>
    /// </summary>
    /// <param name="session"> The unit of work. </param>
    /// <param name="classification"> The disc-root classification. </param>
    /// <param name="fileIdsByPath"> File ids of the classified tracks, keyed by the exact path passed to the classifier. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> Each classified album with the album and album-artist items it was bound to (for cover art). </returns>
    public async Task<IReadOnlyList<BoundMusicAlbum>> BindMusicFolderAsync(CatalogWriteSession session, MusicFolderClassification classification,
                                                                         IReadOnlyDictionary<string, int> fileIdsByPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(classification);
        ArgumentNullException.ThrowIfNull(fileIdsByPath);
        var db = session.Db;

        // 1. Album artist → album (these may re-key and merge), and the version groups of every album.
        var groups = new List<TrackGroup>();
        var bound = new List<BoundMusicAlbum>(classification.Albums.Count);
        foreach (var album in classification.Albums)
        {
            var fileIds = album.Tracks.Select(t => fileIdsByPath.GetValueOrDefault(t.Path)).Where(id => id != 0).ToList();
            var currentArtist = await CurrentArtistOfAsync(db, fileIds, cancellationToken);
            var artist = await EnsureArtistAsync(session, album.AlbumArtist, currentArtist, cancellationToken);
            var albumItem = await ResolveAlbumAsync(session, album, artist, fileIds, cancellationToken);

            if (albumItem.ParentId != artist.Id)
            {
                await db.SaveChangesAsync(cancellationToken);
                var oldParent = albumItem.ParentId;
                await db.CatalogItems.Where(i => i.Id == albumItem.Id)
                        .ExecuteUpdateAsync(u => u.SetProperty(i => i.ParentId, artist.Id), cancellationToken);
                await db.CatalogItems.Where(i => i.ParentId == albumItem.Id)
                        .ExecuteUpdateAsync(u => u.SetProperty(i => i.GrandparentId, artist.Id), cancellationToken);
                await db.Entry(albumItem).ReloadAsync(cancellationToken);
                if (oldParent != null) session.Dirty.Add(oldParent.Value);
                session.Dirty.Add(albumItem.Id);
            }
            await UpdateAlbumFactsAsync(session, albumItem, album, cancellationToken);
            bound.Add(new BoundMusicAlbum(albumItem.Id, artist.Id, album));

            foreach (var versions in album.Tracks.GroupBy(t => (t.Identity.Disc, t.Identity.Number, t.Identity.NormalizedTitle)))
                groups.Add(TrackGroup.Create(albumItem.Id, artist.Id, artist.IdentityKey ?? album.AlbumArtist.Key, album.Year, versions.ToList(), fileIdsByPath));
        }
        await db.SaveChangesAsync(cancellationToken);

        // 2. Snapshot: where every classified file is bound now, and the files of every track involved.
        var fileLinks = await LoadFileLinksAsync(db, groups.SelectMany(g => g.FileIds).Distinct().ToList(), cancellationToken);
        var albumIds = groups.Select(g => g.AlbumId).Distinct().ToList();
        var albumTracks = await db.CatalogItems.AsNoTracking()
            .Where(i => i.Type == CatalogItemType.Track && i.ParentId != null && albumIds.Contains(i.ParentId.Value))
            .ToListAsync(cancellationToken);
        var filesOfTrack = await LoadFilesOfItemsAsync(db, albumTracks.Select(t => t.Id)
            .Concat(fileLinks.Values.SelectMany(items => items).Where(i => i.Type == CatalogItemType.Track).Select(i => i.Id))
            .Distinct().ToList(), cancellationToken);

        // 3. The target track of every group: existing, re-identified in place, or new.
        foreach (var group in groups) group.Target = FindTrack(albumTracks, group.AlbumId, group.Identity);
        var targeted = groups.Where(g => g.Target != null).Select(g => g.Target!.Id).ToHashSet();
        foreach (var group in groups.Where(g => g.Target == null))
        {
            var target = FindTrack(albumTracks, group.AlbumId, group.Identity);   // created for an earlier group
            if (target == null)
            {
                target = await ReidentifyInPlaceAsync(session, group, fileLinks, filesOfTrack, targeted, cancellationToken)
                         ?? await CreateTrackAsync(session, group, cancellationToken);
                group.IsFresh = true;
            }
            group.Target = target;
            targeted.Add(target.Id);
            albumTracks.RemoveAll(t => t.Id == target.Id);
            albumTracks.Add(target);
        }
        var uses = groups.GroupBy(g => g.Target!.Id).ToDictionary(g => g.Key, g => g.Count());
        foreach (var group in groups.Where(g => !g.IsFresh))
            await RefreshTrackAsync(session, group, filesOfTrack, identityFacts: uses[group.Target!.Id] == 1, cancellationToken);

        // 4. Files follow their tags (a file bound to a MatchLocked item stays where it is).
        var moved = new Dictionary<int, Dictionary<int, int>>();   // old item → (track that took files → count)
        foreach (var group in groups)
        {
            var targetId = group.Target!.Id;
            foreach (var fileId in group.FileIds)
            {
                var current = fileLinks.GetValueOrDefault(fileId) ?? [];
                if (current.Any(i => i.Id == targetId) || current.Any(i => i.MatchLocked)) continue;
                foreach (var old in current)
                {
                    await UnlinkAsync(session, old.Id, fileId, clearLastFile: false, cancellationToken);
                    if (!moved.TryGetValue(old.Id, out var gains)) moved[old.Id] = gains = new Dictionary<int, int>();
                    gains[targetId] = gains.GetValueOrDefault(targetId) + 1;
                }
                await LinkAsync(session, targetId, fileId, cancellationToken);
            }
        }

        // 5. A track left with no file holds nobody's state hostage: merge it into the track that took its files.
        var oldItems = fileLinks.Values.SelectMany(items => items).DistinctBy(i => i.Id).ToDictionary(i => i.Id);
        var touched = new HashSet<int>(moved.Keys);
        foreach (var (oldId, gains) in moved.OrderBy(m => m.Key))
        {
            var old = oldItems[oldId];
            if (old.Type != CatalogItemType.Track || old.MatchLocked || targeted.Contains(oldId)) continue;
            if (await db.CatalogItemFiles.AnyAsync(l => l.CatalogItemId == oldId, cancellationToken)) continue;
            var into = gains.OrderByDescending(g => g.Value).ThenBy(g => g.Key).First().Key;
            var merged = await _identity.MergeCoreAsync(session, oldId, into, cancellationToken);
            if (!merged.Succeeded)
                throw new InvalidOperationException($"Merging emptied track {oldId} into track {into} failed: {merged.Error}.");
            touched.Remove(oldId);
            touched.Add(into);
        }

        // 6. Performer links follow the tags exactly (after the merges, which carried the merged tracks' links over),
        //    once per track: the first group of a track (two title groups can share one through its recording MBID).
        foreach (var group in groups.Where(g => !g.Target!.MatchLocked).GroupBy(g => g.Target!.Id).Select(g => g.First()))
            await SyncPerformersAsync(session, group, cancellationToken);

        // 7. A LastFileId that no longer points at a version of its item is cleared (a moved file left it).
        if (touched.Count > 0)
        {
            var ids = touched.ToList();
            await db.UserItemStates
                .Where(s => ids.Contains(s.CatalogItemId) && s.LastFileId != null
                            && !db.CatalogItemFiles.Any(l => l.CatalogItemId == s.CatalogItemId && l.LibraryFileId == s.LastFileId))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastFileId, (int?)null), cancellationToken);
        }
        return bound;
    }

    /// <summary> One track of an album with all its versions (files sharing disc, number and normalized title). </summary>
    private sealed class TrackGroup
    {
        public required int AlbumId { get; init; }

        public required int ArtistId { get; init; }

        public required string ArtistKey { get; init; }

        public required int? Year { get; init; }

        /// <summary> Position + the single recording MBID the versions agree on (else null). </summary>
        public required TrackIdentity Identity { get; init; }

        /// <summary> The version whose tags describe the track (non-<c>[snacks]</c> first, then by path). </summary>
        public required MusicTrackClassification First { get; init; }

        public required IReadOnlyList<int> FileIds { get; init; }

        public required HashSet<int> FileSet { get; init; }

        public CatalogItem? Target { get; set; }

        /// <summary> The target was created or re-identified for this group (its facts are current). </summary>
        public bool IsFresh { get; set; }

        public static TrackGroup Create(int albumId, int artistId, string artistKey, int? year, List<MusicTrackClassification> versions,
                                        IReadOnlyDictionary<string, int> fileIdsByPath)
        {
            var ordered = versions.OrderBy(t => t.IsSnacksOutput).ThenBy(t => t.Path, StringComparer.Ordinal).ToList();
            var first = ordered[0];
            var mbids = ordered.Select(t => t.MusicBrainzRecordingId).Where(id => id != null).Distinct(StringComparer.Ordinal).ToList();
            var fileIds = ordered.Select(t => fileIdsByPath.GetValueOrDefault(t.Path)).Where(id => id != 0).Distinct().ToList();
            return new TrackGroup
            {
                AlbumId   = albumId,
                ArtistId  = artistId,
                ArtistKey = artistKey,
                Year      = year,
                Identity  = new TrackIdentity(first.Identity.Disc, first.Identity.Number, first.Identity.NormalizedTitle, mbids.Count == 1 ? mbids[0] : null),
                First     = first,
                FileIds   = fileIds,
                FileSet   = fileIds.ToHashSet(),
            };
        }
    }

    /// <summary> An item a file is linked to (snapshot). </summary>
    private sealed record LinkedItem(int Id, CatalogItemType Type, int? ParentId, bool MatchLocked);

    private static async Task<Dictionary<int, List<LinkedItem>>> LoadFileLinksAsync(MediaServerDbContext db, IReadOnlyList<int> fileIds,
                                                                                    CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, List<LinkedItem>>();
        foreach (var chunk in fileIds.Chunk(500))
        {
            var rows = await (from link in db.CatalogItemFiles
                              join item in db.CatalogItems on link.CatalogItemId equals item.Id
                              where chunk.Contains(link.LibraryFileId)
                              select new { link.LibraryFileId, item.Id, item.Type, item.ParentId, item.MatchLocked })
                             .AsNoTracking().ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (!result.TryGetValue(row.LibraryFileId, out var list)) result[row.LibraryFileId] = list = new List<LinkedItem>();
                list.Add(new LinkedItem(row.Id, row.Type, row.ParentId, row.MatchLocked));
            }
        }
        return result;
    }

    private static async Task<Dictionary<int, HashSet<int>>> LoadFilesOfItemsAsync(MediaServerDbContext db, IReadOnlyList<int> itemIds,
                                                                                   CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, HashSet<int>>();
        foreach (var chunk in itemIds.Chunk(500))
            foreach (var link in await db.CatalogItemFiles.AsNoTracking().Where(l => chunk.Contains(l.CatalogItemId)).ToListAsync(cancellationToken))
            {
                if (!result.TryGetValue(link.CatalogItemId, out var set)) result[link.CatalogItemId] = set = new HashSet<int>();
                set.Add(link.LibraryFileId);
            }
        return result;
    }

    /// <summary> The artist the album these files' tracks sit in belongs to, when they sit in exactly one album. </summary>
    private static async Task<int?> CurrentArtistOfAsync(MediaServerDbContext db, IReadOnlyList<int> fileIds, CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0) return null;
        var parents = await (from link in db.CatalogItemFiles
                             join track in db.CatalogItems on link.CatalogItemId equals track.Id
                             join album in db.CatalogItems on track.ParentId equals (int?)album.Id
                             where fileIds.Contains(link.LibraryFileId) && track.Type == CatalogItemType.Track && album.Type == CatalogItemType.Album
                             select album.ParentId).Distinct().ToListAsync(cancellationToken);
        return parents.Count == 1 ? parents[0] : null;
    }

    /// <summary>
    ///     The track for <paramref name="identity"/> under <paramref name="albumId"/>: the one at the same
    ///     (disc, number) with the same normalized title — whatever its MBID, matching the track unique index —
    ///     else the one at the same (disc, number) with the same recording MBID (a re-titled track).
    /// </summary>
    private static CatalogItem? FindTrack(IEnumerable<CatalogItem> tracks, int albumId, TrackIdentity identity)
    {
        var atPosition = tracks.Where(t => t.ParentId == albumId && t.ParentIndex == identity.Disc && t.Index == identity.Number)
                               .OrderBy(t => t.Id).ToList();
        return atPosition.FirstOrDefault(t => t.NormalizedTitle == identity.NormalizedTitle)
               ?? (identity.MusicBrainzRecordingId == null
                   ? null
                   : atPosition.FirstOrDefault(t => t.MusicBrainzId == identity.MusicBrainzRecordingId));
    }

    /// <summary>
    ///     Keeps an existing target's facts current: the album artist (<c>GrandparentId</c>) always; when it is
    ///     unlocked, used by this group only and has no file outside it, its title, normalized title (an
    ///     MBID-at-position match), recording MBID (a MusicBrainz re-tag at the same position — never a second
    ///     track, which the unique index would refuse) and display performer follow the tags.
    /// </summary>
    private static async Task RefreshTrackAsync(CatalogWriteSession session, TrackGroup group, Dictionary<int, HashSet<int>> filesOfTrack,
                                                bool identityFacts, CancellationToken cancellationToken)
    {
        var track = group.Target!;
        var title = track.Title;
        var sortTitle = track.SortTitle;
        var normalized = track.NormalizedTitle;
        var mbid = track.MusicBrainzId;
        var artistName = track.ArtistName;
        if (!track.MatchLocked)
        {
            if (track.MatchState == MatchState.Local) artistName = group.First.ArtistName;
            var onlyThisGroup = (filesOfTrack.GetValueOrDefault(track.Id) ?? []).IsSubsetOf(group.FileSet);
            if (identityFacts && onlyThisGroup)
            {
                if (track.MatchState == MatchState.Local) (title, sortTitle) = CleanTitle(group.First.Title);
                normalized = group.Identity.NormalizedTitle;
                mbid = group.Identity.MusicBrainzRecordingId ?? mbid;
            }
        }
        if (title == track.Title && sortTitle == track.SortTitle && normalized == track.NormalizedTitle && mbid == track.MusicBrainzId
            && artistName == track.ArtistName && track.GrandparentId == group.ArtistId)
            return;

        var artistId = group.ArtistId;
        await session.Db.CatalogItems.Where(i => i.Id == track.Id).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.Title, title)
            .SetProperty(i => i.SortTitle, sortTitle)
            .SetProperty(i => i.NormalizedTitle, normalized)
            .SetProperty(i => i.MusicBrainzId, mbid)
            .SetProperty(i => i.ArtistName, artistName)
            .SetProperty(i => i.GrandparentId, artistId)
            .SetProperty(i => i.UpdatedAt, session.Now), cancellationToken);
        session.Dirty.Add(track.Id);
        session.ChangedItems.Add(track.Id);
    }

    /// <summary>
    ///     Re-identifies, in place, the one unlocked track all of this group's bound files sit on — when nothing
    ///     else keeps it (no other group targets it, it has no file outside this group). Its position, titles and
    ///     MBID follow the tags and it moves under this group's album; id, user state and history stay.
    ///     Returns <see langword="null"/> when that does not apply.
    /// </summary>
    private static async Task<CatalogItem?> ReidentifyInPlaceAsync(CatalogWriteSession session, TrackGroup group,
                                                                   Dictionary<int, List<LinkedItem>> fileLinks,
                                                                   Dictionary<int, HashSet<int>> filesOfTrack, HashSet<int> targeted,
                                                                   CancellationToken cancellationToken)
    {
        var linked = group.FileIds.SelectMany(f => fileLinks.GetValueOrDefault(f) ?? []).DistinctBy(i => i.Id).ToList();
        if (linked.Count != 1) return null;
        var old = linked[0];
        if (old.Type != CatalogItemType.Track || old.MatchLocked || targeted.Contains(old.Id)) return null;
        if (!(filesOfTrack.GetValueOrDefault(old.Id) ?? []).IsSubsetOf(group.FileSet)) return null;

        var db = session.Db;
        var existing = await db.CatalogItems.AsNoTracking().FirstAsync(i => i.Id == old.Id, cancellationToken);
        var (title, sortTitle) = existing.MatchState == MatchState.Local ? CleanTitle(group.First.Title) : (existing.Title, existing.SortTitle);
        var artistName = existing.MatchState == MatchState.Local ? group.First.ArtistName : existing.ArtistName;
        var mbid = group.Identity.MusicBrainzRecordingId ?? existing.MusicBrainzId;
        int albumId = group.AlbumId, artistId = group.ArtistId, disc = group.Identity.Disc;
        int? number = group.Identity.Number;
        var normalized = group.Identity.NormalizedTitle;
        await db.CatalogItems.Where(i => i.Id == old.Id).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.ParentId, albumId)
            .SetProperty(i => i.GrandparentId, artistId)
            .SetProperty(i => i.ParentIndex, disc)
            .SetProperty(i => i.Index, number)
            .SetProperty(i => i.Title, title)
            .SetProperty(i => i.SortTitle, sortTitle)
            .SetProperty(i => i.NormalizedTitle, normalized)
            .SetProperty(i => i.MusicBrainzId, mbid)
            .SetProperty(i => i.ArtistName, artistName)
            .SetProperty(i => i.UpdatedAt, session.Now), cancellationToken);
        session.Dirty.Add(old.Id);
        session.Dirty.Add(albumId);
        if (existing.ParentId != null) session.Dirty.Add(existing.ParentId.Value);
        session.ChangedItems.Add(old.Id);
        return await db.CatalogItems.AsNoTracking().FirstAsync(i => i.Id == old.Id, cancellationToken);
    }

    private static async Task<CatalogItem> CreateTrackAsync(CatalogWriteSession session, TrackGroup group, CancellationToken cancellationToken)
    {
        var albumId = group.AlbumId;
        var identity = group.Identity;
        int disc = identity.Disc;
        int? number = identity.Number;
        async Task<CatalogItem?> Find()
        {
            var atPosition = await session.Db.CatalogItems.AsNoTracking()
                .Where(i => i.Type == CatalogItemType.Track && i.ParentId == albumId && i.ParentIndex == disc && i.Index == number)
                .ToListAsync(cancellationToken);
            return FindTrack(atPosition, albumId, identity);
        }

        var track = NewItem(session, CatalogItemType.Track, group.First.Title, MatchState.Local);
        track.ParentId        = albumId;
        track.GrandparentId   = group.ArtistId;
        track.ParentIndex     = disc;
        track.Index           = number;
        track.NormalizedTitle = identity.NormalizedTitle;
        track.ArtistName      = group.First.ArtistName;
        track.MusicBrainzId   = identity.MusicBrainzRecordingId;
        track.Year            = group.Year;
        return await InsertOrReloadAsync(session, track, Find, cancellationToken);
    }

    /// <summary> Performer links of the group's track follow its tags exactly (a re-tag drops the old performer). </summary>
    private async Task SyncPerformersAsync(CatalogWriteSession session, TrackGroup group, CancellationToken cancellationToken)
    {
        var db = session.Db;
        var trackId = group.Target!.Id;
        var performerIds = new HashSet<int>();
        foreach (var performer in group.First.Artists)
        {
            var performerId = performer.Key == group.ArtistKey
                ? group.ArtistId
                : (await EnsureArtistAsync(session, performer, cancellationToken)).Id;
            performerIds.Add(performerId);
            if (!await db.TrackArtists.AnyAsync(t => t.TrackId == trackId && t.ArtistId == performerId, cancellationToken))
            {
                db.TrackArtists.Add(new TrackArtist { TrackId = trackId, ArtistId = performerId });
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        await db.TrackArtists.Where(t => t.TrackId == trackId && !performerIds.Contains(t.ArtistId)).ExecuteDeleteAsync(cancellationToken);
    }

    private async Task<CatalogItem> ResolveAlbumAsync(CatalogWriteSession session, MusicAlbumClassification album, CatalogItem artist,
                                                      IReadOnlyList<int> fileIds, CancellationToken cancellationToken)
    {
        var found = await FindRootAsync(session, album.IdentityKey, cancellationToken);
        if (found != null) return found;

        CatalogItem? candidate = null;
        if (album.LocalIdentityKey != album.IdentityKey)
            candidate = await FindRootAsync(session, album.LocalIdentityKey, cancellationToken);

        if (candidate == null && fileIds.Count > 0)
        {
            // The album these files are bound to now (via their tracks), when it is one album whose
            // bound files all belong to this classification: its key changed (tags edited).
            var albumIds = await (from link in session.Db.CatalogItemFiles
                                  join track in session.Db.CatalogItems on link.CatalogItemId equals track.Id
                                  where fileIds.Contains(link.LibraryFileId) && track.Type == CatalogItemType.Track && track.ParentId != null
                                  select track.ParentId!.Value).Distinct().ToListAsync(cancellationToken);
            if (albumIds.Count == 1)
            {
                var albumId = albumIds[0];
                var foreign = await (from track in session.Db.CatalogItems
                                     join link in session.Db.CatalogItemFiles on track.Id equals link.CatalogItemId
                                     where track.ParentId == albumId && !fileIds.Contains(link.LibraryFileId)
                                     select link.LibraryFileId).AnyAsync(cancellationToken);
                if (!foreign)
                    candidate = await session.Db.CatalogItems.FirstOrDefaultAsync(i => i.Id == albumId && i.Type == CatalogItemType.Album, cancellationToken);
            }
        }

        if (candidate != null && !candidate.MatchLocked)
        {
            var survivor = Require(await _identity.ReKeyCoreAsync(session, candidate.Id, album.IdentityKey, allowLocked: false, cancellationToken),
                                   candidate.Id, album.IdentityKey);
            var item = await session.Db.CatalogItems.FirstAsync(i => i.Id == survivor, cancellationToken);
            session.Roots[album.IdentityKey] = item;
            return item;
        }

        return await EnsureRootAsync(session, new RootSpec(CatalogItemType.Album, album.IdentityKey, album.Title, album.Year, MatchState.Local)
        {
            MusicBrainzId = album.MusicBrainzReleaseId,
            ParentId      = artist.Id,
        }, cancellationToken);
    }

    private static async Task UpdateAlbumFactsAsync(CatalogWriteSession session, CatalogItem albumItem, MusicAlbumClassification album,
                                                    CancellationToken cancellationToken)
    {
        // Names follow the tags while nobody fixed the album (music matched online keeps the tag names; only a manual, locked match stays as it is).
        if (albumItem.MatchState != MatchState.Manual && !albumItem.MatchLocked)
        {
            if (albumItem.Title != album.Title) albumItem.Title = album.Title;
            if (albumItem.NormalizedTitle != album.NormalizedTitle) albumItem.NormalizedTitle = album.NormalizedTitle;
            if (albumItem.SortTitle != album.SortTitle) albumItem.SortTitle = album.SortTitle;
            if (albumItem.Year != album.Year) albumItem.Year = album.Year;
            if (album.MusicBrainzReleaseId != null && albumItem.MusicBrainzId != album.MusicBrainzReleaseId)
                albumItem.MusicBrainzId = album.MusicBrainzReleaseId;
            // A tagged release group is what online music metadata is fetched by; a changed one is fetched again soon.
            if (IdentityKeys.NormalizeMusicBrainzId(album.MusicBrainzReleaseGroupId) is { } releaseGroup && albumItem.MusicBrainzMatchId != releaseGroup)
            {
                var refetch = albumItem.MusicBrainzMatchId != null;
                albumItem.MusicBrainzMatchId = releaseGroup;
                if (refetch)
                {
                    albumItem.MetadataRefreshedAt = null;
                    albumItem.NextMatchAttemptAt  = null;
                    albumItem.MatchAttempts       = 0;
                }
            }
        }

        foreach (var name in album.Genres.Take(8))
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 128) continue;
            var genre = await session.Db.Genres.FirstOrDefaultAsync(g => g.Name == trimmed, cancellationToken);
            if (genre == null)
            {
                genre = new Genre { Name = trimmed };
                session.Db.Genres.Add(genre);
                await session.Db.SaveChangesAsync(cancellationToken);
            }
            var genreId = genre.Id;
            if (!await session.Db.ItemGenres.AnyAsync(g => g.GenreId == genreId && g.CatalogItemId == albumItem.Id, cancellationToken))
                session.Db.ItemGenres.Add(new ItemGenre { GenreId = genreId, CatalogItemId = albumItem.Id });
        }
        await session.Db.SaveChangesAsync(cancellationToken);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static CatalogItem NewItem(CatalogWriteSession session, CatalogItemType type, string title, MatchState matchState)
    {
        var (clean, sort) = CleanTitle(title);
        var normalized = TitleNormalizer.Normalize(clean);
        return new CatalogItem
        {
            Type            = type,
            Title           = clean,
            NormalizedTitle = normalized.Length > 512 ? normalized[..512] : normalized,
            SortTitle       = sort,
            MatchState      = matchState,
            RatingSystem    = RatingSystem.None,
            AddedAt         = session.Now,
            UpdatedAt       = session.Now,
        };
    }

    /// <summary>
    ///     Seasons and episodes carry their show's rating, so a new
    ///     episode of an already rated show is never "unrated" until the matcher's next pass reaches it.
    /// </summary>
    private static void InheritRating(CatalogItem child, CatalogItem show)
    {
        child.ContentRating = show.ContentRating;
        child.RatingCountry = show.RatingCountry;
        child.RatingSystem  = show.RatingSystem;
        child.RatingRank    = show.RatingRank;
    }

    /// <summary>
    ///     Copies show <paramref name="showId"/>'s four rating columns to every season and episode under it that differs
    ///     (after a merge re-parented children, or a rating change). SQL only; tracked entities are not updated, so call
    ///     it before <see cref="CatalogWriteSession.InvalidateCaches"/> or re-read afterwards.
    /// </summary>
    /// <param name="db"> The session's context (inside the gate and a transaction). </param>
    /// <param name="showId"> The show. </param>
    /// <param name="now"> <c>UpdatedAt</c> of changed rows. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> Rows changed. </returns>
    public static async Task<int> InheritRatingsAsync(MediaServerDbContext db, int showId, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var show = await db.CatalogItems.AsNoTracking().Where(i => i.Id == showId && i.Type == CatalogItemType.Show)
                           .Select(i => new { i.ContentRating, i.RatingCountry, i.RatingSystem, i.RatingRank })
                           .FirstOrDefaultAsync(cancellationToken);
        if (show == null) return 0;
        return await db.CatalogItems
            .Where(i => ((i.Type == CatalogItemType.Season && i.ParentId == showId) || (i.Type == CatalogItemType.Episode && i.GrandparentId == showId))
                        && (i.ContentRating != show.ContentRating || i.RatingCountry != show.RatingCountry
                            || i.RatingSystem != show.RatingSystem || i.RatingRank != show.RatingRank))
            .ExecuteUpdateAsync(u => u
                .SetProperty(i => i.ContentRating, show.ContentRating)
                .SetProperty(i => i.RatingCountry, show.RatingCountry)
                .SetProperty(i => i.RatingSystem, show.RatingSystem)
                .SetProperty(i => i.RatingRank, show.RatingRank)
                .SetProperty(i => i.UpdatedAt, now), cancellationToken);
    }

    /// <summary> Display title ("Untitled" when blank, at most 512 characters) and its sort title. </summary>
    private static (string Title, string SortTitle) CleanTitle(string? title)
    {
        var clean = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim();
        if (clean.Length > 512) clean = clean[..512];
        var sort = TitleNormalizer.SortTitle(clean);
        return (clean, sort.Length > 512 ? sort[..512] : sort);
    }

    /// <summary> The surviving id of a re-key the writer relies on; a refused re-key is a bug, so it fails loudly. </summary>
    private static int Require(IdentityOperationResult result, int itemId, string newKey)
        => result.Succeeded
            ? result.ItemId
            : throw new InvalidOperationException($"Re-keying catalog item {itemId} to '{newKey}' failed: {result.Error}.");

    /// <summary>
    ///     Inserts <paramref name="item"/>; when a concurrent writer (or an earlier step of this unit)
    ///     created the same identity first, the unique index rejects the insert (EF rolls back to its
    ///     savepoint) and the winner is re-read instead.
    /// </summary>
    private static async Task<CatalogItem> InsertOrReloadAsync(CatalogWriteSession session, CatalogItem item, Func<Task<CatalogItem?>> reload,
                                                               CancellationToken cancellationToken)
    {
        session.Db.CatalogItems.Add(item);
        try
        {
            await session.Db.SaveChangesAsync(cancellationToken);
            session.Dirty.Add(item.Id);
            return item;
        }
        catch (DbUpdateException ex) when (CatalogWriteSession.IsUniqueViolation(ex))
        {
            session.Db.Entry(item).State = EntityState.Detached;
            var winner = await reload() ?? throw new InvalidOperationException("Catalog item collided on a unique index but could not be re-read.", ex);
            return winner;
        }
    }
}
