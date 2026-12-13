using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Library.Scanning;

namespace Snacks.MediaServer.Library.FileEvents;

/// <summary> A targeted rescan an event asks for (the event's path was not indexed yet). </summary>
/// <param name="LibraryId"> The library. </param>
/// <param name="Folder"> The folder to rescan. </param>
public sealed record FolderRescanRequest(int LibraryId, string Folder);

/// <summary>
///     Applies transcoder file events under <see cref="LibraryMutationGate"/>:
///     <list type="bullet">
///         <item><b>FileReplaced</b>(old, new): the indexed row is rebound <b>in place</b> (same
///         <c>LibraryFile.Id</c>, so links, user-state <c>LastFileId</c> and history survive) and re-probed;
///         old == new is an in-place re-probe. A finished motion preview follows its source across the
///         transcode. When a scan already indexed the new path, that row is folded
///         into the original. Paths not indexed yet → a targeted rescan of the new folder.</item>
///         <item><b>OutputProduced</b>(source, output): the output becomes a version of every item the source
///         is linked to, without re-parsing its name; skipped when the source is in no library. Its memberships
///         are the libraries whose folders hold it; an output outside every library folder inherits the source's
///         memberships and is flagged <c>IsExternalOutput</c> (scans stat it directly). An output row that already
///         exists gets a fresh fingerprint and its memberships and flag re-derived.</item>
///         <item><b>FileDeleted</b>(path): marked missing — only when the file is really gone and its library
///         root is reachable (the scan's guard rules).</item>
///     </list>
/// </summary>
public sealed class LibraryFileEventHandler
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly CatalogWriter _writer;
    private readonly LibraryChangeNotifier _notifier;
    private readonly TimeProvider _time;

    /// <summary> Creates the handler. </summary>
    public LibraryFileEventHandler(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, CatalogWriter writer,
                                   LibraryChangeNotifier notifier, TimeProvider time)
    {
        _contextFactory = contextFactory;
        _gate           = gate;
        _writer         = writer;
        _notifier       = notifier;
        _time           = time;
    }

    /// <summary> Applies one event; returns targeted rescans to queue (empty when none). </summary>
    /// <param name="fileEvent"> The event. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public async Task<IReadOnlyList<FolderRescanRequest>> HandleAsync(MediaFileEvent fileEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileEvent);
        using var pending = fileEvent.PendingWrite;
        using var _ = await _gate.EnterAsync(cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var libraries = await db.Libraries.AsNoTracking().Select(l => new LibraryShape(l.Id, l.Kind, l.FoldersJson)).ToListAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = new CatalogWriteSession(db, _time.GetUtcNow().UtcDateTime);

        var rescans = fileEvent.Kind switch
        {
            MediaFileEventKind.Replaced       => await ReplacedAsync(session, libraries, fileEvent, cancellationToken),
            MediaFileEventKind.OutputProduced => await OutputProducedAsync(session, libraries, fileEvent.Path, fileEvent.OtherPath!, cancellationToken),
            MediaFileEventKind.Deleted        => await DeletedAsync(session, libraries, fileEvent.Path, cancellationToken),
            _                                 => [],
        };

        if (session.ChangedLibraries.Count == 0 && session.Dirty.Count == 0)
        {
            await tx.RollbackAsync(cancellationToken);
            return rescans;
        }
        var revisions = await session.CommitAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        _notifier.Publish(revisions, session.ChangedItems);
        return rescans;
    }

    private sealed record LibraryShape(int Id, LibraryKind Kind, string FoldersJson)
    {
        public IReadOnlyList<string> Folders { get; } = LibraryFolders.Parse(FoldersJson);

        public bool Accepts(string path)
            => LibraryFolders.RootOf(Folders, path) != null
               && MediaFileKinds.Detect(path) is { } kind && MediaFileKinds.IsAcceptedBy(Kind, kind);
    }

    /******************************************************************
     *  FileReplaced
     ******************************************************************/

    private async Task<IReadOnlyList<FolderRescanRequest>> ReplacedAsync(CatalogWriteSession session, List<LibraryShape> libraries,
                                                                         MediaFileEvent change, CancellationToken cancellationToken)
    {
        var db = session.Db;
        var newPath = change.OtherPath!;
        var oldKey = PathKeys.Create(change.Path);
        var newKey = PathKeys.Create(newPath);
        var row = await db.LibraryFiles.FirstOrDefaultAsync(f => f.PathKey == oldKey, cancellationToken);
        // A fast Arr rename can remove the intermediate path before the first event can stat it.
        if (row == null && change.OriginalPath is { } original && !File.Exists(original))
        {
            oldKey = PathKeys.Create(original);
            row = await db.LibraryFiles.FirstOrDefaultAsync(f => f.PathKey == oldKey, cancellationToken);
        }
        row ??= await db.LibraryFiles.FirstOrDefaultAsync(f => f.PathKey == newKey, cancellationToken);
        if (row == null)
        {
            return libraries.Where(l => l.Accepts(newPath))
                            .Select(l => new FolderRescanRequest(l.Id, LibraryPaths.GetDirectory(newPath))).ToList();
        }

        var stat = LibraryEnumerator.Stat(newPath);
        if (stat == null) return [];

        // Only a confirmed transcode of the indexed source carries its standalone clip and poster forward.
        // Advance the validity stamp in the same transaction as the file, keeping the original generation
        // key and immutable URL. Never adopt a stale clip, a destination-only match or a partial job.
        // Other extras depend on the original streams/timeline and expire through normal maintenance.
        var versionChanged = (row.Size, row.Mtime) != stat.Value;
        var matchesSwap = change.Versions is not { } swap || (swap.Source == (row.Size, row.Mtime) && swap.Output == stat);
        if (row.Kind == LibraryFileKind.Video && row.PathKey == oldKey && versionChanged && matchesSwap)
        {
            var (size, mtime) = stat.Value;
            await db.MediaAssets.Where(a => a.LibraryFileId == row.Id && a.Kind == MediaAssetKind.Preview
                                             && a.State == MediaAssetState.Ready && a.UrlKey != null
                                             && a.FileSize == row.Size && a.FileMtime == row.Mtime)
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.FileSize, size).SetProperty(a => a.FileMtime, mtime), cancellationToken);
        }

        if (row.Path != newPath)
        {
            var other = await db.LibraryFiles.FirstOrDefaultAsync(f => f.PathKey == newKey, cancellationToken);
            if (other != null && other.Id != row.Id)
                await FoldIntoAsync(session, other.Id, row.Id, cancellationToken);
            row.Path      = newPath;
            row.PathKey   = newKey;
            row.Directory = LibraryPaths.GetDirectory(newPath);
            row.FileName  = LibraryPaths.GetFileName(newPath);
        }
        row.Size         = stat.Value.Size;
        row.Mtime        = stat.Value.Mtime;
        row.Fingerprint  = FileFingerprint.TryCompute(newPath) ?? row.Fingerprint;
        row.MissingSince = null;
        if (change.OriginalPath == null || versionChanged) LibraryScanner.QueueProbe(row, session.Now);
        await RefreshVideoPathFactsAsync(row, libraries, cancellationToken);
        await SyncMembershipsAsync(session, row, libraries, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await LibraryScanner.MarkLinkedDirtyAsync(session, [row.Id], cancellationToken);
        return [];
    }

    /// <summary>
    ///     Folds a row the scan created for a path into the row that owns the title (links, last-file and
    ///     history pointers move; the duplicate is deleted).
    /// </summary>
    private static async Task FoldIntoAsync(CatalogWriteSession session, int duplicateId, int ownerId, CancellationToken cancellationToken)
    {
        var db = session.Db;
        await LibraryScanner.MarkLinkedDirtyAsync(session, [duplicateId], cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT OR IGNORE INTO "CatalogItemFiles" ("CatalogItemId", "LibraryFileId")
              SELECT "CatalogItemId", {ownerId} FROM "CatalogItemFiles" WHERE "LibraryFileId" = {duplicateId}
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "UserItemStates" SET "LastFileId" = {ownerId} WHERE "LastFileId" = {duplicateId}""", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "PlaybackHistory" SET "LibraryFileId" = {ownerId} WHERE "LibraryFileId" = {duplicateId}""", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT OR IGNORE INTO "LibraryFileMembers" ("LibraryId", "LibraryFileId")
              SELECT "LibraryId", {ownerId} FROM "LibraryFileMembers" WHERE "LibraryFileId" = {duplicateId}
            """, cancellationToken);
        await db.LibraryFiles.Where(f => f.Id == duplicateId).ExecuteDeleteAsync(cancellationToken);
    }

    /******************************************************************
     *  OutputProduced
     ******************************************************************/

    private async Task<IReadOnlyList<FolderRescanRequest>> OutputProducedAsync(CatalogWriteSession session, List<LibraryShape> libraries,
                                                                               string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var db = session.Db;
        var sourceKey = PathKeys.Create(sourcePath);
        var source = await db.LibraryFiles.AsNoTracking().FirstOrDefaultAsync(f => f.PathKey == sourceKey, cancellationToken);
        if (source == null) return [];
        var sourceLibraries = await db.LibraryFileMembers.AsNoTracking().Where(m => m.LibraryFileId == source.Id)
                                      .Select(m => m.LibraryId).ToListAsync(cancellationToken);
        if (sourceLibraries.Count == 0) return [];
        var stat = LibraryEnumerator.Stat(outputPath);
        if (stat == null) return [];

        var outputKey = PathKeys.Create(outputPath);
        var row = await db.LibraryFiles.FirstOrDefaultAsync(f => f.PathKey == outputKey, cancellationToken);
        var containing = libraries.Where(l => l.Accepts(outputPath)).Select(l => l.Id).ToList();
        if (row == null)
        {
            row = new LibraryFile
            {
                Path             = outputPath,
                PathKey          = outputKey,
                Directory        = LibraryPaths.GetDirectory(outputPath),
                FileName         = LibraryPaths.GetFileName(outputPath),
                Size             = stat.Value.Size,
                Mtime            = stat.Value.Mtime,
                Fingerprint      = FileFingerprint.TryCompute(outputPath),
                Kind             = MediaFileKinds.Detect(outputPath) ?? source.Kind,
                Edition          = source.Edition,
                IsStackedPart    = source.IsStackedPart,
                AddedAt          = session.Now,
                NextProbeAt      = session.Now,
            };
            db.LibraryFiles.Add(row);
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            // A repeated keep-both encode over an earlier output: new bytes, so a new fingerprint too, or a later
            // move of it could not be rebound by rule (1b).
            row.Size          = stat.Value.Size;
            row.Mtime         = stat.Value.Mtime;
            row.Fingerprint   = FileFingerprint.TryCompute(outputPath) ?? row.Fingerprint;
            row.MissingSince  = null;
            row.Edition       = source.Edition;
            row.IsStackedPart = source.IsStackedPart;
            LibraryScanner.QueueProbe(row, session.Now);
        }
        if (row.Kind == LibraryFileKind.Video) await RefreshSidecarsAsync(row);

        // Memberships: libraries whose folders hold the output, else the source's (an OutputDirectory elsewhere,
        // flagged IsExternalOutput: scans stat it directly). Both are re-derived on every event, so an output that
        // now lies inside a library folder is an ordinary file of that library again and stale memberships go.
        var wanted = containing.Count > 0 ? containing : sourceLibraries;
        row.IsExternalOutput = containing.Count == 0;
        var have = await db.LibraryFileMembers.Where(m => m.LibraryFileId == row.Id).ToListAsync(cancellationToken);
        foreach (var stale in have.Where(m => !wanted.Contains(m.LibraryId)))
            db.LibraryFileMembers.Remove(stale);
        foreach (var libraryId in wanted.Where(id => have.All(m => m.LibraryId != id)))
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = libraryId, LibraryFileId = row.Id });
        foreach (var libraryId in wanted.Concat(have.Select(m => m.LibraryId))) session.ChangedLibraries.Add(libraryId);
        await db.SaveChangesAsync(cancellationToken);

        // Link as a version of the source's items, without re-parsing the output name.
        var sourceItems = await db.CatalogItemFiles.AsNoTracking().Where(l => l.LibraryFileId == source.Id)
                                  .Select(l => l.CatalogItemId).ToListAsync(cancellationToken);
        if (sourceItems.Count > 0)
        {
            var current = await db.CatalogItemFiles.AsNoTracking().Where(l => l.LibraryFileId == row.Id)
                                  .Select(l => l.CatalogItemId).ToListAsync(cancellationToken);
            foreach (var stray in current.Except(sourceItems))
                await CatalogWriter.UnlinkAsync(session, stray, row.Id, cancellationToken);
            foreach (var itemId in sourceItems)
                await _writer.LinkAsync(session, itemId, row.Id, cancellationToken);
        }
        session.Dirty.UnionWith(sourceItems);
        return [];
    }

    /******************************************************************
     *  FileDeleted
     ******************************************************************/

    private static async Task<IReadOnlyList<FolderRescanRequest>> DeletedAsync(CatalogWriteSession session, List<LibraryShape> libraries,
                                                                                string path, CancellationToken cancellationToken)
    {
        var db = session.Db;
        var key = PathKeys.Create(path);
        var row = await db.LibraryFiles.FirstOrDefaultAsync(f => f.PathKey == key, cancellationToken);
        if (row == null || row.MissingSince != null || File.Exists(path)) return [];

        // Guard: only when the file's library folder is reachable (an unmounted share is not a delete).
        var members = await db.LibraryFileMembers.AsNoTracking().Where(m => m.LibraryFileId == row.Id).Select(m => m.LibraryId).ToListAsync(cancellationToken);
        var reachable = libraries.Where(l => members.Contains(l.Id))
                                 .Select(l => LibraryFolders.RootOf(l.Folders, path))
                                 .Any(root => root != null && LibraryEnumerator.IsReachable(root));
        if (!reachable && !row.IsExternalOutput) return [];

        row.MissingSince = session.Now;
        await db.SaveChangesAsync(cancellationToken);
        foreach (var libraryId in members) session.ChangedLibraries.Add(libraryId);
        await LibraryScanner.MarkLinkedDirtyAsync(session, [row.Id], cancellationToken);
        return [];
    }

    /******************************************************************
     *  Shared
     ******************************************************************/

    private static Task RefreshVideoPathFactsAsync(LibraryFile row, List<LibraryShape> libraries, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (row.Kind != LibraryFileKind.Video) return Task.CompletedTask;
        var roots = libraries.Where(l => l.Kind == LibraryKind.Video).SelectMany(l => l.Folders).ToList();
        var classification = VideoPathClassifier.Classify(row.Path, roots);
        row.Edition = classification.Edition;
        row.IsStackedPart = classification.IsStackedPart;
        return RefreshSidecarsAsync(row);
    }

    private static Task RefreshSidecarsAsync(LibraryFile row)
    {
        try
        {
            var listing = Directory.Exists(row.Directory)
                ? Directory.EnumerateFiles(row.Directory).Select(Path.GetFileName).OfType<string>().ToList()
                : [];
            var sidecars = SidecarSubtitles.FindFor(row.FileName, listing);
            var signature = SubtitleStreams.Signature(sidecars);
            if (signature != row.SidecarSignature)
            {
                row.SubtitleStreamsJson = SubtitleStreams.WithSidecars(row.SubtitleStreamsJson, sidecars);
                row.SidecarSignature = signature;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sidecars are refreshed by the next scan.
        }
        return Task.CompletedTask;
    }

    private static async Task SyncMembershipsAsync(CatalogWriteSession session, LibraryFile row, List<LibraryShape> libraries,
                                                   CancellationToken cancellationToken)
    {
        var db = session.Db;
        var have = await db.LibraryFileMembers.Where(m => m.LibraryFileId == row.Id).ToListAsync(cancellationToken);
        foreach (var member in have) session.ChangedLibraries.Add(member.LibraryId);
        if (row.IsExternalOutput) return;
        var wanted = libraries.Where(l => l.Accepts(row.Path)).Select(l => l.Id).ToHashSet();
        if (wanted.Count == 0) return;   // moved outside every library: keep memberships; the next scan decides
        foreach (var member in have.Where(m => !wanted.Contains(m.LibraryId)))
            db.LibraryFileMembers.Remove(member);
        foreach (var libraryId in wanted.Where(id => have.All(m => m.LibraryId != id)))
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = libraryId, LibraryFileId = row.Id });
        foreach (var libraryId in wanted) session.ChangedLibraries.Add(libraryId);
    }
}
