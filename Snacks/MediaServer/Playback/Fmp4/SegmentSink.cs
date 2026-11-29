namespace Snacks.MediaServer.Playback.Fmp4;

/// <summary> What happened to an init segment handed to an <see cref="ISegmentSink"/>. </summary>
public enum InitWriteOutcome
{
    /// <summary> No init existed; this one was stored. </summary>
    Written,

    /// <summary> An init existed and is byte-identical (the expected case across runs). </summary>
    Identical,

    /// <summary> An init existed with different bytes but the same fourcc, timescale and decoder configuration. </summary>
    Compatible,

    /// <summary> An init existed whose sample entry or decoder configuration differs: this run's segments must not be mixed in. </summary>
    Incompatible,
}

/// <summary> One finished segment the splitter hands to its sink: a single <c>moof</c> + <c>mdat</c>. </summary>
public sealed class SegmentWrite
{
    private readonly Func<Stream, CancellationToken, Task> _writer;

    internal SegmentWrite(int index, long length, SplitSegmentInfo info, Func<Stream, CancellationToken, Task> writer)
    {
        Index   = index;
        Length  = length;
        Info    = info;
        _writer = writer;
    }

    /// <summary> Plan segment index. </summary>
    public int Index { get; }

    /// <summary> Total bytes (<c>moof</c> + <c>mdat</c>). </summary>
    public long Length { get; }

    /// <summary> Timing and size facts of the segment. </summary>
    public SplitSegmentInfo Info { get; }

    /// <summary> Writes the segment's bytes to <paramref name="destination"/>. Call at most once. </summary>
    /// <param name="destination"> The target stream. </param>
    /// <param name="cancellationToken"> Cancels the copy. </param>
    public Task WriteToAsync(Stream destination, CancellationToken cancellationToken) => _writer(destination, cancellationToken);
}

/// <summary>
///     Where a <see cref="BoxSplitter"/> puts what it produces. Implementations must make every file appear atomically
///     (write to a temporary name, then rename) so a reader never sees a partial segment.
/// </summary>
public interface ISegmentSink
{
    /// <summary> Stores or verifies the run's init segment (<c>ftyp</c> + <c>moov</c>). </summary>
    /// <param name="init"> The init bytes exactly as the producer wrote them. </param>
    /// <param name="info"> The parsed init. </param>
    /// <param name="cancellationToken"> Cancels the write. </param>
    ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken);

    /// <summary> Stores one finished segment. </summary>
    /// <param name="segment"> The segment. </param>
    /// <param name="cancellationToken"> Cancels the write. </param>
    ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken);

    /// <summary>
    ///     The producer has decoded its source up to <paramref name="sourceSeconds"/> (source time) while it
    ///     decodes a lead before its first segment — progress that writes nothing yet. Optional (no-op by default).
    /// </summary>
    /// <param name="sourceSeconds"> Source time of the last frame decoded. </param>
    void DecodeProgress(double sourceSeconds) { }

    /// <summary>
    ///     The work has just been sent to its producer (a cluster node): what came before — this host's own preparation, a media-source
    ///     token, a burn-in subtitle file — was not the producer's time. Optional (no-op by default).
    /// </summary>
    void Dispatched() { }
}

/// <summary>
///     An <see cref="ISegmentSink"/> over one directory: <c>init.mp4</c> and <c>{n}.m4s</c>, each written to a hidden
///     temporary file in the same directory and renamed into place. An existing init is compared, never
///     replaced.
/// </summary>
public sealed class DirectorySegmentSink : ISegmentSink
{
    /// <summary> Suffix of in-progress files (a cache cleans <c>*.partial</c> at startup). </summary>
    public const string PartialSuffix = ".partial";

    /// <summary> Creates the sink, creating <paramref name="directory"/> when needed. </summary>
    /// <param name="directory"> Output directory. </param>
    /// <param name="initName"> Init file name. </param>
    public DirectorySegmentSink(string directory, string initName = "init.mp4")
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Directory.CreateDirectory(directory);
        DirectoryPath = directory;
        InitPath      = Path.Combine(directory, initName);
    }

    /// <summary> The output directory. </summary>
    public string DirectoryPath { get; }

    /// <summary> Absolute path of the init segment. </summary>
    public string InitPath { get; }

    /// <summary> Absolute path of segment <paramref name="index"/>. </summary>
    /// <param name="index"> Plan segment index. </param>
    public string SegmentPath(int index) => Path.Combine(DirectoryPath, index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".m4s");

    /// <summary>
    ///     Test seam: invoked after the existence check, while the init's temporary file is
    ///     open and before it is published — another producer's init can appear there. Null in production.
    /// </summary>
    internal Action? BeforeInitPublish { get; set; }

    /// <inheritdoc/>
    public async ValueTask<InitWriteOutcome> WriteInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(init);
        ArgumentNullException.ThrowIfNull(info);
        if (File.Exists(InitPath)) return await CompareInitAsync(init, info, cancellationToken).ConfigureAwait(false);
        // Published compare-and-swap — the rename never replaces an init another producer published
        // in the meantime; a loser compares against the winner's bytes instead of overwriting them.
        var hook = BeforeInitPublish;
        if (await WriteAtomicallyAsync(InitPath, (stream, ct) => { hook?.Invoke(); return stream.WriteAsync(init, ct).AsTask(); }, cancellationToken, overwrite: false).ConfigureAwait(false))
            return InitWriteOutcome.Written;
        return await CompareInitAsync(init, info, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<InitWriteOutcome> CompareInitAsync(byte[] init, Fmp4InitInfo info, CancellationToken cancellationToken)
    {
        var existing = await File.ReadAllBytesAsync(InitPath, cancellationToken).ConfigureAwait(false);
        if (existing.AsSpan().SequenceEqual(init)) return InitWriteOutcome.Identical;
        try
        {
            return Fmp4InitParser.Parse(existing).IsCompatibleWith(info) ? InitWriteOutcome.Compatible : InitWriteOutcome.Incompatible;
        }
        catch (InvalidDataException)
        {
            return InitWriteOutcome.Incompatible;
        }
    }

    /// <inheritdoc/>
    public ValueTask WriteSegmentAsync(SegmentWrite segment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return new ValueTask(WriteAtomicallyAsync(SegmentPath(segment.Index), segment.WriteToAsync, cancellationToken));
    }

    /// <summary> Writes <paramref name="path"/> through a hidden temporary sibling and a rename (overwriting). </summary>
    /// <param name="path"> Final path. </param>
    /// <param name="write"> Writes the content. </param>
    /// <param name="cancellationToken"> Cancels the write (the temporary file is removed). </param>
    public static Task WriteAtomicallyAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken)
        => WriteAtomicallyAsync(path, write, cancellationToken, overwrite: true);

    /// <summary>
    ///     Writes <paramref name="path"/> through a hidden temporary sibling and a rename; with <paramref name="overwrite"/> false
    ///     the rename never replaces an existing file (returns false then, the temporary removed).
    /// </summary>
    /// <param name="path"> Final path. </param>
    /// <param name="write"> Writes the content. </param>
    /// <param name="cancellationToken"> Cancels the write (the temporary file is removed). </param>
    /// <param name="overwrite"> Whether an existing file at <paramref name="path"/> is replaced. </param>
    public static async Task<bool> WriteAtomicallyAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken, bool overwrite)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(write);
        var directory = Path.GetDirectoryName(path)!;
        var temp      = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..12] + PartialSuffix);
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await write(stream, cancellationToken).ConfigureAwait(false);
            }
            if (overwrite)
            {
                File.Move(temp, path, overwrite: true);
                return true;
            }
            try
            {
                File.Move(temp, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(temp);
                return false;
            }
        }
        catch
        {
            try { File.Delete(temp); } catch { /* best effort */ }
            throw;
        }
    }
}
