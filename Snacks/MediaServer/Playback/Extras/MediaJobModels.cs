using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary>
///     Why the background media-job service's work is wanted; lower runs first, and between kinds
///     <see cref="MediaJobQueue.Compare"/> decides (intro and credits detection before every motion preview). A request for an
///     asset already queued raises its priority, never lowers it.
/// </summary>
public enum MediaJobPriority
{
    /// <summary> A playback session is playing the file now (session create, a PATCH to another version). Never waits for playback. </summary>
    Playing = 0,

    /// <summary> Someone is looking at the title (detail open) or just stopped playing it (resume frame). </summary>
    Interactive = 1,

    /// <summary> A title <c>/home</c> shows first (featured, then rows, then Continue). </summary>
    HomeCandidate = 2,

    /// <summary> A recent addition. </summary>
    Recent = 3,

    /// <summary> Idle backfill (trickplay of libraries with it on, intro and credits of episodes, previews of the titles Home lists). </summary>
    Backfill = 4,
}

/// <summary> A request to make one asset (deduplicated by <see cref="ContentKey"/>). </summary>
public sealed record MediaJobRequest
{
    /// <summary> What to make. </summary>
    public required MediaAssetKind Kind { get; init; }

    /// <summary> The asset's content key (64 lower-case hex). </summary>
    public required string ContentKey { get; init; }

    /// <summary> The file version to make it from. </summary>
    public required int LibraryFileId { get; init; }

    /// <summary> The version's size. </summary>
    public required long FileSize { get; init; }

    /// <summary> The version's mtime (UTC ticks). </summary>
    public required long FileMtime { get; init; }

    /// <summary> Source PTS of the output's playback time 0. </summary>
    public double TimelineShift { get; init; }

    /// <summary> The generator version (<see cref="MediaAsset.GeneratorVersion"/>). </summary>
    public required int GeneratorVersion { get; init; }

    /// <summary> Kind-specific parameters (<see cref="MediaAsset.ParamsJson"/>). </summary>
    public required string ParamsJson { get; init; }

    /// <summary> Units the job will write (trickplay: sheets). </summary>
    public int Units { get; init; }

    /// <summary> Scheduling priority. </summary>
    public required MediaJobPriority Priority { get; init; }

    /// <summary> The title (previews, resume frames). </summary>
    public int? CatalogItemId { get; init; }

    /// <summary> The profile (resume frames). </summary>
    public int? PlayerUserId { get; init; }

    /// <summary> Resume frames: the stored resume position the frame is for (<see cref="MediaAsset.PositionSeconds"/>). </summary>
    public double? PositionSeconds { get; init; }
}

/// <summary> What a request found. </summary>
public enum MediaJobRequestOutcome
{
    /// <summary> Queued now. </summary>
    Queued,

    /// <summary> Already queued or running (its priority may have been raised). </summary>
    Pending,

    /// <summary> Already made. </summary>
    Ready,

    /// <summary> It cannot be made for this version (or failed too often); nothing was queued. </summary>
    Refused,

    /// <summary> The queue class is full, the service is not running, or the request was throttled: ask again later. </summary>
    Dropped,
}

/// <summary> How a job ended. </summary>
public enum MediaJobResultKind
{
    /// <summary> The asset is on disk. </summary>
    Ready,

    /// <summary> It cannot be made for this version (never retried for it). </summary>
    Unavailable,

    /// <summary> It failed (retried later, a few times). </summary>
    Failed,
}

/// <summary> The result of <see cref="IMediaJobHandler.RunAsync"/>. </summary>
/// <param name="Kind"> How it ended. </param>
/// <param name="Bytes"> Bytes on disk (ready). </param>
/// <param name="Error"> Why it is unavailable or failed (diagnostics). </param>
public sealed record MediaJobResult(MediaJobResultKind Kind, long Bytes = 0, string? Error = null)
{
    /// <summary> The artwork-store key the job produced (a preview's poster, a resume frame), written to <see cref="MediaAsset.ArtworkKey"/>. </summary>
    public string? ArtworkKey { get; init; }

    /// <summary>
    ///     What the job decided while it ran (a preview's window and output), replacing <see cref="MediaAsset.ParamsJson"/>
    ///     when the asset becomes ready (≤ 4096 characters); null keeps the requested parameters.
    /// </summary>
    public string? ParamsJson { get; init; }

    /// <summary> Ready with <paramref name="bytes"/> on disk. </summary>
    /// <param name="bytes"> Bytes. </param>
    public static MediaJobResult Done(long bytes) => new(MediaJobResultKind.Ready, bytes);

    /// <summary> Ready with <paramref name="bytes"/> on disk, an artwork key and the parameters the job decided. </summary>
    /// <param name="bytes"> Bytes. </param>
    /// <param name="artworkKey"> The artwork-store key it produced, if any. </param>
    /// <param name="paramsJson"> What it decided (replaces the requested parameters), if anything. </param>
    public static MediaJobResult Done(long bytes, string? artworkKey, string? paramsJson)
        => new(MediaJobResultKind.Ready, bytes) { ArtworkKey = artworkKey, ParamsJson = paramsJson };

    /// <summary> Cannot be made: <paramref name="reason"/>. </summary>
    /// <param name="reason"> Why. </param>
    public static MediaJobResult Unavailable(string reason) => new(MediaJobResultKind.Unavailable, 0, reason);

    /// <summary> Failed: <paramref name="error"/>. </summary>
    /// <param name="error"> Why. </param>
    public static MediaJobResult Failure(string error) => new(MediaJobResultKind.Failed, 0, error);
}

/// <summary>
///     The service's side of a running job: the asset and file snapshots, a scratch folder, the step boundary (where the job
///     yields to playback, to a higher-priority job, to a pause, and notices a changed file or a stop) and progress.
/// </summary>
public interface IMediaJobContext
{
    /// <summary> The asset row as the job started (its <see cref="MediaAsset.UrlKey"/> is set; <see cref="MediaAsset.Progress"/> = units already done). </summary>
    MediaAsset Asset { get; }

    /// <summary> The file row as the job started. </summary>
    LibraryFile File { get; }

    /// <summary> The job's own scratch folder (empty at start; deleted afterwards). </summary>
    string ScratchDirectory { get; }

    /// <summary> The ffmpeg the transcoder uses. </summary>
    string FfmpegPath { get; }

    /// <summary> The ffprobe the transcoder uses (a job's own reads of what it wrote). </summary>
    string FfprobePath { get; }

    /// <summary> Starts a child process of this job at the lowest priority; it is killed when the job stops. </summary>
    /// <param name="process"> A started process. </param>
    void Adopt(System.Diagnostics.Process process);

    /// <summary>
    ///     The step boundary: records <paramref name="unitsDone"/> and <paramref name="bytes"/>, then waits while the job must
    ///     yield (playback demand or a pause, for jobs below <see cref="MediaJobPriority.Playing"/>) and throws
    ///     <see cref="MediaJobInterruptedException"/> when a higher-priority job waits, the file changed, or the service stops.
    /// </summary>
    /// <param name="unitsDone"> Units finished so far. </param>
    /// <param name="bytes"> Bytes written so far. </param>
    /// <param name="cancellationToken"> The job's token. </param>
    Task StepAsync(int unitsDone, long bytes, CancellationToken cancellationToken);

    /// <summary>
    ///     How many looks at the job's file have found it out of reach (missing or unreadable) so far — the service's file
    ///     watch, its step boundaries and, with <paramref name="lookNow"/>, one look this call makes (a file found changed instead
    ///     stops the job as stale). A keyframe decode compares the count before and after its ffmpeg: entries left without a frame
    ///     while it moved were cut short by an outage, not undecodable. A context without a file watch answers 0.
    /// </summary>
    /// <param name="lookNow"> Whether to look at the file now as well (one <c>stat</c>). </param>
    long FileUnreachableSightings(bool lookNow = false) => 0;
}

/// <summary> Why a job stopped at a step boundary (it is not a failure). </summary>
public enum MediaJobInterruption
{
    /// <summary> A higher-priority job took its place (it is queued again with its progress). </summary>
    Preempted,

    /// <summary> Its file changed or went away (the asset is dropped). </summary>
    Stale,

    /// <summary> The service stopped (media server off, shutdown): queued again at the next start. </summary>
    Stopped,

    /// <summary>
    ///     It could not finish for a reason that is not the file's fault — its ffmpeg made no
    ///     progress for the idle limit (starved of CPU behind busy encoders, or blocked on I/O), its file could not be read for a
    ///     while, or the keyframe-index builder was busy. Queued again with its progress and without counting an attempt, a few
    ///     times in a row without progress (then it is a failure).
    /// </summary>
    Deferred,
}

/// <summary> Thrown at a step boundary when the job must stop (see <see cref="MediaJobInterruption"/>). </summary>
public sealed class MediaJobInterruptedException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="reason"> Why. </param>
    public MediaJobInterruptedException(MediaJobInterruption reason) : base("The media job was interrupted: " + reason) => Reason = reason;

    /// <summary> Creates the exception with a diagnostic text (why a job was deferred). </summary>
    /// <param name="reason"> Why. </param>
    /// <param name="detail"> What happened (no path, no key). </param>
    public MediaJobInterruptedException(MediaJobInterruption reason, string detail) : base(detail) => Reason = reason;

    /// <summary> Why. </summary>
    public MediaJobInterruption Reason { get; }

    /// <summary>
    ///     The job advanced inside the unit it was interrupted in (an ffmpeg produced frames before it starved): a
    ///     <see cref="MediaJobInterruption.Deferred"/> after progress starts the in-a-row count again, like units done.
    /// </summary>
    public bool Advanced { get; init; }
}

/// <summary>
///     One kind of background media job (trickplay, previews, resume frames). Handlers are singletons the
///     service calls; they own their files under the metadata path.
/// </summary>
public interface IMediaJobHandler
{
    /// <summary> The kind it makes. </summary>
    MediaAssetKind Kind { get; }

    /// <summary> Makes the asset of <paramref name="context"/>, resuming at <see cref="MediaAsset.Progress"/> units. </summary>
    /// <param name="context"> The job. </param>
    /// <param name="cancellationToken"> Stops the job. </param>
    Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken);

    /// <summary> Deletes every file of <paramref name="asset"/> (best effort; returns the bytes freed). </summary>
    /// <param name="asset"> The asset. </param>
    long Delete(MediaAsset asset);

    /// <summary>
    ///     Deletes the files of this kind that no asset in <paramref name="assets"/> names, and every scratch folder (at start
    ///     and on maintenance; never a file it did not name). Returns the files deleted.
    /// </summary>
    /// <param name="assets"> Every asset of this kind with a URL key. </param>
    int Sweep(IReadOnlyCollection<MediaAsset> assets);
}

/// <summary>
///     A handler told when one of its assets became ready or was dropped (deleted with its files — a changed version,
///     eviction, maintenance), after the database says so. Called off the job's thread; exceptions are logged and ignored.
/// </summary>
public interface IMediaJobSettled
{
    /// <summary> <paramref name="asset"/> is ready (its row as written). </summary>
    /// <param name="asset"> The asset. </param>
    /// <param name="cancellationToken"> The service's token. </param>
    Task ReadyAsync(MediaAsset asset, CancellationToken cancellationToken);

    /// <summary> <paramref name="asset"/>'s row is gone (it was in <paramref name="wasState"/>). </summary>
    /// <param name="asset"> The asset as it was. </param>
    /// <param name="wasState"> Its state before. </param>
    /// <param name="cancellationToken"> The service's token. </param>
    Task DroppedAsync(MediaAsset asset, MediaAssetState wasState, CancellationToken cancellationToken);
}

/// <summary>
///     A handler whose assets can become useless for reasons the service cannot see (a resume frame once the profile's
///     position moved, or the title was watched): the maintenance pass drops the ids it names (never a running one).
/// </summary>
public interface IMediaJobMaintained
{
    /// <summary> Ids of this kind's assets to drop (at most a few hundred per pass). </summary>
    /// <param name="db"> A context. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    Task<IReadOnlyList<int>> StaleAsync(MediaServerDbContext db, CancellationToken cancellationToken);
}

/// <summary>
///     A handler whose assets are found by a content key that names its generator version (trickplay, previews):
///     an asset of another version is never handed out again, so the maintenance pass drops it with its files (never a running
///     one, never one of a file a live session reads) — it stops counting toward the kind's cap and its URLs answer 404.
/// </summary>
public interface IMediaJobVersioned
{
    /// <summary> The version this build makes (<see cref="MediaAsset.GeneratorVersion"/>). </summary>
    int GeneratorVersion { get; }
}

/// <summary> A handler with clean-up of its own that every maintenance pass runs (after the drops). </summary>
public interface IMediaJobHousekeeping
{
    /// <summary> Runs the handler's clean-up (best effort; bounded per pass). </summary>
    /// <param name="db"> A context. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    Task HousekeepAsync(MediaServerDbContext db, CancellationToken cancellationToken);
}

/// <summary> What the admin Jobs panel shows: <c>MediaJobService.Snapshot()</c>. </summary>
public sealed record MediaJobSnapshot
{
    /// <summary> Whether the service runs (media server on). </summary>
    public required bool Running { get; init; }

    /// <summary> Whether background work is paused (Playing-priority work still runs). </summary>
    public required bool Paused { get; init; }

    /// <summary> Whether lower-priority work is waiting for playback right now. </summary>
    public required bool YieldingToPlayback { get; init; }

    /// <summary> Jobs running now. </summary>
    public required IReadOnlyList<MediaJobRunInfo> Active { get; init; }

    /// <summary> Queued jobs per kind and priority (<c>kind → priority → count</c>, wire names lower-case). </summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Queued { get; init; }

    /// <summary> Disk use per kind. </summary>
    public required IReadOnlyList<MediaJobDiskInfo> Disk { get; init; }

    /// <summary> Jobs finished (ready) since the service started. </summary>
    public required long Completed { get; init; }

    /// <summary> Jobs failed since the service started. </summary>
    public required long Failed { get; init; }

    /// <summary> Jobs preempted by higher-priority work since the service started. </summary>
    public required long Preempted { get; init; }

    /// <summary> Jobs deferred (time limit while still working, busy index builder) since the service started. </summary>
    public long Deferred { get; init; }

    /// <summary> Assets that failed and wait for a retry now (the database; "Retry failed" queues them again). </summary>
    public int FailedAssets { get; init; }

    /// <summary> Assets evicted to stay within the caps since the service started. </summary>
    public required long Evicted { get; init; }

    /// <summary> The most recent failures (newest first, at most 20). </summary>
    public required IReadOnlyList<MediaJobFailureInfo> RecentFailures { get; init; }

    /// <summary> UTC end of the last maintenance pass. </summary>
    public DateTime? LastMaintenanceAt { get; init; }
}

/// <summary> A running job. </summary>
/// <param name="AssetId"> <c>MediaAsset.Id</c>. </param>
/// <param name="Kind"> Wire kind (<c>trickplay</c> …). </param>
/// <param name="Priority"> Wire priority (<c>playing</c> …). </param>
/// <param name="LibraryFileId"> The file. </param>
/// <param name="FileName"> The file's name. </param>
/// <param name="Progress"> Units done. </param>
/// <param name="Units"> Units in all. </param>
/// <param name="StartedAt"> UTC start. </param>
/// <param name="Waiting">
///     Whether it waits at a step boundary: for playback demand or a pause, or for its file to come back within
///     <c>FileUnreachableGrace</c>.
/// </param>
public sealed record MediaJobRunInfo(int AssetId, string Kind, string Priority, int LibraryFileId, string? FileName, int Progress, int Units, DateTime StartedAt, bool Waiting);

/// <summary> Disk use of one kind. </summary>
/// <param name="Kind"> Wire kind. </param>
/// <param name="Assets"> Ready assets. </param>
/// <param name="Bytes"> Their bytes. </param>
/// <param name="CapBytes"> The kind's cap (0 = none here, e.g. resume frames live in the artwork store). </param>
public sealed record MediaJobDiskInfo(string Kind, int Assets, long Bytes, long CapBytes);

/// <summary> A failure. </summary>
/// <param name="AssetId"> <c>MediaAsset.Id</c>. </param>
/// <param name="Kind"> Wire kind. </param>
/// <param name="LibraryFileId"> The file. </param>
/// <param name="Error"> Why. </param>
/// <param name="At"> UTC time. </param>
public sealed record MediaJobFailureInfo(int AssetId, string Kind, int LibraryFileId, string Error, DateTime At);
