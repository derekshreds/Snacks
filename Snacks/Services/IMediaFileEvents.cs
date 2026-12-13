namespace Snacks.Services;

/// <summary>The two files at the instant of a swap, before cleanup. A failed stat leaves that side unverifiable.</summary>
public readonly record struct ReplacementVersions((long Size, long Mtime)? Source, (long Size, long Mtime)? Output);

/// <summary>
///     In-process notifications the transcoder raises when it changes a media file on disk.
///     Owned by the transcoder so it never depends on any consumer: the optional media server
///     replaces the default <see cref="NullMediaFileEvents"/> registration with a sink that
///     keeps its library index (and the watch state attached to it) in step with re-encodes,
///     renames and deletions.
/// </summary>
/// <remarks>
///     <para>Implementations must return immediately and must never throw: a handler only
///     records active paths or enqueues work and drops events it cannot accept.
///     The transcoder calls these methods on its own hot paths.</para>
///     <para>Paths are passed exactly as the transcoder knows them (no case or Unicode
///     normalization); consumers normalize for lookups.</para>
/// </remarks>
public interface IMediaFileEvents
{
    /// <summary>
    ///     Marks paths the transcoder is about to write, move or temporarily park. The scope ends on
    ///     success, cancellation or rollback. On success the final file event is raised before disposal.
    ///     Observers that only need completed changes can ignore this.
    /// </summary>
    /// <param name="paths"> Paths on this host that may change during the operation. </param>
    IDisposable? BeginFileWrite(params string[] paths) => null;

    /// <summary>
    ///     Raised once at the end of a successful in-place replacement (local or remote
    ///     completion, after the backup is deleted and sidecars are moved). <paramref name="oldPath"/>
    ///     equals <paramref name="newPath"/> when the container did not change, which means
    ///     "same file, new content — re-probe".
    /// </summary>
    /// <param name="oldPath"> The source path that was replaced. </param>
    /// <param name="newPath"> The path of the file that now holds the content. </param>
    void FileReplaced(string oldPath, string newPath);

    /// <summary>Reports the actual swapped versions so a delayed consumer can check for unrelated overwrites.</summary>
    void FileReplaced(string oldPath, string newPath, ReplacementVersions versions) => FileReplaced(oldPath, newPath);

    /// <summary>Sonarr or Radarr renamed a replacement. The original and placed paths can
    /// differ by extension, and the first event might still be waiting to be applied.</summary>
    void ReplacementRenamed(string originalPath, string placedPath, string renamedPath) { }

    /// <summary>
    ///     Raised when an encode was placed next to its source and both are kept
    ///     (the "keep both" output placement branches). The output is a new version of the
    ///     same title as the source.
    /// </summary>
    /// <param name="sourcePath"> The original file that was encoded. </param>
    /// <param name="outputPath"> The newly written output file. </param>
    void OutputProduced(string sourcePath, string outputPath);

    /// <summary> Raised after the transcoder deleted a media file (library-health delete path). </summary>
    /// <param name="path"> The deleted file's path. </param>
    void FileDeleted(string path);
}

/// <summary>
///     Default <see cref="IMediaFileEvents"/> used when nothing consumes file events
///     (transcoder-only installs). Every call is a no-op.
/// </summary>
public sealed class NullMediaFileEvents : IMediaFileEvents
{
    /// <inheritdoc/>
    public void FileReplaced(string oldPath, string newPath) { }

    /// <inheritdoc/>
    public void OutputProduced(string sourcePath, string outputPath) { }

    /// <inheritdoc/>
    public void FileDeleted(string path) { }
}
