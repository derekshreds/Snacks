using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;
using LibraryEntity = Snacks.MediaServer.Data.Library;

namespace Snacks.MediaServer.Library;

/// <summary> What an administrator submits to create or edit a library. </summary>
/// <param name="Name"> Display name (1–128 characters). </param>
/// <param name="Kind"> Video or music (fixed after creation). </param>
/// <param name="Folders"> Absolute root folders (1–32), inside the transcoder's allowed paths. </param>
/// <param name="ScanIntervalMinutes"> Minutes between scheduled scans; 0 = manual; <see langword="null"/> = the settings default. </param>
/// <param name="TrickplayEnabled"> Idle trickplay backfill. </param>
public sealed record LibraryDraft(string Name, LibraryKind Kind, IReadOnlyList<string> Folders, int? ScanIntervalMinutes = null, bool TrickplayEnabled = false);

/// <summary> A library as the admin API shows it. </summary>
public sealed record LibraryInfo
{
    /// <summary> Id. </summary>
    public required int Id { get; init; }

    /// <summary> Name. </summary>
    public required string Name { get; init; }

    /// <summary> Kind. </summary>
    public required LibraryKind Kind { get; init; }

    /// <summary> Root folders. </summary>
    public required IReadOnlyList<string> Folders { get; init; }

    /// <summary> Scan interval (0 = manual). </summary>
    public int ScanIntervalMinutes { get; init; }

    /// <summary> Idle trickplay backfill. </summary>
    public bool TrickplayEnabled { get; init; }

    /// <summary> Creation time. </summary>
    public DateTime CreatedAt { get; init; }

    /// <summary> Start of the last scan. </summary>
    public DateTime? LastScanStartedAt { get; init; }

    /// <summary> End of the last scan. </summary>
    public DateTime? LastScanCompletedAt { get; init; }

    /// <summary> Last scan error. </summary>
    public string? LastScanError { get; init; }

    /// <summary> Last scan warning. </summary>
    public string? LastScanWarning { get; init; }

    /// <summary> Change revision (<c>library.changed</c>). </summary>
    public long Revision { get; init; }
}

/// <summary> Outcome of a create/update: the library, or validation errors (→ <c>400 bad_request</c>). </summary>
/// <param name="Library"> The saved library. </param>
/// <param name="Errors"> Validation errors. </param>
public sealed record LibraryOperationResult(LibraryInfo? Library, IReadOnlyList<string> Errors)
{
    /// <summary> Whether it was saved. </summary>
    public bool Succeeded => Library != null && Errors.Count == 0;

    /// <summary> Non-blocking findings of a successful save (e.g. folders shared with another library). </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
///     What a library holds right now: available catalog items by type (through <c>CatalogItemLibrary</c>, so
///     only items with an available file in this library), its files, and failed probes. Feeds the admin page
///     and the player API's <c>/libraries</c> <c>itemCounts</c>.
/// </summary>
public sealed record LibraryCounts
{
    /// <summary> Available movies. </summary>
    public int Movies { get; init; }

    /// <summary> Available shows. </summary>
    public int Shows { get; init; }

    /// <summary> Available seasons. </summary>
    public int Seasons { get; init; }

    /// <summary> Available episodes. </summary>
    public int Episodes { get; init; }

    /// <summary> Available artists (album artists; performers credited only on tracks are not counted). </summary>
    public int Artists { get; init; }

    /// <summary> Available albums. </summary>
    public int Albums { get; init; }

    /// <summary> Available tracks. </summary>
    public int Tracks { get; init; }

    /// <summary> Files present on disk. </summary>
    public int Files { get; init; }

    /// <summary> Files marked missing (purged after the grace period). </summary>
    public int MissingFiles { get; init; }

    /// <summary> Present files whose last probe failed (retried with backoff). </summary>
    public int ProbeErrors { get; init; }
}

/// <summary> A present file whose last probe failed. </summary>
/// <param name="FileId"> <c>LibraryFile.Id</c>. </param>
/// <param name="Path"> Absolute path. </param>
/// <param name="Error"> The probe error. </param>
/// <param name="Attempts"> Consecutive failed attempts. </param>
/// <param name="NextAttemptAt"> UTC time of the next automatic retry. </param>
public sealed record LibraryProbeError(int FileId, string Path, string Error, int Attempts, DateTime? NextAttemptAt);

/// <summary>
///     Library CRUD and status for the admin API and <c>/libraries</c>. Folders are validated
///     with the transcoder's path rules (<see cref="FileService.IsPathAllowed"/>: the uploads root in
///     container mode, anything in desktop mode); create/update queue a scan. Deleting a library cascades
///     its memberships; files left in no library become unavailable and are purged after the grace period,
///     while catalog items and user state stay until purge rules allow.
/// </summary>
public sealed class MediaLibraryService
{
    /// <summary> Maximum folders per library. </summary>
    public const int MaxFolders = 32;

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly LibraryScanService _scans;
    private readonly LibraryStatusService _status;
    private readonly LibraryChangeNotifier _notifier;
    private readonly MediaServerSettingsStore _settings;
    private readonly FileService _files;
    private readonly TimeProvider _time;

    /// <summary> Creates the service. </summary>
    public MediaLibraryService(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, LibraryScanService scans,
                               LibraryStatusService status, LibraryChangeNotifier notifier, MediaServerSettingsStore settings,
                               FileService files, TimeProvider time)
    {
        _contextFactory = contextFactory;
        _gate           = gate;
        _scans          = scans;
        _status         = status;
        _notifier       = notifier;
        _settings       = settings;
        _files          = files;
        _time           = time;
    }

    /// <summary> All libraries, by name. </summary>
    public async Task<IReadOnlyList<LibraryInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Libraries.AsNoTracking().OrderBy(l => l.Name).ToListAsync(cancellationToken);
        return rows.Select(ToInfo).ToList();
    }

    /// <summary> One library, or <see langword="null"/>. </summary>
    public async Task<LibraryInfo?> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.Libraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, cancellationToken);
        return row == null ? null : ToInfo(row);
    }

    /// <summary> Validates and creates a library, then queues its first scan. </summary>
    public async Task<LibraryOperationResult> CreateAsync(LibraryDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var (folders, errors) = Validate(draft);
        if (errors.Count > 0) return new LibraryOperationResult(null, errors);

        LibraryEntity row;
        IReadOnlyList<string> warnings;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            row = new LibraryEntity
            {
                Name                = draft.Name.Trim(),
                Kind                = draft.Kind,
                FoldersJson         = LibraryFolders.Serialize(folders),
                ScanIntervalMinutes = draft.ScanIntervalMinutes ?? _settings.Current.DefaultScanIntervalMinutes,
                TrickplayEnabled    = draft.TrickplayEnabled,
                CreatedAt           = _time.GetUtcNow().UtcDateTime,
            };
            warnings = await OverlapWarningsAsync(db, null, folders, cancellationToken);
            db.Libraries.Add(row);
            await db.SaveChangesAsync(cancellationToken);
        }
        _scans.RequestScan(row.Id);
        return new LibraryOperationResult(ToInfo(row), []) { Warnings = warnings };
    }

    /// <summary> Validates and updates a library (its kind cannot change); queues a scan when folders changed. </summary>
    public async Task<LibraryOperationResult> UpdateAsync(int id, LibraryDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var (folders, errors) = Validate(draft);
        LibraryEntity? row;
        bool foldersChanged;
        IReadOnlyList<string> warnings;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            row = await db.Libraries.FirstOrDefaultAsync(l => l.Id == id, cancellationToken);
            if (row == null) return new LibraryOperationResult(null, ["Library not found."]);
            if (row.Kind != draft.Kind) errors.Add("A library's kind cannot be changed; create a new library instead.");
            if (errors.Count > 0) return new LibraryOperationResult(null, errors);

            var json = LibraryFolders.Serialize(folders);
            foldersChanged = json != row.FoldersJson;
            row.Name                = draft.Name.Trim();
            row.FoldersJson         = json;
            row.ScanIntervalMinutes = draft.ScanIntervalMinutes ?? row.ScanIntervalMinutes;
            row.TrickplayEnabled    = draft.TrickplayEnabled;
            warnings = await OverlapWarningsAsync(db, id, folders, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        if (foldersChanged) _scans.RequestScan(id);
        return new LibraryOperationResult(ToInfo(row), []) { Warnings = warnings };
    }

    /// <summary>
    ///     Deletes a library. Its file memberships and item availability rows cascade; files left in no
    ///     library are marked unavailable (purged after the grace period); affected items are refreshed.
    /// </summary>
    /// <returns> <see langword="false"/> when no such library exists. </returns>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            if (!await db.Libraries.AnyAsync(l => l.Id == id, cancellationToken)) return false;
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var session = new CatalogWriteSession(db, _time.GetUtcNow().UtcDateTime);

            var fileIds = await db.LibraryFileMembers.AsNoTracking().Where(m => m.LibraryId == id).Select(m => m.LibraryFileId).ToListAsync(cancellationToken);
            await LibraryScanner.MarkLinkedDirtyAsync(session, fileIds, cancellationToken);
            var otherLibraries = await db.LibraryFileMembers.AsNoTracking().Where(m => m.LibraryId != id && fileIds.Contains(m.LibraryFileId))
                                         .Select(m => m.LibraryId).Distinct().ToListAsync(cancellationToken);
            await db.Libraries.Where(l => l.Id == id).ExecuteDeleteAsync(cancellationToken);
            foreach (var chunk in fileIds.Chunk(500))
                await db.LibraryFiles.Where(f => chunk.Contains(f.Id) && f.MissingSince == null && !db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id))
                        .ExecuteUpdateAsync(u => u.SetProperty(f => f.MissingSince, session.Now), cancellationToken);
            foreach (var other in otherLibraries) session.ChangedLibraries.Add(other);
            var revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            _notifier.Publish(revisions, session.ChangedItems);
        }
        _status.Remove(id);
        return true;
    }

    /// <summary>
    ///     A library's status: the in-memory activity (<see cref="LibraryStatusService"/>) plus database counts
    ///     (<see cref="LibraryStatus.ProbePending"/>, <see cref="LibraryStatus.ItemsFound"/>, <see cref="LibraryStatus.ItemsMatched"/>).
    ///     <see langword="null"/> when the library does not exist.
    /// </summary>
    public async Task<LibraryStatus?> GetStatusAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Libraries.AnyAsync(l => l.Id == id, cancellationToken)) return null;
        var pending = await LibraryProbeService.CountPendingAsync(db, id, cancellationToken);
        var roots = from link in db.CatalogItemLibraries
                    join item in db.CatalogItems on link.CatalogItemId equals item.Id
                    where link.LibraryId == id && item.IdentityKey != null
                          && (item.Type == CatalogItemType.Movie || item.Type == CatalogItemType.Show || item.Type == CatalogItemType.Album)
                    select item;
        var found   = await roots.CountAsync(cancellationToken);
        var matched = await roots.CountAsync(i => i.MatchState == MatchState.Matched || i.MatchState == MatchState.Manual, cancellationToken);
        var status  = _status.Get(id);
        return status with
        {
            State        = status.State == LibraryActivity.Idle && pending > 0 ? LibraryActivity.Probing : status.State,
            ProbePending = pending,
            ItemsFound   = found,
            ItemsMatched = matched,
        };
    }

    /// <summary>
    ///     Contents of every library (<see cref="LibraryCounts"/>) in two grouped queries — no per-library
    ///     round trips. Libraries without content are absent from the result.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, LibraryCounts>> GetCountsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var items = await (from link in db.CatalogItemLibraries
                           join item in db.CatalogItems on link.CatalogItemId equals item.Id
                           group item by new { link.LibraryId, item.Type } into g
                           select new { g.Key.LibraryId, g.Key.Type, Count = g.Count() })
                          .ToListAsync(cancellationToken);
        var files = await (from member in db.LibraryFileMembers
                           join file in db.LibraryFiles on member.LibraryFileId equals file.Id
                           group file by new { member.LibraryId, Missing = file.MissingSince != null, Failed = file.ProbeError != null } into g
                           select new { g.Key.LibraryId, g.Key.Missing, g.Key.Failed, Count = g.Count() })
                          .ToListAsync(cancellationToken);

        var ids = items.Select(i => i.LibraryId).Concat(files.Select(f => f.LibraryId)).Distinct();
        return ids.ToDictionary(id => id, id =>
        {
            int Items(CatalogItemType type) => items.Where(i => i.LibraryId == id && i.Type == type).Sum(i => i.Count);
            var mine = files.Where(f => f.LibraryId == id).ToList();
            return new LibraryCounts
            {
                Movies       = Items(CatalogItemType.Movie),
                Shows        = Items(CatalogItemType.Show),
                Seasons      = Items(CatalogItemType.Season),
                Episodes     = Items(CatalogItemType.Episode),
                Artists      = Items(CatalogItemType.Artist),
                Albums       = Items(CatalogItemType.Album),
                Tracks       = Items(CatalogItemType.Track),
                Files        = mine.Where(f => !f.Missing).Sum(f => f.Count),
                MissingFiles = mine.Where(f => f.Missing).Sum(f => f.Count),
                ProbeErrors  = mine.Where(f => !f.Missing && f.Failed).Sum(f => f.Count),
            };
        });
    }

    /// <summary> The first <paramref name="take"/> present files of a library whose last probe failed, by path. </summary>
    public async Task<IReadOnlyList<LibraryProbeError>> GetProbeErrorsAsync(int libraryId, int take = 5, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (from member in db.LibraryFileMembers
                          join file in db.LibraryFiles on member.LibraryFileId equals file.Id
                          where member.LibraryId == libraryId && file.ProbeError != null && file.MissingSince == null
                          orderby file.Path
                          select new { file.Id, file.Path, file.ProbeError, file.ProbeAttempts, file.NextProbeAt })
                         .AsNoTracking().Take(Math.Clamp(take, 1, 100)).ToListAsync(cancellationToken);
        return rows.Select(r => new LibraryProbeError(r.Id, r.Path, r.ProbeError!, r.ProbeAttempts, r.NextProbeAt)).ToList();
    }

    /// <summary>
    ///     Warnings for <paramref name="folders"/> that repeat, contain or lie inside a folder of another library.
    ///     Overlap is allowed (each library indexes the shared files; deleting one library keeps them in the
    ///     other), but usually a mistake, so it is reported rather than refused.
    /// </summary>
    /// <param name="others"> The other libraries (name, folders). </param>
    /// <param name="folders"> Folders of the library being checked. </param>
    public static IReadOnlyList<string> OverlapWarnings(IEnumerable<(string Name, IReadOnlyList<string> Folders)> others, IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(others);
        ArgumentNullException.ThrowIfNull(folders);
        var warnings = new List<string>();
        foreach (var (name, theirs) in others)
            foreach (var their in theirs)
                foreach (var mine in folders.Where(mine => LibraryFolders.Contains(their, mine) || LibraryFolders.Contains(mine, their)))
                    warnings.Add($"'{Shorten(mine)}' overlaps '{Shorten(their)}' of the library '{name}'; files under both appear in both libraries.");
        return warnings.Distinct(StringComparer.Ordinal).ToList();
    }

    private static async Task<IReadOnlyList<string>> OverlapWarningsAsync(MediaServerDbContext db, int? excludeId, IReadOnlyList<string> folders,
                                                                          CancellationToken cancellationToken)
    {
        var others = await db.Libraries.AsNoTracking().Where(l => excludeId == null || l.Id != excludeId)
                             .Select(l => new { l.Name, l.FoldersJson }).ToListAsync(cancellationToken);
        return OverlapWarnings(others.Select(o => (o.Name, LibraryFolders.Parse(o.FoldersJson))), folders);
    }

    /// <summary>
    ///     Validates a draft: name 1–128 characters; 1–<see cref="MaxFolders"/> absolute folders that exist,
    ///     pass <see cref="FileService.IsPathAllowed"/>, and do not repeat or nest inside each other; interval 0
    ///     or 5–10080 minutes. Returns the normalized folders (full path, no trailing separator).
    /// </summary>
    public (List<string> Folders, List<string> Errors) Validate(LibraryDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var errors = new List<string>();
        var name = draft.Name?.Trim() ?? "";
        if (name.Length is 0 or > 128) errors.Add("Name must be between 1 and 128 characters.");
        if (!Enum.IsDefined(draft.Kind)) errors.Add("Kind must be video or music.");
        if (draft.ScanIntervalMinutes is { } interval && interval != 0 && (interval < 5 || interval > 10_080))
            errors.Add("Scan interval must be 0 (manual) or between 5 and 10080 minutes.");

        var folders = new List<string>();
        var input = draft.Folders ?? [];
        if (input.Count == 0) errors.Add("Add at least one folder.");
        if (input.Count > MaxFolders) errors.Add($"A library can have at most {MaxFolders} folders.");
        foreach (var raw in input.Take(MaxFolders))
        {
            var value = raw?.Trim() ?? "";
            if (value.Length is 0 or > 1024 || value.Any(char.IsControl) || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                errors.Add($"'{Shorten(value)}' is not a valid folder path.");
                continue;
            }
            if (!Path.IsPathFullyQualified(value))
            {
                errors.Add($"'{Shorten(value)}' must be an absolute path.");
                continue;
            }
            string full;
            try { full = Path.GetFullPath(value); }
            catch (Exception) { errors.Add($"'{Shorten(value)}' is not a valid folder path."); continue; }
            var trimmed = full.Length > Path.GetPathRoot(full)!.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
            if (!_files.IsPathAllowed(trimmed))
            {
                errors.Add($"'{Shorten(trimmed)}' is outside the folders this server may read.");
                continue;
            }
            if (!Directory.Exists(trimmed))
            {
                errors.Add($"'{Shorten(trimmed)}' does not exist.");
                continue;
            }
            if (folders.Any(f => LibraryFolders.Contains(f, trimmed) || LibraryFolders.Contains(trimmed, f)))
            {
                errors.Add($"'{Shorten(trimmed)}' repeats or overlaps another folder of this library.");
                continue;
            }
            folders.Add(trimmed);
        }
        return (folders, errors);
    }

    private static string Shorten(string value) => value.Length <= 120 ? value : value[..117] + "...";

    private static LibraryInfo ToInfo(LibraryEntity row) => new()
    {
        Id                  = row.Id,
        Name                = row.Name,
        Kind                = row.Kind,
        Folders             = LibraryFolders.Parse(row.FoldersJson),
        ScanIntervalMinutes = row.ScanIntervalMinutes,
        TrickplayEnabled    = row.TrickplayEnabled,
        CreatedAt           = row.CreatedAt,
        LastScanStartedAt   = row.LastScanStartedAt,
        LastScanCompletedAt = row.LastScanCompletedAt,
        LastScanError       = row.LastScanError,
        LastScanWarning     = row.LastScanWarning,
        Revision            = row.Revision,
    };
}
