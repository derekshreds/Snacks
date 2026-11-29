using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Scanning;

namespace Snacks.MediaServer.Admin;

/******************************************************************
 *  Requests
 ******************************************************************/

/// <summary> Body of <c>POST /api/media-server/libraries</c> and <c>PUT /api/media-server/libraries/{id}</c>. </summary>
public sealed class LibraryRequest
{
    /// <summary> Display name (1–128 characters). </summary>
    public string? Name { get; set; }

    /// <summary> <c>video</c> or <c>music</c>; fixed after creation (may be omitted on update). </summary>
    public string? Kind { get; set; }

    /// <summary> Absolute root folders inside the transcoder's allowed paths. </summary>
    public List<string>? Folders { get; set; }

    /// <summary> Minutes between scheduled scans; 0 = manual; omitted = settings default (create) or unchanged (update). </summary>
    public int? ScanIntervalMinutes { get; set; }

    /// <summary> Idle trickplay backfill; omitted = off (create) or unchanged (update). </summary>
    public bool? TrickplayEnabled { get; set; }
}

/// <summary> Body of <c>POST /api/media-server/libraries/{id}/scan</c> (optional). </summary>
public sealed class LibraryScanRequest
{
    /// <summary> Rescan only this folder (inside one of the library's folders); omitted = full scan. </summary>
    public string? Folder { get; set; }

    /// <summary> Apply the scan even if more files would go missing than the missing-file guard allows. </summary>
    public bool IgnoreMissingGuard { get; set; }
}

/******************************************************************
 *  Responses
 ******************************************************************/

/// <summary> A library on the admin page: settings, live scan state, contents and warnings. </summary>
public sealed record LibraryView
{
    /// <summary> Id. </summary>
    public required int Id { get; init; }

    /// <summary> Name. </summary>
    public required string Name { get; init; }

    /// <summary> <c>video</c> or <c>music</c>. </summary>
    public required string Kind { get; init; }

    /// <summary> Root folders. </summary>
    public required IReadOnlyList<string> Folders { get; init; }

    /// <summary> Minutes between scheduled scans (0 = manual). </summary>
    public int ScanIntervalMinutes { get; init; }

    /// <summary> Idle trickplay backfill. </summary>
    public bool TrickplayEnabled { get; init; }

    /// <summary> Creation time (UTC). </summary>
    public DateTime CreatedAt { get; init; }

    /// <summary> Start of the last full scan (UTC). </summary>
    public DateTime? LastScanStartedAt { get; init; }

    /// <summary> End of the last full scan (UTC). </summary>
    public DateTime? LastScanCompletedAt { get; init; }

    /// <summary> When the scheduler runs the next full scan (UTC); <see langword="null"/> when manual or not scanned yet. </summary>
    public DateTime? NextScanAt { get; init; }

    /// <summary> Change revision (<c>library.changed</c>). </summary>
    public long Revision { get; init; }

    /// <summary> Live scan state. </summary>
    public required LibraryScanView Scan { get; init; }

    /// <summary> Contents. </summary>
    public required LibraryCounts Counts { get; init; }

    /// <summary> Error of the last scan, if it failed. </summary>
    public string? Error { get; init; }

    /// <summary> Warnings of the last scans (unreachable folders, unreadable folders, missing-file guard). </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary> The missing-file guard refused the last scan's changes ("Scan anyway" applies them). </summary>
    public bool MissingGuardTripped { get; init; }

    /// <summary> Folders shared with other libraries (allowed, usually a mistake). </summary>
    public IReadOnlyList<string> Overlaps { get; init; } = [];

    /// <summary> Present files whose last probe failed: a few examples (all of them are counted in <see cref="LibraryCounts.ProbeErrors"/>). </summary>
    public IReadOnlyList<LibraryProbeError> ProbeErrors { get; init; } = [];
}

/// <summary> Live scan state of a library. </summary>
public sealed record LibraryScanView
{
    /// <summary> <c>idle</c>, <c>scanning</c>, <c>probing</c> or <c>matching</c>. </summary>
    public required string State { get; init; }

    /// <summary> Start of the running activity, or of the last scan when idle (UTC). </summary>
    public DateTime? StartedAt { get; init; }

    /// <summary> End of the last scan of any kind since the server started (UTC). </summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary> Folder of the running or last scan when it was a targeted rescan. </summary>
    public string? Folder { get; init; }

    /// <summary> A full scan is queued behind the running work. </summary>
    public bool Queued { get; init; }

    /// <summary> Counters of the running or last scan. </summary>
    public LibraryScanCounts Counts { get; init; } = new();

    /// <summary> Files waiting for their first probe. </summary>
    public int ProbePending { get; init; }

    /// <summary> Available movies, shows and albums. </summary>
    public int ItemsFound { get; init; }

    /// <summary> Of those, items with provider metadata. </summary>
    public int ItemsMatched { get; init; }
}

/// <summary> Mapping from the library layer to the admin wire shapes. </summary>
public static class LibraryAdminViews
{
    /// <summary> Lower-case kind name. </summary>
    public static string KindName(LibraryKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary> Lower-case activity name. </summary>
    public static string StateName(LibraryActivity state) => state.ToString().ToLowerInvariant();

    /// <summary> Parses <c>video</c>/<c>music</c> (case-insensitive). </summary>
    public static bool TryParseKind(string? value, out LibraryKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "video": kind = LibraryKind.Video; return true;
            case "music": kind = LibraryKind.Music; return true;
            default:      kind = default;           return false;
        }
    }

    /// <summary> Marks a database time (stored as UTC, read back unspecified) as UTC so it serializes with a <c>Z</c>. </summary>
    public static DateTime? Utc(DateTime? value) => value switch
    {
        null                                           => null,
        { Kind: DateTimeKind.Unspecified } unspecified => DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
        { } known                                      => known.ToUniversalTime(),
    };

    /// <summary> The scan part of a status. </summary>
    /// <param name="status"> Status from <see cref="MediaLibraryService.GetStatusAsync"/> (or the in-memory one). </param>
    /// <param name="queued"> Whether a full scan is queued. </param>
    public static LibraryScanView ToScanView(LibraryStatus status, bool queued) => new()
    {
        State        = StateName(status.State),
        StartedAt    = Utc(status.StartedAt),
        CompletedAt  = Utc(status.CompletedAt),
        Folder       = status.Folder,
        Queued       = queued,
        Counts       = status.Counts,
        ProbePending = status.ProbePending,
        ItemsFound   = status.ItemsFound,
        ItemsMatched = status.ItemsMatched,
    };

    /// <summary>
    ///     The warnings to show: those of the last full scan (persisted) unless a scan since the server started
    ///     supersedes them — a full scan replaces them, a targeted rescan adds its own.
    /// </summary>
    public static IReadOnlyList<string> Warnings(string? persisted, LibraryStatus status)
    {
        var stored = (persisted ?? "").Split(LibraryScanner.WarningSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (status.CompletedAt == null) return stored;
        if (status.Folder == null) return status.Warnings;
        return stored.Concat(status.Warnings).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary> Whether any warning is the missing-file guard's. </summary>
    public static bool IsMissingGuard(IEnumerable<string> warnings)
        => warnings.Any(w => w.Contains(LibraryScanner.MissingGuardMarker, StringComparison.Ordinal));

    /// <summary> Builds the admin view of a library. </summary>
    /// <param name="info"> The library. </param>
    /// <param name="status"> Its status (with database counts). </param>
    /// <param name="counts"> Its contents (empty when it holds nothing). </param>
    /// <param name="queued"> Whether a full scan is queued. </param>
    /// <param name="overlaps"> Folder overlaps with other libraries. </param>
    /// <param name="probeErrors"> Examples of failed probes. </param>
    /// <param name="guardRetryDelay"> <see cref="LibraryScanTuning.GuardRetryDelay"/> (next scan after a refused one; default 15 min). </param>
    public static LibraryView ToView(LibraryInfo info, LibraryStatus status, LibraryCounts? counts, bool queued,
                                     IReadOnlyList<string> overlaps, IReadOnlyList<LibraryProbeError> probeErrors,
                                     TimeSpan? guardRetryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(status);
        var warnings = Warnings(info.LastScanWarning, status);
        return new LibraryView
        {
            Id                  = info.Id,
            Name                = info.Name,
            Kind                = KindName(info.Kind),
            Folders             = info.Folders,
            ScanIntervalMinutes = info.ScanIntervalMinutes,
            TrickplayEnabled    = info.TrickplayEnabled,
            CreatedAt           = Utc(info.CreatedAt)!.Value,
            LastScanStartedAt   = Utc(info.LastScanStartedAt),
            LastScanCompletedAt = Utc(info.LastScanCompletedAt),
            NextScanAt          = info.ScanIntervalMinutes > 0 && info.LastScanCompletedAt != null
                                      ? Utc(LibraryScanScheduler.NextScanAt(info.ScanIntervalMinutes, info.LastScanCompletedAt, info.LastScanStartedAt,
                                                                            guardRetryDelay ?? TimeSpan.FromMinutes(15)))
                                      : null,
            Revision            = info.Revision,
            Scan                = ToScanView(status, queued),
            Counts              = counts ?? new LibraryCounts(),
            Error               = status.CompletedAt != null ? status.LastError : info.LastScanError,
            Warnings            = warnings,
            MissingGuardTripped = IsMissingGuard(warnings),
            Overlaps            = overlaps,
            ProbeErrors         = probeErrors.Select(p => p with { NextAttemptAt = Utc(p.NextAttemptAt) }).ToList(),
        };
    }
}
