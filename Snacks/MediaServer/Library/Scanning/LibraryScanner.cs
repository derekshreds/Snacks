using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Probing;
using Snacks.Services;
using LibraryEntity = Snacks.MediaServer.Data.Library;

namespace Snacks.MediaServer.Library.Scanning;

/// <summary>
///     Phase 1 of a library scan:
///     <list type="number">
///         <item><b>Outside the write gate</b>: enumerate the folders; load the known files once
///         (<c>PathKey → Id, Size, Mtime, MissingSince, Fingerprint</c>); re-check young files after
///         <see cref="LibraryScanTuning.StabilityRecheckDelay"/> (still changing → deferred to a targeted
///         rescan); fingerprint new and changed files; probe a new file only when rebind rule (2) needs its
///         duration.</item>
///         <item><b>Under <see cref="LibraryMutationGate"/></b>: reload the known files (fresh), build the
///         transition plan — unchanged files cost nothing — apply the missing-file guard, then write only
///         transitions in batches (one context + transaction per batch): rebinds in place (rule 1b fingerprint
///         anywhere in the library, rule 2 same directory + base name + |Δduration| ≤ 2 s + same kind), content
///         changes (re-probe queued; bindings kept), returns, sidecar changes, missing marks, membership
///         removals for paths outside the folders, and inserts. New main video files are path-classified and
///         bound immediately, so they are browsable before probing; music binds after probing
///         (<see cref="LibraryProbeService"/>). Each batch refreshes the affected rollups, bumps
///         <c>Library.Revision</c> and publishes a <see cref="LibraryChange"/>.</item>
///         <item>Full scans then purge (grace <c>MissingFileGraceDays</c>) and record the scan times and
///         warnings in the library row (<c>LastScan*</c>, the scheduler's clock). Targeted rescans report
///         through <see cref="LibraryStatusService"/> only.</item>
///     </list>
///     One scan per library at a time (per-library lock); a no-change full rescan writes only the library's
///     scan bookkeeping row, a no-change targeted rescan writes nothing.
/// </summary>
public sealed class LibraryScanner
{
    /// <summary> Phrase every missing-file-guard warning contains (the admin page offers "Scan anyway" for it). </summary>
    public const string MissingGuardMarker = "missing-file guard";

    /// <summary> Separator of the warnings stored in <c>Library.LastScanWarning</c>. </summary>
    public const string WarningSeparator = "\n";

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly MediaFileActivity _activity;
    private readonly IMediaProbe _probe;
    private readonly CatalogWriter _writer;
    private readonly LibraryStatusService _status;
    private readonly LibraryChangeNotifier _notifier;
    private readonly MediaServerSettingsStore _settings;
    private readonly FileService _files;
    private readonly LibraryScanTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _libraryLocks = new();

    /// <summary> Creates the scanner. </summary>
    public LibraryScanner(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, IMediaProbe probe,
                          CatalogWriter writer, LibraryStatusService status, LibraryChangeNotifier notifier,
                          MediaServerSettingsStore settings, FileService files, LibraryScanTuning tuning, TimeProvider time, MediaFileActivity activity)
    {
        _contextFactory = contextFactory;
        _gate           = gate;
        _activity       = activity;
        _probe          = probe;
        _writer         = writer;
        _status         = status;
        _notifier       = notifier;
        _settings       = settings;
        _files          = files;
        _tuning         = tuning;
        _time           = time;
    }

    /// <summary> Scans a library (or, with <see cref="LibraryScanOptions.Folder"/>, one folder of it). </summary>
    /// <param name="libraryId"> The library. </param>
    /// <param name="options"> Scan options. </param>
    /// <param name="cancellationToken"> Cancels the scan between batches (committed batches stay). </param>
    public async Task<LibraryScanResult> ScanAsync(int libraryId, LibraryScanOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new LibraryScanOptions();
        var libraryLock = _libraryLocks.GetOrAdd(libraryId, _ => new SemaphoreSlim(1, 1));
        await libraryLock.WaitAsync(cancellationToken);
        try
        {
            return await RunAsync(libraryId, options, cancellationToken);
        }
        finally
        {
            libraryLock.Release();
        }
    }

    /******************************************************************
     *  Scan pipeline
     ******************************************************************/

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private async Task<LibraryScanResult> RunAsync(int libraryId, LibraryScanOptions options, CancellationToken cancellationToken)
    {
        LibraryEntity? library;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            library = await db.Libraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, cancellationToken);
        if (library == null)
            return new LibraryScanResult { LibraryId = libraryId, Error = "library not found" };

        var startedAt = Now();
        var roots     = LibraryFolders.Parse(library.FoldersJson);
        var scope     = options.Folder;
        var warnings  = new List<string>();
        var counts    = new Counter();
        if (scope != null && LibraryFolders.RootOf(roots, scope) == null)
            return new LibraryScanResult { LibraryId = libraryId, Error = "folder is not inside the library" };

        _status.ScanStarted(libraryId, startedAt, scope);
        try
        {
            var result = await ScanCoreAsync(library, roots, scope, options, startedAt, warnings, counts, cancellationToken);
            _status.ScanFinished(libraryId, Now(), result.Counts, result.Warnings, result.Error);
            _status.SetProbing(libraryId, result.ProbesPending, Now());
            return result;
        }
        catch (OperationCanceledException)
        {
            _status.ScanFinished(libraryId, Now(), counts.Snapshot(), warnings, "scan canceled");
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Media server: scan of library {LibraryId} failed", libraryId);
            if (scope == null) await RecordScanAsync(libraryId, startedAt, warnings, ex.Message, completed: true, CancellationToken.None);
            _status.ScanFinished(libraryId, Now(), counts.Snapshot(), warnings, ex.Message);
            return new LibraryScanResult { LibraryId = libraryId, Counts = counts.Snapshot(), Warnings = warnings, Error = ex.Message };
        }
    }

    private async Task<LibraryScanResult> ScanCoreAsync(LibraryEntity library, IReadOnlyList<string> roots, string? scope, LibraryScanOptions options,
                                                        DateTime startedAt, List<string> warnings, Counter counts, CancellationToken cancellationToken)
    {
        var libraryId = library.Id;

        // 1. Enumerate (file system only).
        using var writes = _activity.BeginScan();
        var walkRoots = scope != null ? new[] { scope } : roots;
        var enumeration = await Task.Run(() => LibraryEnumerator.Enumerate(walkRoots, library.Kind, _files.IsPathAllowed, cancellationToken), cancellationToken);
        if (scope != null && enumeration.UnavailableRoots.Any(r => r.Root == scope) && !Directory.Exists(scope))
        {
            // A targeted rescan of a folder that is gone: its files vanish, unless its library root is
            // unreachable too (absent or empty — checked in constant time, never by walking the root).
            var root = LibraryFolders.RootOf(roots, scope)!;
            if (LibraryEnumerator.IsReachable(root)) enumeration.UnavailableRoots.RemoveAll(r => r.Root == scope);
        }
        foreach (var (root, reason) in enumeration.UnavailableRoots)
            warnings.Add($"'{root}': {reason}; files under it were not marked missing.");
        foreach (var (folder, error) in enumeration.FailedFolders.Take(20))
            warnings.Add($"'{folder}' could not be read ({error}); files under it were not marked missing.");
        counts.Seen = enumeration.Files.Count;

        // 2. Pre-work outside the gate: stability, fingerprints, rule-(2) durations.
        var knownA = await LoadKnownAsync(libraryId, cancellationToken);
        var pre = await PrepareAsync(enumeration, knownA, writes, cancellationToken);

        // 3. Plan and apply under the gate.
        bool guardTripped;
        using (await _gate.EnterAsync(cancellationToken))
        {
            var known = await LoadKnownAsync(libraryId, cancellationToken);
            // A replacement may already have committed while we were fingerprinting other files. Ignore
            // both sides of the swap in this snapshot, including a parked source absent from the walk.
            writes.AddTo(pre.DeferredKeys);
            var plan  = await BuildPlanAsync(library, roots, scope, enumeration, pre, known, cancellationToken);
            counts.Deferred = pre.Deferred.Count;
            foreach (var folder in plan.ProtectedEmptyFolders.Take(20))
                warnings.Add($"'{folder}': folder is empty (offline or unmounted?); files under it were not marked missing.");

            // Files leaving with no library left (folders edited or remounted) vanish from players just like
            // missing ones, so they count toward the guard too.
            var leaving   = plan.Missing.Count + plan.LosingLastMembership;
            var available = known.Values.Count(k => k.MissingSince == null);
            var percent   = _settings.Current.MissingFileGuardPercent;
            guardTripped  = !options.IgnoreMissingGuard && leaving > 0 && available > 0
                            && leaving * 100L > (long)percent * available;
            if (guardTripped)
            {
                var message = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{leaving} of {available} available files ({leaving * 100.0 / available:0.#} %) would be marked missing or leave the library, ") +
                              $"more than the {percent} % {MissingGuardMarker} allows; nothing was changed. Check that every library folder is mounted " +
                              "and spelled correctly, then scan again with the guard overridden.";
                warnings.Add(message);
                Log.Warning("Media server: library {LibraryId} scan refused by the missing-file guard: {Message}", libraryId, message);
            }
            else
            {
                await ApplyPlanAsync(library, roots, plan, enumeration, counts, cancellationToken);
                if (scope == null && options.Purge)
                {
                    var purge = await PurgeAsync(libraryId, cancellationToken);
                    counts.Purged = purge.Files;
                    counts.ItemsPurged = purge.Items;
                }
            }

            // The library's LastScan* columns describe the last FULL scan (the scheduler's clock and the
            // admin page's "last scanned"); targeted rescans report through the in-memory status only. A scan the
            // guard refused applied nothing, so it records its start and warning but not a completion: the
            // scheduler retries it after LibraryScanTuning.GuardRetryDelay instead of a whole interval later.
            if (scope == null) await RecordScanAsync(libraryId, startedAt, warnings, null, completed: !guardTripped, cancellationToken);
        }

        bool pending;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
            pending = await LibraryProbeService.CountPendingAsync(db, libraryId, cancellationToken) > 0;

        return new LibraryScanResult
        {
            LibraryId       = libraryId,
            Completed       = true,
            Counts          = counts.Snapshot(),
            Warnings        = warnings,
            GuardTripped    = guardTripped,
            DeferredFolders = pre.Deferred.Select(d => d.Directory).Distinct(StringComparer.Ordinal).ToList(),
            ProbesPending   = pending,
        };
    }

    /******************************************************************
     *  Known files
     ******************************************************************/

    internal sealed record KnownFile(int Id, string Path, string PathKey, string Directory, string FileName, long Size, long Mtime,
                                     DateTime? MissingSince, long? Fingerprint, long SidecarSignature, LibraryFileKind Kind,
                                     double? DurationSeconds, bool IsExternalOutput);

    private async Task<Dictionary<string, KnownFile>> LoadKnownAsync(int libraryId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (from member in db.LibraryFileMembers
                          join file in db.LibraryFiles on member.LibraryFileId equals file.Id
                          where member.LibraryId == libraryId
                          select new KnownFile(file.Id, file.Path, file.PathKey, file.Directory, file.FileName, file.Size, file.Mtime,
                                               file.MissingSince, file.Fingerprint, file.SidecarSignature, file.Kind,
                                               file.DurationSeconds, file.IsExternalOutput))
                         .AsNoTracking().ToListAsync(cancellationToken);
        var known = new Dictionary<string, KnownFile>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows) known[row.PathKey] = row;
        return known;
    }

    /******************************************************************
     *  Pre-work (no gate)
     ******************************************************************/

    private sealed class PreWork
    {
        public HashSet<string> DeferredKeys { get; } = new(StringComparer.Ordinal);
        public List<SeenFile> Deferred { get; } = new();
        public ConcurrentDictionary<string, (long Size, long Mtime, long? Fingerprint)> Fingerprints { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, double?> Durations { get; } = new(StringComparer.Ordinal);
    }

    private async Task<PreWork> PrepareAsync(EnumerationResult enumeration, Dictionary<string, KnownFile> known, MediaFileActivity.Scan writes,
                                             CancellationToken cancellationToken)
    {
        var pre = new PreWork();
        writes.AddTo(pre.DeferredKeys);
        var now = Now().Ticks;
        var young = new List<SeenFile>();
        var work = new List<SeenFile>();
        foreach (var seen in enumeration.Files)
        {
            if (pre.DeferredKeys.Contains(seen.PathKey)) continue;
            known.TryGetValue(seen.PathKey, out var k);
            if (k != null && k.Size == seen.Size && k.Mtime == seen.Mtime) continue;
            if (now - seen.Mtime < _tuning.StabilityAge.Ticks) young.Add(seen);
            else if (k == null && IsQuietSnacksOutput(seen, now)) pre.DeferredKeys.Add(seen.PathKey);
            else work.Add(seen);
        }

        if (young.Count > 0)
        {
            if (_tuning.StabilityRecheckDelay > TimeSpan.Zero)
                await Task.Delay(_tuning.StabilityRecheckDelay, _time, cancellationToken);
            foreach (var seen in young)
            {
                var stat = LibraryEnumerator.Stat(seen.Path);
                if (stat == null || stat.Value.Size != seen.Size || stat.Value.Mtime != seen.Mtime) pre.DeferredKeys.Add(seen.PathKey);
                else if (!known.ContainsKey(seen.PathKey) && IsQuietSnacksOutput(seen, Now().Ticks)) pre.DeferredKeys.Add(seen.PathKey);
                else work.Add(seen);
            }
        }

        // Fingerprints of new and changed files (bounded parallel reads of 128 KiB each).
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            (seen, _) =>
            {
                pre.Fingerprints[seen.PathKey] = (seen.Size, seen.Mtime, FileFingerprint.TryCompute(seen.Path));
                return ValueTask.CompletedTask;
            });

        // Rebind rule (2) needs the new file's duration: probe only new files that have a missing namesake.
        var seenKeys = enumeration.Files.Select(f => f.PathKey).ToHashSet(StringComparer.Ordinal);
        var vacated = known.Values.Where(k => !pre.DeferredKeys.Contains(k.PathKey) && (k.MissingSince != null || !seenKeys.Contains(k.PathKey)) && k.DurationSeconds != null)
                           .Select(k => (Dir: PathKeys.Create(k.Directory), Base: NormalizedBase(k.FileName), k.Kind, k.Fingerprint)).ToList();
        if (vacated.Count > 0)
        {
            var vacatedKeys = vacated.Select(v => (v.Dir, v.Base, v.Kind)).ToHashSet();
            var vacatedPrints = vacated.Where(v => v.Fingerprint != null).Select(v => v.Fingerprint!.Value).ToHashSet();
            var toProbe = work.Where(s => !known.ContainsKey(s.PathKey)
                                          && vacatedKeys.Contains((PathKeys.Create(s.Directory), NormalizedBase(s.FileName), s.Kind))
                                          && !(pre.Fingerprints.TryGetValue(s.PathKey, out var fp) && fp.Fingerprint != null && vacatedPrints.Contains(fp.Fingerprint.Value)))
                              .ToList();
            var parallelism = Math.Clamp(_settings.Current.ProbeParallelism, 1, 16);
            await Parallel.ForEachAsync(toProbe, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                async (seen, ct) =>
                {
                    var outcome = await _probe.ProbeAsync(seen.Path, seen.Kind, ct);
                    pre.Durations[seen.PathKey] = outcome.Facts?.DurationSeconds;
                });
        }
        return pre;

        bool IsQuietSnacksOutput(SeenFile seen, long nowTicks)
            => TranscoderTags.IsSnacksOutput(seen.FileName) && nowTicks - seen.Mtime < _tuning.SnacksOutputQuietAge.Ticks;
    }

    /// <summary> Rebind rule (2) key: normalized base name without transcoder tags. </summary>
    internal static string NormalizedBase(string fileName)
        => TitleNormalizer.Normalize(TranscoderTags.Strip(LibraryPaths.GetFileNameWithoutExtension(fileName)));

    /******************************************************************
     *  Plan (under the gate)
     ******************************************************************/

    private sealed class Plan
    {
        public List<(KnownFile Known, SeenFile Seen, long? Fingerprint)> Rebinds { get; } = new();
        public List<Update> Updates { get; } = new();
        public List<KnownFile> Missing { get; } = new();
        public List<KnownFile> RemoveMembership { get; } = new();
        public List<(SeenFile Seen, int ExistingId)> Attach { get; } = new();
        public List<(SeenFile Seen, long? Fingerprint)> Inserts { get; } = new();

        /// <summary> Available <see cref="RemoveMembership"/> rows that are in no other library (they would become unavailable). </summary>
        public int LosingLastMembership { get; set; }

        /// <summary> Empty folders whose sub-folders held indexed files (an unmounted share?); those files were kept. </summary>
        public SortedSet<string> ProtectedEmptyFolders { get; } = new(StringComparer.Ordinal);
    }

    private sealed record Update(KnownFile Known, SeenFile? Seen, bool ContentChanged, bool Touched, bool Returned, bool PathChanged,
                                 long? Fingerprint, IReadOnlyList<SidecarSubtitle>? Sidecars, long SidecarSignature, bool SidecarsChanged);

    private async Task<Plan> BuildPlanAsync(LibraryEntity library, IReadOnlyList<string> roots, string? scope, EnumerationResult enumeration,
                                            PreWork pre, Dictionary<string, KnownFile> known, CancellationToken cancellationToken)
    {
        var plan = new Plan();
        var sidecarsByDirectory = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<SidecarSubtitle>>>(StringComparer.Ordinal);
        var seen = new Dictionary<string, SeenFile>(StringComparer.Ordinal);
        foreach (var file in enumeration.Files)
            if (pre.DeferredKeys.Contains(file.PathKey)) pre.Deferred.Add(file);
            else seen[file.PathKey] = file;

        var vacated = new List<KnownFile>();
        var outside = new List<KnownFile>();
        // Keyed like paths (case-folded where the OS folds); two folders differing only in case share an entry.
        var emptyFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var empty in enumeration.EmptyFolders) emptyFolders.TryAdd(PathKeys.Create(empty).TrimEnd('/', '\\'), empty);
        foreach (var k in known.Values)
        {
            if (seen.TryGetValue(k.PathKey, out var s))
            {
                var (sidecars, signature) = SidecarsFor(s);
                var sizeOrTimeChanged = s.Size != k.Size || s.Mtime != k.Mtime;
                long? fingerprint = null;
                var contentChanged = false;
                var touched = false;
                if (sizeOrTimeChanged)
                {
                    fingerprint = FingerprintOf(s);
                    if (fingerprint != null && fingerprint == k.Fingerprint && s.Size == k.Size) touched = true;
                    else contentChanged = true;
                }
                var returned = k.MissingSince != null;
                var pathChanged = !string.Equals(s.Path, k.Path, StringComparison.Ordinal);
                var sidecarsChanged = library.Kind == LibraryKind.Video && signature != k.SidecarSignature;
                if (contentChanged || touched || returned || pathChanged || sidecarsChanged)
                    plan.Updates.Add(new Update(k, s, contentChanged, touched, returned, pathChanged, fingerprint, sidecars, signature, sidecarsChanged));
                continue;
            }

            if (pre.DeferredKeys.Contains(k.PathKey)) continue;
            if (k.IsExternalOutput)
            {
                // Attached by OutputProduced outside the folders: checked directly, never enumerated.
                if (scope != null) continue;
                var stat = LibraryEnumerator.Stat(k.Path);
                if (stat != null)
                {
                    var changed = stat.Value.Size != k.Size || stat.Value.Mtime != k.Mtime;
                    var external = new SeenFile(k.Path, k.PathKey, k.Directory, k.FileName, stat.Value.Size, stat.Value.Mtime, k.Kind);
                    long? fp = changed ? FileFingerprint.TryCompute(k.Path) : null;
                    if (changed || k.MissingSince != null)
                        plan.Updates.Add(new Update(k, external, changed && fp != k.Fingerprint, changed && fp == k.Fingerprint,
                                                    k.MissingSince != null, false, fp, null, k.SidecarSignature, false));
                }
                else if (k.MissingSince == null) plan.Missing.Add(k);
                continue;
            }
            if (scope != null && !LibraryFolders.Contains(scope, k.Path))
            {
                if (k.MissingSince != null) vacated.Add(k);   // still a rebind candidate (moves into the folder)
                continue;
            }
            if (scope == null && LibraryFolders.RootOf(roots, k.Path) == null)
            {
                // Outside the (possibly edited) folders: it leaves the library — unless the same content shows up
                // inside them (a mount-path change), which rebinds it in place by rule (1b), keeping its id and
                // this membership. A file still in place inside another holding library's folders has
                // not moved and is never rebound (see HeldInPlaceAsync).
                outside.Add(k);
                continue;
            }
            if (enumeration.IsProtected(k.Path))
            {
                if (k.MissingSince != null) vacated.Add(k);
                continue;
            }
            if (EmptyAncestor(k.Directory) is { } emptyFolder)
            {
                plan.ProtectedEmptyFolders.Add(emptyFolder);
                if (k.MissingSince != null) vacated.Add(k);
                continue;
            }
            vacated.Add(k);
        }

        // New paths: rows that exist outside this library are attached, not inserted.
        var newFiles = seen.Values.Where(s => !known.ContainsKey(s.PathKey)).OrderBy(s => s.Path, StringComparer.Ordinal).ToList();
        var existing = new Dictionary<string, int>(StringComparer.Ordinal);
        HashSet<int> heldInPlace;
        await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            foreach (var chunk in newFiles.Select(f => f.PathKey).Chunk(500))
                foreach (var row in await db.LibraryFiles.AsNoTracking().Where(f => chunk.Contains(f.PathKey))
                                            .Select(f => new { f.PathKey, f.Id }).ToListAsync(cancellationToken))
                    existing[row.PathKey] = row.Id;
            heldInPlace = await HeldInPlaceAsync(db, library.Id, outside, cancellationToken);
        }

        // Rows still in place for another library only leave this one (RemoveMembership below): rebinding them
        // to a copy in this library's folders would move them back and forth between the two libraries' copies
        // on every scan of either.
        var pool = vacated.Concat(outside.Where(k => !heldInPlace.Contains(k.Id))).ToList();
        var consumed = new HashSet<int>();
        var unmatched = new List<SeenFile>();
        foreach (var s in newFiles)
        {
            if (existing.TryGetValue(s.PathKey, out var existingId))
            {
                plan.Attach.Add((s, existingId));
                continue;
            }
            var fingerprint = FingerprintOf(s);
            // Rule (1b): the same content anywhere in the library (move / rename).
            var match = fingerprint == null ? null : pool
                .Where(k => !consumed.Contains(k.Id) && k.Fingerprint == fingerprint && k.Kind == s.Kind)
                .OrderByDescending(k => string.Equals(k.FileName, s.FileName, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(k => string.Equals(PathKeys.Create(k.Directory), PathKeys.Create(s.Directory), StringComparison.Ordinal))
                .ThenBy(k => k.Id)
                .FirstOrDefault();
            if (match != null)
            {
                consumed.Add(match.Id);
                plan.Rebinds.Add((match, s, fingerprint));
            }
            else unmatched.Add(s);
        }

        foreach (var s in unmatched)
        {
            // Rule (2): same directory, same normalized base name, same kind, |Δduration| ≤ tolerance.
            KnownFile? match = null;
            if (pre.Durations.TryGetValue(s.PathKey, out var duration) && duration != null)
            {
                var directory = PathKeys.Create(s.Directory);
                var baseName  = NormalizedBase(s.FileName);
                match = pool.Where(k => !consumed.Contains(k.Id) && k.Kind == s.Kind && k.DurationSeconds != null
                                        && PathKeys.Create(k.Directory) == directory && NormalizedBase(k.FileName) == baseName
                                        && Math.Abs(k.DurationSeconds.Value - duration.Value) <= _tuning.RebindDurationToleranceSeconds)
                            .OrderBy(k => Math.Abs(k.DurationSeconds!.Value - duration.Value)).ThenBy(k => k.Id)
                            .FirstOrDefault();
            }
            if (match != null)
            {
                consumed.Add(match.Id);
                plan.Rebinds.Add((match, s, FingerprintOf(s)));
            }
            else plan.Inserts.Add((s, FingerprintOf(s)));
        }

        plan.Missing.AddRange(vacated.Where(k => !consumed.Contains(k.Id) && k.MissingSince == null));
        plan.RemoveMembership.AddRange(outside.Where(k => !consumed.Contains(k.Id)));
        var stillAvailable = plan.RemoveMembership.Where(k => k.MissingSince == null).Select(k => k.Id).ToList();
        if (stillAvailable.Count > 0)
        {
            var libraryId = library.Id;
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            foreach (var chunk in stillAvailable.Chunk(500))
                plan.LosingLastMembership += await db.LibraryFiles.AsNoTracking()
                    .CountAsync(f => chunk.Contains(f.Id) && !db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id && m.LibraryId != libraryId),
                                cancellationToken);
        }
        return plan;

        // An empty folder above the file's own directory: a share that is no longer mounted lists as an empty
        // directory, and its files are kept (warned about) instead of marked missing. A file directly in an
        // emptied folder (a deleted movie) is not protected.
        string? EmptyAncestor(string directory)
        {
            if (emptyFolders.Count == 0) return null;
            var current = LibraryPaths.GetDirectory(directory);
            while (!string.IsNullOrEmpty(current))
            {
                if (emptyFolders.TryGetValue(PathKeys.Create(current).TrimEnd('/', '\\'), out var folder)) return folder;
                var parent = LibraryPaths.GetDirectory(current);
                if (parent.Length >= current.Length) break;
                current = parent;
            }
            return null;
        }

        long? FingerprintOf(SeenFile s)
            => pre.Fingerprints.TryGetValue(s.PathKey, out var fp) && fp.Size == s.Size && fp.Mtime == s.Mtime
                ? fp.Fingerprint
                : pre.Fingerprints.GetOrAdd(s.PathKey, _ => (s.Size, s.Mtime, FileFingerprint.TryCompute(s.Path))).Fingerprint;

        (IReadOnlyList<SidecarSubtitle>? Sidecars, long Signature) SidecarsFor(SeenFile s)
        {
            if (s.Kind != LibraryFileKind.Video) return (null, 0);
            if (!sidecarsByDirectory.TryGetValue(s.Directory, out var assigned))
            {
                assigned = enumeration.Listings.TryGetValue(s.Directory, out var listing)
                    ? SidecarSubtitles.Assign(listing)
                    : new Dictionary<string, IReadOnlyList<SidecarSubtitle>>();
                sidecarsByDirectory[s.Directory] = assigned;
            }
            var list = assigned.GetValueOrDefault(s.FileName) ?? [];
            return (list, SubtitleStreams.Signature(list));
        }
    }

    /// <summary>
    ///     The <paramref name="outside"/> rows that have not moved: another library that holds the row
    ///     (<c>LibraryFileMembers.LibraryId != libraryId</c>) has a folder containing its current path, and the
    ///     file still exists there. Such a row stays with that library and only leaves this one; the same content
    ///     under this library's folders is a copy (e.g. a share copied and this library repointed), not a move.
    ///     A row in no other library, or whose file is gone from its path (a real remount, even of folders two
    ///     libraries share), stays a rule-(1b) rebind candidate.
    /// </summary>
    /// <param name="db"> An open context (read only). </param>
    /// <param name="libraryId"> The library being scanned. </param>
    /// <param name="outside"> Known rows of this library outside its current folders. </param>
    /// <param name="cancellationToken"> Cancels the queries. </param>
    private static async Task<HashSet<int>> HeldInPlaceAsync(MediaServerDbContext db, int libraryId, IReadOnlyList<KnownFile> outside,
                                                             CancellationToken cancellationToken)
    {
        var held = new HashSet<int>();
        if (outside.Count == 0) return held;

        var holders = new Dictionary<int, List<int>>();
        foreach (var chunk in outside.Select(k => k.Id).Chunk(500))
            foreach (var member in await db.LibraryFileMembers.AsNoTracking()
                                           .Where(m => chunk.Contains(m.LibraryFileId) && m.LibraryId != libraryId)
                                           .Select(m => new { m.LibraryFileId, m.LibraryId }).ToListAsync(cancellationToken))
            {
                if (!holders.TryGetValue(member.LibraryFileId, out var libraries)) holders[member.LibraryFileId] = libraries = new List<int>();
                libraries.Add(member.LibraryId);
            }
        if (holders.Count == 0) return held;

        var holderIds = holders.Values.SelectMany(l => l).Distinct().ToList();
        var folders = (await db.Libraries.AsNoTracking().Where(l => holderIds.Contains(l.Id))
                               .Select(l => new { l.Id, l.FoldersJson }).ToListAsync(cancellationToken))
                      .ToDictionary(l => l.Id, l => LibraryFolders.Parse(l.FoldersJson));

        // The folder test is free; the file is stat'ed only when another holder's folders contain it.
        foreach (var k in outside)
            if (holders.TryGetValue(k.Id, out var libraries)
                && libraries.Any(id => folders.TryGetValue(id, out var roots) && LibraryFolders.RootOf(roots, k.Path) != null)
                && LibraryEnumerator.Stat(k.Path) != null)
                held.Add(k.Id);
        return held;
    }

    /******************************************************************
     *  Apply (under the gate)
     ******************************************************************/

    private async Task ApplyPlanAsync(LibraryEntity library, IReadOnlyList<string> roots, Plan plan, EnumerationResult enumeration,
                                      Counter counts, CancellationToken cancellationToken)
    {
        var options = ClassificationOptions.CreateDefault();
        var size = Math.Max(1, _tuning.BatchSize);

        foreach (var batch in plan.Rebinds.Chunk(size))
            await RunBatchAsync(library.Id, async session =>
            {
                var rows = await LoadRowsAsync(session, batch.Select(b => b.Known.Id));
                foreach (var (known, seen, fingerprint) in batch)
                {
                    if (!rows.TryGetValue(known.Id, out var row)) continue;
                    var stat = LibraryEnumerator.Stat(seen.Path);
                    if (stat == null) continue;
                    row.Path        = seen.Path;
                    row.PathKey     = seen.PathKey;
                    row.Directory   = seen.Directory;
                    row.FileName    = seen.FileName;
                    row.Size        = stat.Value.Size;
                    row.Mtime       = stat.Value.Mtime;
                    row.Fingerprint = fingerprint ?? row.Fingerprint;
                    row.MissingSince = null;
                    QueueProbe(row, session.Now);
                    if (row.Kind == LibraryFileKind.Video)
                    {
                        var classification = VideoPathClassifier.Classify(seen.Path, roots, options);
                        row.Edition = classification.Edition;
                        row.IsStackedPart = classification.IsStackedPart;
                        var (sidecars, signature) = SidecarsFor(enumeration, seen);
                        row.SubtitleStreamsJson = SubtitleStreams.WithSidecars(row.SubtitleStreamsJson, sidecars);
                        row.SidecarSignature = signature;
                    }
                    counts.Rebound++;
                }
                await session.Db.SaveChangesAsync(cancellationToken);
                await MarkLinkedDirtyAsync(session, rows.Keys, cancellationToken);
                // A rebound file that was never cataloged (e.g. renamed from an extra) is bound now.
                foreach (var row in rows.Values.Where(r => r.Kind == LibraryFileKind.Video))
                    if (!await session.Db.CatalogItemFiles.AnyAsync(l => l.LibraryFileId == row.Id, cancellationToken))
                        await _writer.BindVideoAsync(session, library.Id, row.Id, VideoPathClassifier.Classify(row.Path, roots, options), cancellationToken);
            }, cancellationToken);

        foreach (var batch in plan.Updates.Chunk(size))
            await RunBatchAsync(library.Id, async session =>
            {
                var rows = await LoadRowsAsync(session, batch.Select(b => b.Known.Id));
                var availability = new List<int>();
                foreach (var update in batch)
                {
                    if (!rows.TryGetValue(update.Known.Id, out var row) || update.Seen == null) continue;
                    if (update.PathChanged)
                    {
                        row.Path      = update.Seen.Path;
                        row.Directory = update.Seen.Directory;
                        row.FileName  = update.Seen.FileName;
                    }
                    if (update.ContentChanged || update.Touched)
                    {
                        row.Size  = update.Seen.Size;
                        row.Mtime = update.Seen.Mtime;
                    }
                    if (update.ContentChanged)
                    {
                        row.Fingerprint = update.Fingerprint ?? row.Fingerprint;
                        QueueProbe(row, session.Now);
                        counts.Changed++;
                    }
                    if (update.Returned)
                    {
                        row.MissingSince = null;
                        availability.Add(row.Id);
                        counts.Returned++;
                    }
                    if (update.SidecarsChanged)
                    {
                        row.SubtitleStreamsJson = SubtitleStreams.WithSidecars(row.SubtitleStreamsJson, update.Sidecars ?? []);
                        row.SidecarSignature    = update.SidecarSignature;
                    }
                }
                await session.Db.SaveChangesAsync(cancellationToken);
                await MarkLinkedDirtyAsync(session, availability, cancellationToken);
            }, cancellationToken);

        foreach (var batch in plan.Missing.Chunk(size))
            await RunBatchAsync(library.Id, async session =>
            {
                var rows = await LoadRowsAsync(session, batch.Select(k => k.Id));
                var marked = new List<int>();
                foreach (var row in rows.Values)
                {
                    // Re-validate: never mark a file missing that exists right now.
                    if (row.MissingSince != null || File.Exists(row.Path)) continue;
                    row.MissingSince = session.Now;
                    marked.Add(row.Id);
                    counts.Missing++;
                }
                await session.Db.SaveChangesAsync(cancellationToken);
                await MarkLinkedDirtyAsync(session, marked, cancellationToken);
            }, cancellationToken);

        foreach (var batch in plan.RemoveMembership.Chunk(size))
            await RunBatchAsync(library.Id, async session =>
            {
                var ids = batch.Select(k => k.Id).ToList();
                await session.Db.LibraryFileMembers.Where(m => m.LibraryId == library.Id && ids.Contains(m.LibraryFileId)).ExecuteDeleteAsync(cancellationToken);
                // A file left in no library becomes unavailable and is purged after the grace period.
                await session.Db.LibraryFiles.Where(f => ids.Contains(f.Id) && f.MissingSince == null
                                                         && !session.Db.LibraryFileMembers.Any(m => m.LibraryFileId == f.Id))
                             .ExecuteUpdateAsync(u => u.SetProperty(f => f.MissingSince, session.Now), cancellationToken);
                counts.Missing += ids.Count;
                await MarkLinkedDirtyAsync(session, ids, cancellationToken);
            }, cancellationToken);

        foreach (var batch in plan.Attach.Chunk(size))
            await RunBatchAsync(library.Id, async session =>
            {
                var ids = batch.Select(b => b.ExistingId).ToList();
                foreach (var id in ids)
                    if (!await session.Db.LibraryFileMembers.AnyAsync(m => m.LibraryId == library.Id && m.LibraryFileId == id, cancellationToken))
                        session.Db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = library.Id, LibraryFileId = id });
                await session.Db.SaveChangesAsync(cancellationToken);
                await session.Db.LibraryFiles.Where(f => ids.Contains(f.Id) && f.MissingSince != null)
                             .ExecuteUpdateAsync(u => u.SetProperty(f => f.MissingSince, (DateTime?)null), cancellationToken);
                counts.Added += ids.Count;
                await MarkLinkedDirtyAsync(session, ids, cancellationToken);
                foreach (var (seen, id) in batch.Where(b => b.Seen.Kind == LibraryFileKind.Video))
                    if (!await session.Db.CatalogItemFiles.AnyAsync(l => l.LibraryFileId == id, cancellationToken))
                        await _writer.BindVideoAsync(session, library.Id, id, VideoPathClassifier.Classify(seen.Path, roots, options), cancellationToken);
            }, cancellationToken);

        foreach (var batch in plan.Inserts.Chunk(size))
            await RunBatchAsync(library.Id, async session =>
            {
                var inserted = new List<(LibraryFile Row, VideoClassification? Classification)>();
                foreach (var (seen, fingerprint) in batch)
                {
                    var stat = LibraryEnumerator.Stat(seen.Path);
                    if (stat == null) continue;
                    var row = new LibraryFile
                    {
                        Path        = seen.Path,
                        PathKey     = seen.PathKey,
                        Directory   = seen.Directory,
                        FileName    = seen.FileName,
                        Size        = stat.Value.Size,
                        Mtime       = stat.Value.Mtime,
                        Fingerprint = stat.Value.Size == seen.Size && stat.Value.Mtime == seen.Mtime ? fingerprint : FileFingerprint.TryCompute(seen.Path),
                        Kind        = seen.Kind,
                        AddedAt     = session.Now,
                        NextProbeAt = session.Now,
                    };
                    VideoClassification? classification = null;
                    if (seen.Kind == LibraryFileKind.Video)
                    {
                        classification    = VideoPathClassifier.Classify(seen.Path, roots, options);
                        row.Edition       = classification.Edition;
                        row.IsStackedPart = classification.IsStackedPart;
                        var (sidecars, signature) = SidecarsFor(enumeration, seen);
                        row.SubtitleStreamsJson = SubtitleStreams.WithSidecars(null, sidecars);
                        row.SidecarSignature    = signature;
                    }
                    session.Db.LibraryFiles.Add(row);
                    inserted.Add((row, classification));
                }
                await session.Db.SaveChangesAsync(cancellationToken);
                foreach (var (row, _) in inserted)
                    session.Db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = library.Id, LibraryFileId = row.Id });
                await session.Db.SaveChangesAsync(cancellationToken);
                counts.Added += inserted.Count;

                // Phase 1 binding: path-classified video is browsable before it is probed. The batch's root keys
                // (and the children of shows that exist) are loaded once; links to these new files need no lookup.
                session.NewFileIds.UnionWith(inserted.Select(i => i.Row.Id));
                var mains = inserted.Where(i => i.Classification is { Role: VideoFileRole.Main }).ToList();
                await _writer.PreloadRootsAsync(session, mains.SelectMany(i => RootKeysOf(i.Classification!)), cancellationToken);
                foreach (var (row, classification) in mains)
                    await _writer.BindVideoAsync(session, library.Id, row.Id, classification!, cancellationToken);
            }, cancellationToken);
    }

    /// <summary> The root keys a classified main video file can bind to without asking a DB-backed hint source. </summary>
    private static IEnumerable<string> RootKeysOf(VideoClassification classification)
    {
        yield return classification.LocalRootKey;
        if (classification.Ids.TmdbId is > 0) yield return classification.RootKeyFor(classification.Ids.TmdbId);
    }

    private async Task RunBatchAsync(int libraryId, Func<CatalogWriteSession, Task> work, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = new CatalogWriteSession(db, Now());
        session.ChangedLibraries.Add(libraryId);
        await work(session);
        var revisions = await session.CommitAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        _notifier.Publish(revisions, session.ChangedItems);
    }

    private static async Task<Dictionary<int, LibraryFile>> LoadRowsAsync(CatalogWriteSession session, IEnumerable<int> ids)
    {
        var list = ids.ToList();
        return await session.Db.LibraryFiles.Where(f => list.Contains(f.Id)).ToDictionaryAsync(f => f.Id);
    }

    /// <summary> Adds the leaves linked to <paramref name="fileIds"/> to the session's dirty set. </summary>
    internal static async Task MarkLinkedDirtyAsync(CatalogWriteSession session, IEnumerable<int> fileIds, CancellationToken cancellationToken)
    {
        foreach (var chunk in fileIds.Distinct().Chunk(500))
            session.Dirty.UnionWith(await session.Db.CatalogItemFiles.AsNoTracking().Where(l => chunk.Contains(l.LibraryFileId))
                                                .Select(l => l.CatalogItemId).ToListAsync(cancellationToken));
    }

    /// <summary> Marks a row for a fresh probe (content changed or rebound). </summary>
    internal static void QueueProbe(LibraryFile row, DateTime now)
    {
        row.NextProbeAt   = now;
        row.ProbeAttempts = 0;
        row.ProbeError    = null;
    }

    private static (IReadOnlyList<SidecarSubtitle> Sidecars, long Signature) SidecarsFor(EnumerationResult enumeration, SeenFile seen)
    {
        var list = enumeration.Listings.TryGetValue(seen.Directory, out var listing)
            ? SidecarSubtitles.FindFor(seen.FileName, listing)
            : [];
        return (list, SubtitleStreams.Signature(list));
    }

    /******************************************************************
     *  Purge & bookkeeping
     ******************************************************************/

    private async Task<PurgeResult> PurgeAsync(int libraryId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = new CatalogWriteSession(db, Now());
        var cutoff = session.Now - TimeSpan.FromDays(_settings.Current.MissingFileGraceDays);
        var result = await LibraryPurger.PurgeAsync(session, libraryId, cutoff, cancellationToken);
        if (result.Files == 0 && result.Items == 0)
        {
            await tx.RollbackAsync(cancellationToken);
            return result;
        }
        session.ChangedLibraries.Add(libraryId);
        var revisions = await session.CommitAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        _notifier.Publish(revisions, session.ChangedItems);
        return result;
    }

    /// <summary>
    ///     Records a full scan in the library row. <paramref name="completed"/> = <see langword="false"/> (the
    ///     missing-file guard refused it) keeps <c>LastScanCompletedAt</c>: nothing was applied, so the admin
    ///     page's "last scanned" and the scheduler's interval still refer to the last applied scan.
    /// </summary>
    private async Task RecordScanAsync(int libraryId, DateTime startedAt, IReadOnlyList<string> warnings, string? error, bool completed,
                                       CancellationToken cancellationToken)
    {
        var completedAt = Now();
        var warning = warnings.Count == 0 ? null : Truncate(string.Join(WarningSeparator, warnings), 2048);
        var errorText = error == null ? null : Truncate(error, 2048);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var row = db.Libraries.Where(l => l.Id == libraryId);
        if (completed)
            await row.ExecuteUpdateAsync(u => u
                .SetProperty(l => l.LastScanStartedAt, startedAt)
                .SetProperty(l => l.LastScanCompletedAt, completedAt)
                .SetProperty(l => l.LastScanWarning, warning)
                .SetProperty(l => l.LastScanError, errorText), cancellationToken);
        else
            await row.ExecuteUpdateAsync(u => u
                .SetProperty(l => l.LastScanStartedAt, startedAt)
                .SetProperty(l => l.LastScanWarning, warning)
                .SetProperty(l => l.LastScanError, errorText), cancellationToken);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private sealed class Counter
    {
        public int Seen, Added, Changed, Missing, Returned, Rebound, Deferred, Purged, ItemsPurged;

        public LibraryScanCounts Snapshot() => new()
        {
            FilesSeen = Seen, FilesAdded = Added, FilesChanged = Changed, FilesMissing = Missing, FilesReturned = Returned,
            FilesRebound = Rebound, FilesDeferred = Deferred, FilesPurged = Purged, ItemsPurged = ItemsPurged,
        };
    }
}
