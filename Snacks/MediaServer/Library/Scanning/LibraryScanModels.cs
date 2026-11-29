namespace Snacks.MediaServer.Library.Scanning;

/// <summary>
///     Timing and batching knobs of the scanner. A singleton so tests can
///     shorten the stability wait; not user-facing settings.
/// </summary>
public sealed class LibraryScanTuning
{
    /// <summary> A new/changed file younger than this is re-checked before it is indexed (60 s). </summary>
    public TimeSpan StabilityAge { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary> Delay of the in-scan re-check of young files (10 s). </summary>
    public TimeSpan StabilityRecheckDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary> A file still changing after the re-check is picked up by a targeted rescan this much later (2 min). </summary>
    public TimeSpan UnstableRescanDelay { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     A new <c>[snacks]</c> file younger than this is deferred unless the transcoder announced it
    ///     (<c>OutputProduced</c>): it may be a staging output the transcoder is about to keep or delete.
    /// </summary>
    public TimeSpan SnacksOutputQuietAge { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> Files per write batch (one context and transaction per batch). </summary>
    public int BatchSize { get; set; } = 250;

    /// <summary> Files loaded per probe round. </summary>
    public int ProbeBatchSize { get; set; } = 32;

    /// <summary> Rebind rule (2): maximum duration difference in seconds (2 s). </summary>
    public double RebindDurationToleranceSeconds { get; set; } = 2.0;

    /// <summary> How often the scan scheduler looks for libraries whose interval elapsed (1 min). </summary>
    public TimeSpan SchedulerTick { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary> Quiet period after the media server is enabled (or the host starts) before the first scheduled scan (1 min). </summary>
    public TimeSpan SchedulerInitialDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     A full scan the missing-file guard refused is retried by the scheduler this much after it started
    ///     (15 min) instead of a whole interval later: a share that was briefly unmounted is picked up soon,
    ///     and an unreachable one does not cost a scan every scheduler tick.
    /// </summary>
    public TimeSpan GuardRetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    ///     A music folder whose classification failed is retried this much later (15 min); one that is not
    ///     ready yet (a track still waits for its first probe) is looked at again after
    ///     <see cref="MusicClassifyNotReadyDelay"/>.
    /// </summary>
    public TimeSpan MusicClassifyRetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary> Re-check delay of a music folder that still waits for a first probe of one of its tracks (5 min). </summary>
    public TimeSpan MusicClassifyNotReadyDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary> A queued scan whose run threw before it could report anything is queued again this much later (1 min). </summary>
    public TimeSpan ScanRetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary> Options of one scan. </summary>
public sealed record LibraryScanOptions
{
    /// <summary> Targeted rescan of this folder (must lie in the library); <see langword="null"/> = full scan. </summary>
    public string? Folder { get; init; }

    /// <summary> Apply missing marks even when more than <c>MissingFileGuardPercent</c> would go missing (admin override). </summary>
    public bool IgnoreMissingGuard { get; init; }

    /// <summary> Run the purge at the end (full scans only; default on). </summary>
    public bool Purge { get; init; } = true;
}

/// <summary> Outcome of one scan. </summary>
public sealed record LibraryScanResult
{
    /// <summary> The library. </summary>
    public required int LibraryId { get; init; }

    /// <summary> Whether the library existed and the scan ran to completion. </summary>
    public bool Completed { get; init; }

    /// <summary> Counters. </summary>
    public LibraryScanCounts Counts { get; init; } = new();

    /// <summary> Warnings (unreachable roots, unreadable folders, missing guard). </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary> The missing-file guard refused the scan's changes. </summary>
    public bool GuardTripped { get; init; }

    /// <summary> Failure message when the scan failed. </summary>
    public string? Error { get; init; }

    /// <summary> Folders with files still being written; a targeted rescan should follow (<see cref="LibraryScanTuning.UnstableRescanDelay"/>). </summary>
    public IReadOnlyList<string> DeferredFolders { get; init; } = [];

    /// <summary> Whether any file now waits for a probe (the probe worker should run). </summary>
    public bool ProbesPending { get; init; }
}
