using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Probing;
using LibraryEntity = Snacks.MediaServer.Data.Library;

namespace Snacks.MediaServer.Library.Scanning;

/// <summary>
///     Phase 2 of a scan: probes files whose <c>NextProbeAt</c> is due, with bounded
///     parallelism (<c>ProbeParallelism</c>) and a per-file timeout, outside the write gate; applies results
///     under the gate after re-checking that the row still describes the probed bytes (size/mtime), so a
///     probe never overwrites a newer change. A failure keeps the previous facts, records
///     <c>ProbeError</c> and backs off (5 min, 30 min, 2 h, 12 h, then daily) — it never removes a file.
///     Audio files are classified per disc-root folder once none of the folder's tracks is still waiting
///     for its first probe (compilation detection needs the whole folder). The need is durable: the probe-apply transaction stamps <c>LibraryFile.MusicClassifyDueAt</c>, only the
///     transaction that classifies the folder clears it, and every probe run retries the folders still marked
///     — so an exception, a disable or a shutdown between the two never leaves an album out of the catalog.
///     One failing folder never blocks the others (it is retried after <see cref="LibraryScanTuning.MusicClassifyRetryDelay"/>).
/// </summary>
public sealed class LibraryProbeService
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(12), TimeSpan.FromDays(1),
    ];

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly MediaFileActivity _activity;
    private readonly IMediaProbe _probe;
    private readonly CatalogWriter _writer;
    private readonly LibraryStatusService _status;
    private readonly LibraryChangeNotifier _notifier;
    private readonly MediaServerSettingsStore _settings;
    private readonly LibraryScanTuning _tuning;
    private readonly TimeProvider _time;
    private readonly IMusicAlbumArtwork _artwork;
    private readonly UserStateNotifier? _userStates;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    /// <summary> Creates the service. </summary>
    public LibraryProbeService(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, IMediaProbe probe,
                               CatalogWriter writer, LibraryStatusService status, LibraryChangeNotifier notifier,
                               MediaServerSettingsStore settings, LibraryScanTuning tuning, TimeProvider time,
                               IMusicAlbumArtwork artwork, MediaFileActivity activity, UserStateNotifier? userStates = null)
    {
        _userStates     = userStates;
        _contextFactory = contextFactory;
        _gate           = gate;
        _activity       = activity;
        _probe          = probe;
        _writer         = writer;
        _status         = status;
        _notifier       = notifier;
        _settings       = settings;
        _tuning         = tuning;
        _time           = time;
        _artwork        = artwork;
    }

    /// <summary> Backoff after <paramref name="attempts"/> consecutive failures. </summary>
    public static TimeSpan BackoffFor(int attempts) => Backoff[Math.Clamp(attempts, 1, Backoff.Length) - 1];

    /// <summary>
    ///     Probes every due file (of <paramref name="libraryId"/>, or all libraries) until none is due, then
    ///     classifies the music folders that became complete. Concurrent calls run one after another.
    /// </summary>
    /// <param name="libraryId"> Restrict to one library; <see langword="null"/> = all. </param>
    /// <param name="cancellationToken"> Cancels the run (files already probed keep their results). </param>
    /// <returns> Number of files probed. </returns>
    public async Task<int> ProbeDueAsync(int? libraryId, CancellationToken cancellationToken)
    {
        await _runLock.WaitAsync(cancellationToken);
        try
        {
            var total = 0;
            var skip = new HashSet<int>();
            while (true)
            {
                var due = await LoadDueAsync(libraryId, skip, cancellationToken);
                if (due.Count == 0) break;
                foreach (var library in due.SelectMany(d => d.Libraries).Distinct())
                    _status.SetProbing(library, true, Now());

                var outcomes = new (DueFile File, MediaProbeOutcome? Outcome)[due.Count];
                var parallelism = Math.Clamp(_settings.Current.ProbeParallelism, 1, 16);
                await Parallel.ForEachAsync(Enumerable.Range(0, due.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                    async (index, ct) =>
                    {
                        var file = due[index];
                        if (_activity.IsWriting(PathKeys.Create(file.Path)))
                        {
                            // A source parked as .bak is temporarily absent. Leave its probe due.
                            outcomes[index] = (file, null);
                            return;
                        }
                        var stat = LibraryEnumerator.Stat(file.Path);
                        MediaProbeOutcome? outcome = stat == null
                            ? MediaProbeOutcome.Failed("file not found")
                            : stat.Value.Size != file.Size || stat.Value.Mtime != file.Mtime
                                ? null
                                : await _probe.ProbeAsync(file.Path, file.Kind, ct);
                        outcomes[index] = (file, outcome);
                    });

                await ApplyAsync(outcomes.Where(o => o.Outcome != null).Select(o => (o.File, o.Outcome!)).ToList(), cancellationToken);
                // Files that changed under us are re-probed after the next scan updates their size/mtime.
                foreach (var (file, outcome) in outcomes)
                    if (outcome == null) skip.Add(file.Id);
                total += due.Count;
            }

            // Folders whose classification is still owed (interrupted, failed, or not ready earlier).
            await ClassifyDueMusicAsync(libraryId, cancellationToken);
            await RefreshProbingFlagsAsync(cancellationToken);
            return total;
        }
        finally
        {
            _runLock.Release();
        }
    }

    /// <summary>
    ///     The earliest <c>NextProbeAt</c> or owed music classification (<c>MusicClassifyDueAt</c>) — the worker's
    ///     sleep bound — or <see langword="null"/> when nothing is pending.
    /// </summary>
    public async Task<DateTime?> NextDueAtAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var probe = await db.LibraryFiles.AsNoTracking().Where(f => f.NextProbeAt != null && f.MissingSince == null)
                            .MinAsync(f => f.NextProbeAt, cancellationToken);
        var classify = await ClassificationsOwed(db).MinAsync(r => (DateTime?)r.DueAt, cancellationToken);
        return probe == null ? classify : classify == null || probe <= classify ? probe : classify;
    }

    /// <summary> Files of the library waiting for their first probe since they were added or changed. </summary>
    public static Task<int> CountPendingAsync(MediaServerDbContext db, int libraryId, CancellationToken cancellationToken)
        => (from file in db.LibraryFiles
            join member in db.LibraryFileMembers on file.Id equals member.LibraryFileId
            where member.LibraryId == libraryId && file.NextProbeAt != null && file.ProbeAttempts == 0 && file.MissingSince == null
            select file.Id).CountAsync(cancellationToken);

    /******************************************************************
     *  Internals
     ******************************************************************/

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private sealed record DueFile(int Id, string Path, string Directory, long Size, long Mtime, LibraryFileKind Kind, List<int> Libraries);

    private async Task<List<DueFile>> LoadDueAsync(int? libraryId, HashSet<int> skip, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = Now();
        var query = db.LibraryFiles.AsNoTracking().Where(f => f.NextProbeAt != null && f.NextProbeAt <= now && f.MissingSince == null);
        if (libraryId != null)
        {
            var id = libraryId.Value;
            query = query.Where(f => db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id && m.LibraryId == id));
        }
        var rows = await query.OrderBy(f => f.NextProbeAt).ThenBy(f => f.Id)
                              .Where(f => !skip.Contains(f.Id))
                              .Take(_tuning.ProbeBatchSize)
                              .Select(f => new { f.Id, f.Path, f.Directory, f.Size, f.Mtime, f.Kind })
                              .ToListAsync(cancellationToken);
        var ids = rows.Select(r => r.Id).ToList();
        var members = await db.LibraryFileMembers.AsNoTracking().Where(m => ids.Contains(m.LibraryFileId)).ToListAsync(cancellationToken);
        return rows.Select(r => new DueFile(r.Id, r.Path, r.Directory, r.Size, r.Mtime, r.Kind,
                                            members.Where(m => m.LibraryFileId == r.Id).Select(m => m.LibraryId).ToList())).ToList();
    }

    private async Task ApplyAsync(List<(DueFile File, MediaProbeOutcome Outcome)> results, CancellationToken cancellationToken)
    {
        if (results.Count == 0) return;
        var musicFiles = new HashSet<(int LibraryId, string Path)>();

        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var session = new CatalogWriteSession(db, Now());
            var ids = results.Select(r => r.File.Id).ToList();
            var rows = await db.LibraryFiles.Where(f => ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id, cancellationToken);
            var touched = new List<int>();
            var shortened = new List<(int FileId, double Duration)>();

            foreach (var (file, outcome) in results)
            {
                if (!rows.TryGetValue(file.Id, out var row)) continue;
                // Re-validate: the row must still describe the bytes we probed.
                if (row.Path != file.Path || row.Size != file.Size || row.Mtime != file.Mtime || row.NextProbeAt == null
                    || _activity.IsWriting(row.PathKey)) continue;

                // Owed until the folder is classified (cleared only in that transaction).
                if (row.Kind == LibraryFileKind.Audio && !row.IsExternalOutput) row.MusicClassifyDueAt = session.Now;
                if (outcome.Succeeded)
                {
                    var before = row.DurationSeconds;
                    outcome.Facts!.ApplyTo(row);
                    // Another cut at the same path (or a corrected duration) shorter than before.
                    if (before is { } old && row.DurationSeconds is { } now && now < old - 1) shortened.Add((row.Id, now));
                    row.ProbedAt      = session.Now;
                    row.ProbeError    = null;
                    row.ProbeAttempts = 0;
                    row.NextProbeAt   = null;
                }
                else
                {
                    row.ProbeError    = Truncate(outcome.Error ?? "probe failed", 2000);
                    row.ProbeAttempts = Math.Min(row.ProbeAttempts + 1, 1000);
                    row.NextProbeAt   = session.Now + BackoffFor(row.ProbeAttempts);
                }
                touched.Add(row.Id);
                foreach (var library in file.Libraries) session.ChangedLibraries.Add(library);
                // An output attached by OutputProduced outside the library folders is a version of its
                // source's track and is never re-parsed from the folder it happens to sit in.
                if (row.Kind == LibraryFileKind.Audio && !row.IsExternalOutput)
                    foreach (var library in file.Libraries) musicFiles.Add((library, row.Path));
            }

            await db.SaveChangesAsync(cancellationToken);
            var reset = await ResetPastTheEndAsync(db, shortened, session.Now, cancellationToken);
            foreach (var chunk in touched.Chunk(500))
                session.Dirty.UnionWith(await db.CatalogItemFiles.AsNoTracking().Where(l => chunk.Contains(l.LibraryFileId))
                                                .Select(l => l.CatalogItemId).ToListAsync(cancellationToken));
            var revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            _notifier.Publish(revisions, session.ChangedItems);
            foreach (var userId in reset) _userStates?.Bump(userId);
        }

        if (musicFiles.Count > 0)
            await ClassifyMusicFoldersAsync(musicFiles, cancellationToken);
    }

    /// <summary>
    ///     A file probed shorter than before (another cut replaced at the same path) no longer leaves resume points
    ///     past its new end — a position over 100 % in Continue that Resume silently restarted at 0. Positions at or after the new
    ///     end (less a second) restart at 0 in the rows that resume this version: its own (<c>LastFileId</c>), or the item's
    ///     default when none was recorded. Returns the profiles whose state changed (their revisions move after the commit).
    /// </summary>
    private static async Task<HashSet<int>> ResetPastTheEndAsync(MediaServerDbContext db, List<(int FileId, double Duration)> shortened, DateTime now,
                                                                CancellationToken cancellationToken)
    {
        var users = new HashSet<int>();
        foreach (var (fileId, duration) in shortened)
        {
            var limit = duration - 1;
            var rows = db.UserItemStates.Where(s => !s.Completed && s.PositionSeconds > 0 && s.PositionSeconds >= limit
                                                    && (s.LastFileId == fileId
                                                        || (s.LastFileId == null && db.CatalogItems.Any(i => i.Id == s.CatalogItemId && i.DefaultFileId == fileId))));
            users.UnionWith(await rows.Select(s => s.PlayerUserId).Distinct().ToListAsync(cancellationToken));
            await rows.ExecuteUpdateAsync(u => u.SetProperty(s => s.PositionSeconds, 0.0).SetProperty(s => s.UpdatedAt, now), cancellationToken);
        }
        return users;
    }

    /// <summary>
    ///     Classifies the disc-root folders of the given (library, audio file path) pairs whose tracks are
    ///     all probed (or failed at least once). Also used by targeted re-classification.
    /// </summary>
    public async Task ClassifyMusicFoldersAsync(IEnumerable<(int LibraryId, string Path)> files, CancellationToken cancellationToken)
    {
        var byLibrary = files.GroupBy(f => f.LibraryId);
        foreach (var group in byLibrary)
        {
            LibraryEntity? library;
            await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
                library = await db.Libraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == group.Key, cancellationToken);
            if (library is not { Kind: LibraryKind.Music }) continue;
            var roots = LibraryFolders.Parse(library.FoldersJson);
            var discRoots = group.Select(g => MusicFolderClassifier.GetDiscRoot(g.Path, roots))
                                 .Select(d => d.TrimEnd('/', '\\')).Distinct(StringComparer.Ordinal).ToList();
            foreach (var discRoot in discRoots)
            {
                // One folder never blocks the others; its files stay marked and it is retried later.
                IReadOnlyList<BoundMusicAlbum> bound;
                try
                {
                    // Cover candidates need the folder's images: listed here, outside the gate.
                    var folderImages = LibraryEnumerator.ListMusicFolderImages(discRoot);
                    bound = await ClassifyDiscRootAsync(library.Id, roots, discRoot, folderImages, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Media server: music folder {Folder} of library {LibraryId} could not be classified; retrying in {Delay}",
                                discRoot, library.Id, _tuning.MusicClassifyRetryDelay);
                    await DeferDiscRootAsync(library.Id, discRoot, Now() + _tuning.MusicClassifyRetryDelay, cancellationToken);
                    continue;
                }
                await UpdateAlbumArtworkAsync(library.Id, bound, cancellationToken);
            }
        }
    }

    /// <summary>
    ///     Hands freshly bound albums to the cover hook (<see cref="IMusicAlbumArtwork"/>) after the gate was released.
    ///     A cover failure never fails or retries the classification.
    /// </summary>
    private async Task UpdateAlbumArtworkAsync(int libraryId, IReadOnlyList<BoundMusicAlbum> bound, CancellationToken cancellationToken)
    {
        if (bound.Count == 0) return;
        try
        {
            await _artwork.AlbumsBoundAsync(libraryId, bound, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Media server: album covers of {Count} album(s) in library {LibraryId} could not be updated", bound.Count, libraryId);
        }
    }

    /// <summary> Classifies the folders of every audio file whose classification is owed and due now. </summary>
    private async Task ClassifyDueMusicAsync(int? libraryId, CancellationToken cancellationToken)
    {
        List<(int LibraryId, string Path)> due;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = Now();
            var query = ClassificationsOwed(db).Where(r => r.DueAt <= now);
            if (libraryId != null)
            {
                var id = libraryId.Value;
                query = query.Where(r => r.LibraryId == id);
            }
            due = (await query.Select(r => new { r.LibraryId, r.Path }).ToListAsync(cancellationToken))
                  .Select(r => (r.LibraryId, r.Path)).ToList();
        }
        if (due.Count > 0) await ClassifyMusicFoldersAsync(due, cancellationToken);
    }

    /// <summary> Present, in-library audio files of music libraries whose folder classification is owed. </summary>
    private static IQueryable<OwedClassification> ClassificationsOwed(MediaServerDbContext db)
        => from file in db.LibraryFiles.AsNoTracking()
           join member in db.LibraryFileMembers on file.Id equals member.LibraryFileId
           join library in db.Libraries on member.LibraryId equals library.Id
           where file.MusicClassifyDueAt != null && file.MissingSince == null && !file.IsExternalOutput
                 && file.Kind == LibraryFileKind.Audio && library.Kind == LibraryKind.Music
           select new OwedClassification { LibraryId = member.LibraryId, Path = file.Path, DueAt = file.MusicClassifyDueAt!.Value };

    /// <summary> One owed classification (a member-init shape, so EF can keep composing on it). </summary>
    private sealed class OwedClassification
    {
        public int LibraryId { get; init; }

        public string Path { get; init; } = "";

        public DateTime DueAt { get; init; }
    }

    /// <summary> Pushes the owed classification of every marked file under <paramref name="discRoot"/> to <paramref name="dueAt"/>. </summary>
    private async Task DeferDiscRootAsync(int libraryId, string discRoot, DateTime dueAt, CancellationToken cancellationToken)
    {
        try
        {
            using var _ = await _gate.EnterAsync(cancellationToken);
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var (low, high) = DirectoryRange(discRoot);
            await db.LibraryFiles
                .Where(f => f.MusicClassifyDueAt != null
                            && (f.Directory == discRoot || string.Compare(f.Directory, low) >= 0 && string.Compare(f.Directory, high) < 0)
                            && db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id && m.LibraryId == libraryId))
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.MusicClassifyDueAt, dueAt), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The marks stay due; the next probe run tries again.
            Log.Warning(ex, "Media server: could not reschedule the classification of music folder {Folder}", discRoot);
        }
    }

    /// <summary> Bounds of the directories at or below <paramref name="folder"/> for an ordinal range query. </summary>
    private static (string Low, string High) DirectoryRange(string folder)
    {
        var separator = LibraryPaths.IsWindowsStyle(folder) ? '\\' : '/';
        return (folder + separator, folder + (char)(separator + 1));
    }

    /// <summary> One audio file of a disc root as the music classifier sees it (<see cref="LoadDiscRootAsync"/>). </summary>
    /// <param name="Id"> File id. </param>
    /// <param name="Path"> Absolute path. </param>
    /// <param name="MusicTagsJson"> Stored tags. </param>
    /// <param name="DurationSeconds"> Probed duration. </param>
    /// <param name="ProbedAt"> Last successful probe (<see langword="null"/> = never: no tags to trust). </param>
    /// <param name="NextProbeAt"> Pending probe. </param>
    /// <param name="ProbeAttempts"> Failed attempts since the last success. </param>
    public sealed record DiscRootFile(int Id, string Path, string? MusicTagsJson, double? DurationSeconds, DateTime? ProbedAt,
                                      DateTime? NextProbeAt, int ProbeAttempts);

    /// <summary>
    ///     The present, in-library audio files of one disc root of <paramref name="libraryId"/> (read only; the same set the
    ///     classifier binds). Shared with the Catalog area's cover sweep, which re-runs the pure classification without
    ///     writing.
    /// </summary>
    /// <param name="db"> An open context. </param>
    /// <param name="libraryId"> The music library. </param>
    /// <param name="roots"> Its folders. </param>
    /// <param name="discRoot"> The disc root (no trailing separator). </param>
    /// <param name="cancellationToken"> Cancels the query. </param>
    public static async Task<IReadOnlyList<DiscRootFile>> LoadDiscRootAsync(MediaServerDbContext db, int libraryId, IReadOnlyList<string> roots,
                                                                             string discRoot, CancellationToken cancellationToken)
    {
        var (low, high) = DirectoryRange(discRoot);
        var files = await (from file in db.LibraryFiles
                           join member in db.LibraryFileMembers on file.Id equals member.LibraryFileId
                           where member.LibraryId == libraryId && file.Kind == LibraryFileKind.Audio && file.MissingSince == null
                                 && !file.IsExternalOutput
                                 && (file.Directory == discRoot || string.Compare(file.Directory, low) >= 0 && string.Compare(file.Directory, high) < 0)
                           select new DiscRootFile(file.Id, file.Path, file.MusicTagsJson, file.DurationSeconds, file.ProbedAt, file.NextProbeAt, file.ProbeAttempts))
                          .AsNoTracking().ToListAsync(cancellationToken);
        return files.Where(f => string.Equals(MusicFolderClassifier.GetDiscRoot(f.Path, roots).TrimEnd('/', '\\'), discRoot, StringComparison.Ordinal)).ToList();
    }

    /// <summary> Whether a track of the folder still waits for its first probe (the folder is not classified yet). </summary>
    /// <param name="files"> <see cref="LoadDiscRootAsync"/>. </param>
    public static bool AwaitsFirstProbe(IReadOnlyList<DiscRootFile> files) => files.Any(f => f.NextProbeAt != null && f.ProbeAttempts == 0);

    /// <summary> Classifier inputs: probed files only (a file that never probed has no tags to trust). </summary>
    /// <param name="files"> <see cref="LoadDiscRootAsync"/>. </param>
    public static List<MusicTrackInput> ClassifierInputs(IReadOnlyList<DiscRootFile> files)
        => files.Where(f => f.ProbedAt != null)
                .Select(f => new MusicTrackInput(f.Path, StoredJson.DeserializeTags(f.MusicTagsJson), f.DurationSeconds)).ToList();

    private async Task<IReadOnlyList<BoundMusicAlbum>> ClassifyDiscRootAsync(int libraryId, IReadOnlyList<string> roots, string discRoot,
                                                                            IReadOnlyList<string> folderImages, CancellationToken cancellationToken)
    {
        using var _ = await _gate.EnterAsync(cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var mine = await LoadDiscRootAsync(db, libraryId, roots, discRoot, cancellationToken);
        if (mine.Count == 0) return [];
        var ids = mine.Select(f => f.Id).ToList();

        // Wait until every track had its first probe (failed ones count as attempted). The probe that completes
        // the folder triggers it again; the marks are only looked at again after a short delay meanwhile.
        if (AwaitsFirstProbe(mine))
        {
            var notBefore = Now() + _tuning.MusicClassifyNotReadyDelay;
            await db.LibraryFiles.Where(f => ids.Contains(f.Id) && f.MusicClassifyDueAt != null && f.MusicClassifyDueAt < notBefore)
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.MusicClassifyDueAt, notBefore), cancellationToken);
            return [];
        }

        var inputs = ClassifierInputs(mine);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = new CatalogWriteSession(db, Now());
        IReadOnlyList<BoundMusicAlbum> bound = [];
        if (inputs.Count > 0)
        {
            var classification = MusicFolderClassifier.ClassifyMusicFolder(discRoot, inputs, roots, folderImages);
            bound = await _writer.BindMusicFolderAsync(session, classification, mine.ToDictionary(f => f.Path, f => f.Id, StringComparer.Ordinal), cancellationToken);
            session.ChangedLibraries.Add(libraryId);
        }
        // Owed no more — in the same transaction as the binding, so an interruption leaves the folder marked.
        foreach (var chunk in ids.Chunk(500))
            await db.LibraryFiles.Where(f => chunk.Contains(f.Id) && f.MusicClassifyDueAt != null)
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.MusicClassifyDueAt, (DateTime?)null), cancellationToken);
        var revisions = inputs.Count > 0 ? await session.CommitAsync(cancellationToken) : new Dictionary<int, long>();
        await tx.CommitAsync(cancellationToken);
        _notifier.Publish(revisions, session.ChangedItems);
        return bound;
    }

    private async Task RefreshProbingFlagsAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var libraries = await db.Libraries.AsNoTracking().Select(l => l.Id).ToListAsync(cancellationToken);
        foreach (var id in libraries)
            _status.SetProbing(id, await CountPendingAsync(db, id, cancellationToken) > 0, Now());
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
