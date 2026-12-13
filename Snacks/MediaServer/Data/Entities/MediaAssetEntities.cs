namespace Snacks.MediaServer.Data;

/// <summary>
///     What a <see cref="MediaAsset"/> is. Stored lower-case
///     (<c>trickplay</c>, <c>preview</c>, <c>resumeframe</c>).
/// </summary>
public enum MediaAssetKind
{
    /// <summary> Trickplay sprite sheets of one file version on one playback timeline. </summary>
    Trickplay,

    /// <summary> A silent motion preview MP4 of a title. </summary>
    Preview,

    /// <summary> One frame at a profile's resume position (stored in the artwork store). </summary>
    ResumeFrame,

    /// <summary> An episode's sound fingerprints and the intro and end credits found with its season (<c>MarkerAnalyzer</c>). </summary>
    Markers,
}

/// <summary> Life cycle of a <see cref="MediaAsset"/>. Stored lower-case. </summary>
public enum MediaAssetState
{
    /// <summary> Waiting for the background media-job service. </summary>
    Queued,

    /// <summary> Being generated (a restart puts it back to <see cref="Queued"/>). </summary>
    Running,

    /// <summary> On disk and servable. </summary>
    Ready,

    /// <summary> Generation failed (retried after a back-off, at most a few times per version). </summary>
    Failed,

    /// <summary> Cannot be made for this file version (no video, no usable tone mapper, …) — never retried for it. </summary>
    Unavailable,
}

/// <summary>
///     One generated extra of a file version: trickplay sheets, a motion preview or a resume frame. The row is the durable
///     job record of the background media-job service (queued and running rows survive a restart) and the index of the files
///     under the metadata path. Its <see cref="ContentKey"/> names exactly what was generated (file version, timeline,
///     generator version, geometry). Its <see cref="UrlKey"/> is random and is the only thing URLs are made from.
///     A ready preview can follow a confirmed in-place transcode of its title: only the validity stamp
///     (FileSize, FileMtime) advances. The clip, poster and both keys stay immutable.
/// </summary>
public sealed class MediaAsset
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> What it is. </summary>
    public MediaAssetKind Kind { get; set; }

    /// <summary> The file it was generated from (cascade: a purged file takes its extras with it). </summary>
    public int LibraryFileId { get; set; }

    /// <summary> The title it belongs to, when the kind is per title (previews, resume frames); SET NULL. </summary>
    public int? CatalogItemId { get; set; }

    /// <summary> The profile it belongs to (resume frames only); cascade. </summary>
    public int? PlayerUserId { get; set; }

    /// <summary> SHA-256 (64 lower-case hex) of everything that determines the output; unique. Never sent to players. </summary>
    public string ContentKey { get; set; } = "";

    /// <summary> <see cref="LibraryFile.Size"/> of the version this asset is valid for. </summary>
    public long FileSize { get; set; }

    /// <summary> <see cref="LibraryFile.Mtime"/> (UTC ticks) of the version this asset is valid for. </summary>
    public long FileMtime { get; set; }

    /// <summary> Source PTS of playback time 0 the output is on (trickplay: the session's timeline shift), seconds. </summary>
    public double TimelineShift { get; set; }

    /// <summary> Version of the generator that made it (a new version makes new assets). </summary>
    public int GeneratorVersion { get; set; }

    /// <summary> Life cycle state. </summary>
    public MediaAssetState State { get; set; }

    /// <summary> Scheduling priority of a queued job (<c>MediaJobPriority</c>; lower runs first). </summary>
    public int Priority { get; set; }

    /// <summary> Kind-specific parameters and output geometry (trickplay: interval, tile size, grid, tick count). </summary>
    public string ParamsJson { get; set; } = "{}";

    /// <summary> 64 lower-case hex of 32 random bytes, minted when generation starts; URLs derive from it. Null before. </summary>
    public string? UrlKey { get; set; }

    /// <summary> Units finished (trickplay: sheets written), so a restarted job resumes. </summary>
    public int Progress { get; set; }

    /// <summary> Units in all (trickplay: sheets). </summary>
    public int Units { get; set; }

    /// <summary> Bytes on disk (ready assets; partial while running). </summary>
    public long Bytes { get; set; }

    /// <summary> Failed attempts for this content key. </summary>
    public int Attempts { get; set; }

    /// <summary> Why it failed or is unavailable (diagnostics; never sent to players). </summary>
    public string? Error { get; set; }

    /// <summary> UTC time it was first requested. </summary>
    public DateTime RequestedAt { get; set; }

    /// <summary> UTC time the current or last run started. </summary>
    public DateTime? StartedAt { get; set; }

    /// <summary> UTC time it became ready. </summary>
    public DateTime? ReadyAt { get; set; }

    /// <summary> UTC time it was last handed out or served (eviction is least-recently-used by this). </summary>
    public DateTime? LastServedAt { get; set; }

    /// <summary> UTC time a failed asset may be tried again. </summary>
    public DateTime? RetryAt { get; set; }

    /// <summary>
    ///     The artwork-store content key the asset produced — a preview's poster (its first frame), a resume frame's picture.
    ///     Referenced for the artwork garbage collector (<c>ArtworkReferences</c>); never sent to players as is (players get
    ///     artwork tokens).
    /// </summary>
    public string? ArtworkKey { get; set; }

    /// <summary> Resume frames: the stored resume position (seconds from the container start) the frame was made for. </summary>
    public double? PositionSeconds { get; set; }
}
