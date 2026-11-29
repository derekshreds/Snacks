using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Scanning;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary>
///     Album covers and artist images from the music files themselves — no network lookup.
///     <list type="bullet">
///         <item><b>When.</b> Right after the classifier bound a folder's albums (<see cref="IMusicAlbumArtwork"/>, called
///         by the probe service once the gate is released), and in <see cref="SweepAsync"/> (maintenance worker) for
///         available albums that still have no cover — a restart between classification and cover, or a
///         <c>folder.jpg</c> added later.</item>
///         <item><b>Which picture.</b> The classifier's <see cref="MusicAlbumClassification.CoverCandidates"/>, best first:
///         a folder image (<c>cover</c>, <c>folder</c>, <c>front</c>, <c>album</c>, <c>AlbumArt*</c>; only when the folder
///         holds this one album), else the picture embedded in a track (copied out with ffmpeg,
///         <see cref="EmbeddedCoverExtractor"/>). A candidate that cannot be read or fails validation is skipped, and the
///         next one is tried; nothing invalid is ever stored.</item>
///         <item><b>Never re-ingested when unchanged.</b> A folder image is hashed and compared with the album's
///         <c>PosterKey</c> — equal bytes cost no decode and no write. An embedded picture is only extracted while the
///         album has no cover (a changed embedded picture is not detected until a folder image replaces it or the cover is
///         cleared). Failed sources are remembered (by path, size and modification time) for a week.</item>
///         <item><b>Writes.</b> All file, ffmpeg and image work happens outside <see cref="LibraryMutationGate"/>; then
///         one short session sets <c>PosterKey</c> = <c>ThumbKey</c> = the cover and <c>ColorsJson</c>, bumps the
///         libraries' revisions and publishes <c>items.changed</c>. A <c>MatchLocked</c> item that already has artwork is
///         left alone.</item>
///         <item><b>Artists.</b> An album artist's image is <see cref="IArtworkStore.ComposeArtistImageAsync"/> over its
///         available albums' covers, newest first (year, then date added): a 2×2 mosaic from four covers, else the newest
///         cover. It is recomputed whenever one of its albums is (re)bound and on every sweep; an unchanged cover set is
///         a memo hit. An artist's <c>NormalizedTitle</c> is never touched.</item>
///         <item><b>Online art</b> (<c>MusicMatcher</c>, marked <see cref="ArtworkMeta.PosterOnline"/>). A cover fetched
///         online gives way to any local picture — folder image or embedded — as soon as one is found (also by the sweep);
///         an artist photo fetched online is never replaced by the mosaic.</item>
///     </list>
/// </summary>
public sealed class MusicCoverService : IMusicAlbumArtwork
{
    private static readonly TimeSpan FailedSourceRetry = TimeSpan.FromDays(7);
    private const int SweepAlbumLimit = 2000;

    /// <summary> How <see cref="ArtworkMeta.ToJson"/> marks a poster fetched online (searched for by the sweep). </summary>
    private const string OnlinePosterMarker = "\"posterOnline\":true";

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly LibraryChangeNotifier _notifier;
    private readonly IArtworkStore _store;
    private readonly EmbeddedCoverExtractor _extractor;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, DateTime> _failedSources = new(StringComparer.Ordinal);
    private int _sweepCursor;

    /// <summary> Creates the service. </summary>
    public MusicCoverService(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, LibraryChangeNotifier notifier,
                             IArtworkStore store, EmbeddedCoverExtractor extractor, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(extractor);
        ArgumentNullException.ThrowIfNull(time);
        _contextFactory = contextFactory;
        _gate           = gate;
        _notifier       = notifier;
        _store          = store;
        _extractor      = extractor;
        _time           = time;
    }

    /******************************************************************
     *  Albums
     ******************************************************************/

    /// <inheritdoc/>
    public async Task AlbumsBoundAsync(int libraryId, IReadOnlyList<BoundMusicAlbum> albums, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(albums);
        var distinct = albums.GroupBy(a => a.AlbumId).Select(g => g.First()).ToList();
        if (distinct.Count == 0) return;

        Dictionary<int, (string? PosterKey, bool Locked, int? ArtistId, bool Online)> current;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            var ids = distinct.Select(a => a.AlbumId).ToList();
            current = (await db.CatalogItems.AsNoTracking()
                               .Where(i => ids.Contains(i.Id) && i.Type == CatalogItemType.Album)
                               .Select(i => new { i.Id, i.PosterKey, i.MatchLocked, i.ParentId, i.ArtworkMetaJson })
                               .ToListAsync(cancellationToken))
                      .ToDictionary(i => i.Id, i => (i.PosterKey, i.MatchLocked, i.ParentId, ArtworkMeta.Parse(i.ArtworkMetaJson).PosterOnline));
        }

        // Outside the gate: read, extract, validate, ingest.
        var updates = new Dictionary<int, ArtworkIngestResult>();
        foreach (var album in distinct)
        {
            if (!current.TryGetValue(album.AlbumId, out var state)) continue;
            if (state.Locked && state.PosterKey != null) continue;
            var cover = await ResolveCoverAsync(album.Album.CoverCandidates, state.PosterKey, state.Online, cancellationToken);
            if (cover != null) updates[album.AlbumId] = cover;
        }

        // The artists' images see the new covers before they are written, so albums and artists land in one transaction.
        var artists = distinct.Select(a => a.ArtistId)
                              .Concat(current.Values.Where(v => v.ArtistId != null).Select(v => v.ArtistId!.Value))
                              .Where(id => id > 0).Distinct().ToList();
        var pending = updates.ToDictionary(u => u.Key, u => u.Value.Key);
        foreach (var (artistId, image) in await ComposeArtistImagesAsync(artists, pending, cancellationToken))
            updates[artistId] = image;
        await ApplyAsync(updates, cancellationToken);
    }

    /// <summary>
    ///     The cover to store for an album, or <see langword="null"/> when nothing changes (unchanged, no usable candidate,
    ///     or only an embedded picture while the album already has a cover from its files). A cover fetched online
    ///     (<paramref name="currentOnline"/>) gives way to any local picture: the files' art always wins.
    /// </summary>
    private async Task<ArtworkIngestResult?> ResolveCoverAsync(IReadOnlyList<CoverArtCandidate> candidates, string? currentKey, bool currentOnline,
                                                              CancellationToken cancellationToken)
    {
        foreach (var candidate in candidates.OrderBy(c => c.Rank))
        {
            if (candidate.Source == CoverArtSource.EmbeddedPicture && currentKey != null && !currentOnline) return null;
            var stat = LibraryEnumerator.Stat(candidate.Path);
            if (stat == null) continue;
            // An empty or oversized folder image is never opened: a FIFO or device named cover.jpg reports size 0, and
            // opening it would block this hand-off for ever.
            if (candidate.Source == CoverArtSource.FolderImage && stat.Value.Size is <= 0 or > ArtworkLimits.MaxBytes) continue;
            var signature = SourceSignature(candidate.Path, stat.Value);
            if (IsKnownFailure(signature)) continue;

            byte[]? bytes;
            try
            {
                bytes = candidate.Source == CoverArtSource.FolderImage
                    ? await ReadImageFileAsync(candidate.Path, cancellationToken)
                    : await _extractor.ExtractAsync(candidate.Path, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                bytes = null;
            }
            if (bytes == null)
            {
                RememberFailure(signature);
                continue;
            }
            if (string.Equals(ArtworkKeys.Compute(bytes), currentKey, StringComparison.Ordinal)) return null;
            try
            {
                return await _store.IngestFromBytesAsync(bytes, cancellationToken);
            }
            catch (ArtworkRejectedException ex)
            {
                Log.Debug("Media server: cover candidate {Path} skipped: {Reason}", candidate.Path, ex.Reason);
                RememberFailure(signature);
            }
        }
        return null;
    }

    private static async Task<byte[]?> ReadImageFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                                FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is 0 or > ArtworkLimits.MaxBytes) return null;
        try
        {
            return await BoundedReads.ReadAsync(stream, ArtworkLimits.MaxBytes, cancellationToken);
        }
        catch (ResponseTooLargeException)
        {
            return null;
        }
    }

    /******************************************************************
     *  Artists
     ******************************************************************/

    /// <summary> Recomputes the image of each artist from its available albums' covers (newest first) and writes the changes. </summary>
    /// <param name="artistIds"> Artist item ids. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task RefreshArtistsAsync(IReadOnlyCollection<int> artistIds, CancellationToken cancellationToken)
        => await ApplyAsync(await ComposeArtistImagesAsync(artistIds, null, cancellationToken), cancellationToken);

    /// <summary>
    ///     The new image of each artist whose image changes (outside the gate; nothing is written). <paramref name="pendingCovers"/>
    ///     overlays album covers about to be written (album id → key).
    /// </summary>
    private async Task<Dictionary<int, ArtworkIngestResult>> ComposeArtistImagesAsync(IReadOnlyCollection<int> artistIds,
        IReadOnlyDictionary<int, string>? pendingCovers, CancellationToken cancellationToken)
    {
        var updates = new Dictionary<int, ArtworkIngestResult>();
        if (artistIds.Count == 0) return updates;
        foreach (var chunk in artistIds.Distinct().Chunk(200))
        {
            Dictionary<int, (string? PosterKey, bool Locked)> artists;
            Dictionary<int, List<string>> covers;
            await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            {
                var ids = chunk.ToList();
                // An artist photo fetched online is never replaced by the mosaic.
                artists = (await db.CatalogItems.AsNoTracking()
                                   .Where(i => ids.Contains(i.Id) && i.Type == CatalogItemType.Artist)
                                   .Select(i => new { i.Id, i.PosterKey, i.MatchLocked, i.ArtworkMetaJson })
                                   .ToListAsync(cancellationToken))
                          .Where(i => !(i.PosterKey != null && ArtworkMeta.Parse(i.ArtworkMetaJson).PosterOnline))
                          .ToDictionary(i => i.Id, i => (i.PosterKey, i.MatchLocked));
                var albums = (await db.CatalogItems.AsNoTracking()
                                      .Where(i => i.Type == CatalogItemType.Album && i.IsAvailable
                                                  && i.ParentId != null && ids.Contains(i.ParentId.Value))
                                      .Select(i => new { ArtistId = i.ParentId!.Value, i.Id, i.PosterKey, i.Year, i.AddedAt })
                                      .ToListAsync(cancellationToken))
                             .Select(a => a with { PosterKey = pendingCovers?.GetValueOrDefault(a.Id) ?? a.PosterKey })
                             .Where(a => a.PosterKey != null)
                             .ToList();
                covers = albums.GroupBy(a => a.ArtistId)
                               .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Year ?? int.MinValue)
                                                               .ThenByDescending(a => a.AddedAt)
                                                               .ThenByDescending(a => a.Id)
                                                               .Select(a => a.PosterKey!)
                                                               .Distinct(StringComparer.Ordinal)
                                                               .Take(8)
                                                               .ToList());
            }

            foreach (var (artistId, state) in artists)
            {
                if (!covers.TryGetValue(artistId, out var keys) || keys.Count == 0) continue;
                if (state.Locked && state.PosterKey != null) continue;
                ArtworkIngestResult? image;
                try
                {
                    image = await _store.ComposeArtistImageAsync(keys, cancellationToken);
                }
                catch (Exception ex) when (ex is ArtworkRejectedException or IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Media server: the image of artist {ArtistId} could not be composed", artistId);
                    continue;
                }
                if (image != null && !string.Equals(image.Key, state.PosterKey, StringComparison.Ordinal)) updates[artistId] = image;
            }
        }
        return updates;
    }

    /******************************************************************
     *  Sweep
     ******************************************************************/

    /// <summary>
    ///     Catch-up pass (maintenance worker): available albums without a cover are classified again read-only from their
    ///     stored tags plus a fresh folder listing, and get a cover when a candidate exists; then every artist's image is
    ///     refreshed (memo hits when unchanged). Writes nothing when nothing changed.
    /// </summary>
    /// <param name="cancellationToken"> Cancels the pass. </param>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var folders = new Dictionary<(int LibraryId, string DiscRoot), IReadOnlyList<string>>();
        var coverless = new HashSet<int>();
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            // At most SweepAlbumLimit per pass, continuing where the last pass stopped, so no album waits behind others for ever.
            var cursor = _sweepCursor;
            // Albums without a cover, and albums whose cover was fetched online (a folder image added later replaces it).
            var batch = await db.CatalogItems.AsNoTracking()
                                .Where(i => i.Type == CatalogItemType.Album && i.IsAvailable && i.Id > cursor
                                            && (i.PosterKey == null || (i.ArtworkMetaJson != null && i.ArtworkMetaJson.Contains(OnlinePosterMarker))))
                                .OrderBy(i => i.Id).Select(i => i.Id).Take(SweepAlbumLimit).ToListAsync(cancellationToken);
            _sweepCursor = batch.Count < SweepAlbumLimit ? 0 : batch[^1];
            coverless.UnionWith(batch);
            foreach (var chunk in coverless.Chunk(400))
            {
                var ids = chunk.ToList();
                var rows = await (from track in db.CatalogItems
                                  join link in db.CatalogItemFiles on track.Id equals link.CatalogItemId
                                  join file in db.LibraryFiles on link.LibraryFileId equals file.Id
                                  join member in db.LibraryFileMembers on file.Id equals member.LibraryFileId
                                  join library in db.Libraries on member.LibraryId equals library.Id
                                  where track.Type == CatalogItemType.Track && track.ParentId != null && ids.Contains(track.ParentId!.Value)
                                        && file.MissingSince == null && !file.IsExternalOutput && file.Kind == LibraryFileKind.Audio
                                        && library.Kind == LibraryKind.Music
                                  select new { AlbumId = track.ParentId!.Value, member.LibraryId, file.Path, library.FoldersJson })
                                 .AsNoTracking().ToListAsync(cancellationToken);
                foreach (var album in rows.GroupBy(r => r.AlbumId))
                {
                    var first = album.OrderBy(r => r.Path, StringComparer.Ordinal).First();
                    var roots = LibraryFolders.Parse(first.FoldersJson);
                    var discRoot = MusicFolderClassifier.GetDiscRoot(first.Path, roots).TrimEnd('/', '\\');
                    folders.TryAdd((first.LibraryId, discRoot), roots);
                }
            }
        }

        foreach (var ((libraryId, discRoot), roots) in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bound = await ClassifyReadOnlyAsync(libraryId, roots, discRoot, coverless, cancellationToken);
            if (bound.Count > 0) await AlbumsBoundAsync(libraryId, bound, cancellationToken);
        }

        List<int> artists;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            artists = await db.CatalogItems.AsNoTracking()
                              .Where(i => i.Type == CatalogItemType.Album && i.IsAvailable && i.PosterKey != null && i.ParentId != null)
                              .Select(i => i.ParentId!.Value).Distinct().ToListAsync(cancellationToken);
        await RefreshArtistsAsync(artists, cancellationToken);
    }

    /// <summary>
    ///     The pure classification of one disc root from stored tags and a fresh image listing — nothing is written — mapped
    ///     to the albums its tracks are bound to now; only albums in <paramref name="wanted"/> are returned.
    /// </summary>
    private async Task<IReadOnlyList<BoundMusicAlbum>> ClassifyReadOnlyAsync(int libraryId, IReadOnlyList<string> roots, string discRoot,
                                                                          IReadOnlySet<int> wanted, CancellationToken cancellationToken)
    {
        IReadOnlyList<LibraryProbeService.DiscRootFile> files;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            files = await LibraryProbeService.LoadDiscRootAsync(db, libraryId, roots, discRoot, cancellationToken);
        if (files.Count == 0 || LibraryProbeService.AwaitsFirstProbe(files)) return [];
        var inputs = LibraryProbeService.ClassifierInputs(files);
        if (inputs.Count == 0) return [];

        var images = LibraryEnumerator.ListMusicFolderImages(discRoot);
        var classification = MusicFolderClassifier.ClassifyMusicFolder(discRoot, inputs, roots, images);
        var fileIds = files.ToDictionary(f => f.Path, f => f.Id, StringComparer.Ordinal);

        var bound = new List<BoundMusicAlbum>();
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            foreach (var album in classification.Albums)
            {
                var ids = album.Tracks.Select(t => fileIds.GetValueOrDefault(t.Path)).Where(id => id != 0).ToList();
                var owners = await (from link in db.CatalogItemFiles
                                    join item in db.CatalogItems on link.CatalogItemId equals item.Id
                                    where ids.Contains(link.LibraryFileId) && item.Type == CatalogItemType.Track && item.ParentId != null
                                    select new { AlbumId = item.ParentId!.Value, ArtistId = item.GrandparentId })
                                   .AsNoTracking().ToListAsync(cancellationToken);
                var owner = owners.GroupBy(o => o.AlbumId).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault();
                if (owner == null || !wanted.Contains(owner.Key)) continue;
                bound.Add(new BoundMusicAlbum(owner.Key, owner.First().ArtistId ?? 0, album));
            }
        }
        return bound;
    }

    /******************************************************************
     *  Writes
     ******************************************************************/

    /// <summary>
    ///     One short gated session for albums and artists: <c>PosterKey</c> = <c>ThumbKey</c> = key, <c>ColorsJson</c>,
    ///     the cover's size in <c>ArtworkMetaJson</c>;
    ///     bumps the libraries' revisions and publishes the changed items.
    /// </summary>
    private async Task ApplyAsync(IReadOnlyDictionary<int, ArtworkIngestResult> updates, CancellationToken cancellationToken)
    {
        if (updates.Count == 0) return;
        IReadOnlyDictionary<int, long> revisions;
        IReadOnlyCollection<int> changed;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var session = new CatalogWriteSession(db, _time.GetUtcNow().UtcDateTime);
            var ids = updates.Keys.ToList();
            var rows = await db.CatalogItems.Where(i => ids.Contains(i.Id) && (i.Type == CatalogItemType.Album || i.Type == CatalogItemType.Artist))
                               .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                var image = updates[row.Id];
                if (row.MatchLocked && row.PosterKey != null) continue;
                var meta = ArtworkMeta.Parse(row.ArtworkMetaJson);
                // The music matcher may have stored an artist photo since the mosaic was composed: the photo stays.
                if (row.Type == CatalogItemType.Artist && row.PosterKey != null && meta.PosterOnline) continue;
                var size = ArtworkSize.Of(image.Width, image.Height);
                var metaJson = (meta with { Poster = size, Thumb = size, PosterOnline = false }).ToJson();
                if (row.PosterKey == image.Key && row.ThumbKey == image.Key && row.ColorsJson == image.ColorsJson && row.ArtworkMetaJson == metaJson) continue;
                row.PosterKey  = image.Key;
                row.ThumbKey   = image.Key;
                row.ColorsJson = image.ColorsJson;
                row.ArtworkMetaJson = metaJson;
                row.UpdatedAt  = session.Now;
                session.ChangedItems.Add(row.Id);
            }
            if (session.ChangedItems.Count == 0) return;
            await db.SaveChangesAsync(cancellationToken);
            revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            changed = session.ChangedItems.ToList();
        }
        // After the gate is released (the library pipeline's convention): subscribers run synchronously and may take the gate themselves.
        _notifier.Publish(revisions, changed);
    }

    /******************************************************************
     *  Failed sources
     ******************************************************************/

    private static string SourceSignature(string path, (long Size, long Mtime) stat) => $"{path}\n{stat.Size}\n{stat.Mtime}";

    private bool IsKnownFailure(string signature)
        => _failedSources.TryGetValue(signature, out var at) && _time.GetUtcNow().UtcDateTime - at < FailedSourceRetry;

    private void RememberFailure(string signature)
    {
        if (_failedSources.Count > 10_000) _failedSources.Clear();
        _failedSources[signature] = _time.GetUtcNow().UtcDateTime;
    }
}
