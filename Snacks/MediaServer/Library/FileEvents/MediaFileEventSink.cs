using System.Threading.Channels;
using Snacks.MediaServer.Library.Classification;
using Snacks.Services;

namespace Snacks.MediaServer.Library.FileEvents;

/// <summary> Kind of a transcoder file event. </summary>
public enum MediaFileEventKind
{
    /// <summary> <c>FileReplaced(oldPath, newPath)</c>: an encode replaced its source. </summary>
    Replaced,

    /// <summary> <c>OutputProduced(sourcePath, outputPath)</c>: a keep-both encode was placed. </summary>
    OutputProduced,

    /// <summary> <c>FileDeleted(path)</c>: the library-health page deleted a file. </summary>
    Deleted,
}

/// <summary> One queued transcoder file event. </summary>
/// <param name="Kind"> What happened. </param>
/// <param name="Path"> Old path (Replaced), source path (OutputProduced) or the deleted path. </param>
/// <param name="OtherPath"> New path (Replaced) or output path (OutputProduced); <see langword="null"/> for Deleted. </param>
/// <param name="ReceivedAt"> UTC time the sink accepted it. </param>
public sealed record MediaFileEvent(MediaFileEventKind Kind, string Path, string? OtherPath, DateTime ReceivedAt)
{
    /// <summary>For a post-encode rename, the pre-encode name in case the placed name was never indexed.</summary>
    public string? OriginalPath { get; init; }

    internal ReplacementVersions? Versions { get; init; }

    // The consumer releases the paths after commit or failure, even if the transcoder finished long ago.
    internal IDisposable? PendingWrite { get; init; }
}

/// <summary>
///     The media server's <see cref="IMediaFileEvents"/> (replaces the transcoder's no-op in
///     <c>AddMediaLibrary</c>). It tracks active writes and enqueues completed changes. Events are dropped
///     (and counted) while the media server is off or when the queue is full, and nothing here can throw
///     into or block the transcoder. <see cref="MediaFileEventProcessor"/> applies them; the next scan's
///     fingerprint / base-name rules recover anything dropped.
/// </summary>
public sealed class MediaFileEventSink : IMediaFileEvents
{
    /// <summary> Queue capacity. </summary>
    public const int Capacity = 1024;

    private readonly MediaServerFeature _feature;
    private readonly TimeProvider _time;
    private readonly MediaFileActivity _activity;
    private readonly TranscoderServices? _transcoder;
    private readonly Channel<MediaFileEvent> _channel = Channel.CreateBounded<MediaFileEvent>(new BoundedChannelOptions(Capacity)
    {
        FullMode     = BoundedChannelFullMode.Wait,   // TryWrite fails fast when full; nobody ever waits
        SingleReader = true,
        SingleWriter = false,
    });
    private long _accepted;
    private long _droppedDisabled;
    private long _droppedFull;

    /// <summary> Creates the sink. </summary>
    /// <param name="feature"> The media server switch (events are dropped while off). </param>
    /// <param name="time"> Clock. </param>
    /// <param name="activity"> Paths shared with scans and background jobs. </param>
    /// <param name="transcoder"> Lazy access to active local and remote work, when hosted with the transcoder. </param>
    public MediaFileEventSink(MediaServerFeature feature, TimeProvider time, MediaFileActivity activity, TranscoderServices? transcoder = null)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(activity);
        _feature    = feature;
        _time       = time;
        _activity   = activity;
        _transcoder = transcoder;
    }

    /// <summary>Active inputs stay readable while encoding. Background work yields until placement has settled.</summary>
    internal bool IsBusy(string path)
        => _activity.IsWriting(PathKeys.Create(path)) || _transcoder?.Transcoding?.IsEncoding(path) == true;

    /// <summary> The consumer side. </summary>
    public ChannelReader<MediaFileEvent> Reader => _channel.Reader;

    /// <summary>
    ///     Raised synchronously on the transcoder's thread for every event accepted while the media server is on (before
    ///     the library processes it), so playback can end sessions reading a file that was just replaced or deleted.
    ///     Handlers must return at once and must not throw (exceptions are swallowed).
    /// </summary>
    public event Action<MediaFileEvent>? Observed;

    /// <summary> Events accepted into the queue. </summary>
    public long Accepted => Interlocked.Read(ref _accepted);

    /// <summary> Events dropped because the media server was off. </summary>
    public long DroppedWhileDisabled => Interlocked.Read(ref _droppedDisabled);

    /// <summary> Events dropped because the queue was full. </summary>
    public long DroppedFull => Interlocked.Read(ref _droppedFull);

    /// <inheritdoc/>
    public IDisposable? BeginFileWrite(params string[] paths)
    {
        if (!_feature.IsEnabled) return null;
        try { return _activity.BeginWrite(paths); }
        catch (ArgumentException) { return null; }
    }

    /// <inheritdoc/>
    public void FileReplaced(string oldPath, string newPath) => Enqueue(MediaFileEventKind.Replaced, oldPath, newPath);

    /// <inheritdoc/>
    public void FileReplaced(string oldPath, string newPath, ReplacementVersions versions)
        => Enqueue(MediaFileEventKind.Replaced, oldPath, newPath, versions: versions);

    /// <inheritdoc/>
    public void ReplacementRenamed(string originalPath, string placedPath, string renamedPath)
        => Enqueue(MediaFileEventKind.Replaced, placedPath, renamedPath, originalPath);

    /// <inheritdoc/>
    public void OutputProduced(string sourcePath, string outputPath) => Enqueue(MediaFileEventKind.OutputProduced, sourcePath, outputPath);

    /// <inheritdoc/>
    public void FileDeleted(string path) => Enqueue(MediaFileEventKind.Deleted, path, null);

    private void Enqueue(MediaFileEventKind kind, string? path, string? otherPath, string? originalPath = null, ReplacementVersions? versions = null)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || (kind != MediaFileEventKind.Deleted && string.IsNullOrEmpty(otherPath))) return;
            if (!_feature.IsEnabled)
            {
                Interlocked.Increment(ref _droppedDisabled);
                return;
            }
            var item = new MediaFileEvent(kind, path, otherPath, _time.GetUtcNow().UtcDateTime)
            {
                OriginalPath = originalPath,
                Versions = versions,
                PendingWrite = kind switch
                {
                    MediaFileEventKind.Replaced when originalPath != null => _activity.BeginWrite(originalPath, path, otherPath!),
                    MediaFileEventKind.Replaced => _activity.BeginWrite(path, otherPath!),
                    MediaFileEventKind.OutputProduced => _activity.BeginWrite(otherPath!),
                    _ => _activity.BeginWrite(path),
                },
            };
            if (_channel.Writer.TryWrite(item))
                Interlocked.Increment(ref _accepted);
            else
            {
                item.PendingWrite.Dispose();
                Interlocked.Increment(ref _droppedFull);
            }
            try { Observed?.Invoke(item); }
            catch { /* an observer must never fail the transcoder */ }
        }
        catch
        {
            // Never throw into the transcoder; the next scan recovers.
            Interlocked.Increment(ref _droppedFull);
        }
    }
}
