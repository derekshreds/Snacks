using System.Collections.Concurrent;
using System.Diagnostics;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;

namespace Snacks.MediaServer.Playback.Engine;

/// <summary> Tunables of <see cref="LocalChunkExecutor"/>. </summary>
public sealed class LocalChunkExecutorOptions
{
    /// <summary>
    ///     Priority of playback ffmpeg processes (above normal, where the system allows it without a privilege):
    ///     <c>AboveNormal</c> on Windows; on macOS and Linux raising a priority needs a privilege, so playback ffmpeg keeps the
    ///     server's priority (nice 0) and no call is made — batch encodes are lowered instead (<see cref="Sessions.BatchPriorityController"/>).
    /// </summary>
    public ProcessPriorityClass? Priority { get; set; } = OperatingSystem.IsWindows() ? ProcessPriorityClass.AboveNormal : null;

    /// <summary>
    ///     Directory for the FIFO of single-demux runs and for splitter spill files; <see langword="null"/> = the system
    ///     temp directory. The engine points it at the transcode cache.
    /// </summary>
    public string? WorkDirectory { get; set; }

    /// <summary> Segment payload a splitter keeps in memory before spilling (per output). </summary>
    public long SplitterMemoryLimitBytes { get; set; } = 16L << 20;

    /// <summary>
    ///     The device of this host's GPU vendor encoder (the probe's <c>PlaybackEnvironment.DeviceOf</c>); null
    ///     = none (VAAPI and Quick Sync then open the transcoder's default render node).
    /// </summary>
    public Func<string, PlaybackEncoderDevice?>? EncoderDevice { get; set; }
}

/// <summary>
///     Runs <see cref="ChunkWork"/> as ffmpeg processes on this host: argv from <see cref="FfmpegPlaybackArgs"/> (never a
///     shell), stdout re-packed by the box splitter into the engine's sinks (atomic files), stderr captured with a bound,
///     the exit code and splitter issues mapped to an outcome. Every process is killed on cancellation and on disposal,
///     and the executor always waits for it to exit (<see cref="PlaybackFfmpegRunner"/>).
/// </summary>
public sealed class LocalChunkExecutor : IChunkExecutor, IAsyncDisposable, IDisposable
{
    private readonly LocalChunkExecutorOptions _options;
    private readonly IBurnInSubtitleSource? _subtitles;
    private readonly IPlaybackBinaries _binaries;
    private readonly CancellationTokenSource _disposing = new();
    private readonly ConcurrentDictionary<int, string> _live = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly ConcurrentQueue<int> _started = new();
    private int _disposed;

    /// <summary> Creates the executor. </summary>
    /// <param name="options"> Tunables (defaults when omitted). </param>
    /// <param name="subtitles"> Per-chunk subtitle files of burn-in rungs; without it a burn-in chunk fails. </param>
    /// <param name="binaries"> The ffmpeg to run (default <see cref="PlaybackBinaries.Default"/>, the transcoder's resolution). </param>
    public LocalChunkExecutor(LocalChunkExecutorOptions? options = null, IBurnInSubtitleSource? subtitles = null, IPlaybackBinaries? binaries = null)
    {
        _options   = options ?? new LocalChunkExecutorOptions();
        _subtitles = subtitles;
        _binaries  = binaries ?? PlaybackBinaries.Default;
    }

    /// <inheritdoc/>
    public string Name => "local";

    /// <summary> Process ids of the ffmpeg processes running now. </summary>
    public IReadOnlyCollection<int> RunningProcessIds => _live.Keys.ToArray();

    /// <summary> Process ids of the most recent ffmpeg processes started (last 256; diagnostics and tests). </summary>
    internal IReadOnlyCollection<int> StartedProcessIds => _started.ToArray();

    private string Ffmpeg => _binaries.Ffmpeg;

    /// <inheritdoc/>
    public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(primary);
        if ((work.Secondary == null) != (secondary == null))
            throw new ArgumentException("A second sink is required exactly when the work has a secondary rendition.", nameof(secondary));
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var task = RunAsync(work, primary, secondary, cancellationToken);
        _running.TryAdd(task, 0);
        _ = task.ContinueWith(t => _running.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task<ChunkOutcome> RunAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
        string? fifo = null;
        BurnInChunk? subtitles = null;
        IReadOnlyList<PlaybackSideFile> sideFiles = [];
        int? pid = null;
        try
        {
            // The version the plan, index and cache key were made for must still be the file on disk: a file replaced in
            // place (same name) before the library noticed would mix old and new content under one key.
            if (SourceDiffers(work.Primary.Input) is { } changed) return ChunkOutcome.Changed(changed);
            if (work.Primary.Transcode?.BurnIn is { } burnIn)
            {
                // The chunk's own re-timed .sup, covering its first OUTPUT frame (the start boundary, not the seek
                // point a fixed plan's preroll or a sub-boundary start decodes from) through the end it reads to.
                if (_subtitles == null) return ChunkOutcome.Failure("burn-in subtitles are not available on this executor", clock.ElapsedMilliseconds);
                var plan = work.Plan;
                var from = plan.Boundaries[work.Start] + plan.Origin;
                // Through the latest frame the chunk's input decodes (a preroll seek reads past the stop).
                var to   = FfmpegPlaybackArgs.ChunkReadEnd(plan, work.Start, work.End - work.Start, work.SeekPreroll);
                subtitles = await _subtitles.PrepareChunkAsync(work.Primary.Input, burnIn, from, to, ScratchOf(work), work.Id, linked.Token).ConfigureAwait(false);
            }
            // A sequential run's long forced-keyframe list goes through a file (FFmpeg 7.0 and later read option values from
            // files); a build that cannot keeps it on the command line.
            var optionFiles = work.Sequential && work.Primary.Kind == RenditionKind.VideoTranscode
                              && await PlaybackBinaries.SupportsOptionFilesAsync(Ffmpeg, linked.Token).ConfigureAwait(false);
            var run = Build(work, subtitles, optionFiles, out fifo);
            sideFiles = run.SideFiles;
            foreach (var file in sideFiles) await File.WriteAllTextAsync(file.Path, file.Content, System.Text.Encoding.ASCII, linked.Token).ConfigureAwait(false);
            var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, run, primary, linked.Token, secondary, fifo, _options.Priority,
                onStarted: id =>
                {
                    pid = id;
                    _live[id] = work.Id;
                    _started.Enqueue(id);
                    while (_started.Count > 256 && _started.TryDequeue(out _)) { }
                },
                onDecoded: primary.DecodeProgress).ConfigureAwait(false);

            var issues = result.Primary.Issues.Concat(result.Secondary?.Issues ?? []).ToList();
            if (issues.Count == 0) return new ChunkOutcome(ChunkOutcomeKind.Completed, null, issues, result.ExitCode, result.StandardError, clock.ElapsedMilliseconds);
            var error = string.Join("; ", issues.Select(i => i.Kind + ": " + i.Message)).Trim();
            return new ChunkOutcome(ChunkOutcomeKind.Failed, error.Length <= 500 ? error : error[..500], issues, result.ExitCode, result.StandardError, clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return ChunkOutcome.Stopped(clock.ElapsedMilliseconds);
        }
        catch (BurnInUnavailableException ex)
        {
            // The burn-in subtitle cannot be burned in for good — not a retryable failure.
            return ChunkOutcome.Unavailable(ex.Message, clock.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Start failures (ffmpeg missing), sink I/O errors (disk full), argument errors: never thrown to the engine.
            return ChunkOutcome.Failure(ex.GetType().Name + ": " + ex.Message, clock.ElapsedMilliseconds);
        }
        finally
        {
            if (pid is { } id) _live.TryRemove(id, out _);
            if (fifo != null) try { File.Delete(fifo); } catch { /* runner removed it */ }
            // A side file a crash leaves behind is a scratch file the cache's startup cleanup removes (TranscodeCache.IsScratchName).
            foreach (var file in sideFiles) try { File.Delete(file.Path); } catch { /* the cache's startup cleanup removes it */ }
            if (subtitles != null) try { File.Delete(subtitles.Path); } catch { /* the cache's startup cleanup removes it */ }
        }
    }

    /// <summary> Why <paramref name="input"/>'s file is not the version it names, or <see langword="null"/> when it is. </summary>
    /// <param name="input"> A playback input. </param>
    internal static string? SourceDiffers(Ffmpeg.PlaybackInput input)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(input.Path);
            if (!info.Exists) return "the source file is missing";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "the source file cannot be read: " + ex.Message;
        }
        if (info.Length != input.Version.Size || info.LastWriteTimeUtc.Ticks != input.Version.Mtime)
            return FormattableString.Invariant($"the source file changed on disk (size {info.Length} vs {input.Version.Size})");
        return null;
    }

    private string ScratchOf(ChunkWork work) => work.ScratchDirectory ?? _options.WorkDirectory ?? Path.GetTempPath();

    /// <summary> The ffmpeg run of <paramref name="work"/> (argv + splitter options), spill/FIFO under the work directory. </summary>
    private PlaybackRun Build(ChunkWork work, BurnInChunk? subtitles, bool optionFiles, out string? fifo)
    {
        fifo = null;
        var primary = work.Primary;
        var directory = ScratchOf(work);
        Directory.CreateDirectory(directory);
        PlaybackRun run;
        switch (primary.Kind)
        {
            case RenditionKind.VideoCopy when work.Secondary is { Audio: { } audio }:
                fifo = Path.Combine(directory, "." + work.Id + TranscodeCache.FifoSuffix);
                run  = FfmpegPlaybackArgs.DirectStreamRun(primary.Input, primary.Plan, work.Start, primary.VideoCopy!, audio, PlaybackBinaries.FileUrl(fifo));
                break;
            case RenditionKind.VideoCopy:
                run = FfmpegPlaybackArgs.VideoCopyRun(primary.Input, primary.Plan, work.Start, primary.VideoCopy!, work.End);
                break;
            case RenditionKind.VideoTranscode:
                // The plan with the index's seek points when the engine learned them; a sequential run reports its decode position
                // and reads its forced keyframes from a file.
                run = FfmpegPlaybackArgs.TranscodeChunk(primary.Input, work.Plan, work.Start, work.End - work.Start, primary.Transcode!, work.SeekPreroll, subtitles,
                                                        encoderDevice: _options.EncoderDevice?.Invoke(primary.Transcode!.Encoder),
                                                        decodeProgress: work.Sequential,
                                                        forcedKeyframesFile: optionFiles ? Path.Combine(directory, "." + work.Id + TranscodeCache.OptionFileSuffix) : null);
                break;
            case RenditionKind.Audio:
                run = FfmpegPlaybackArgs.AudioRun(primary.Input, primary.Plan, work.Start, primary.Audio!, work.End);
                break;
            default:
                throw new ArgumentException($"Unknown rendition kind {primary.Kind}.", nameof(work));
        }
        if (work.Secondary != null && run.Secondary == null)
            throw new ArgumentException("Only a copy video rendition can carry a secondary AAC output.", nameof(work));
        return run with
        {
            Splitter  = run.Splitter with { SpillDirectory = directory, MemoryLimitBytes = _options.SplitterMemoryLimitBytes },
            Secondary = run.Secondary == null ? null : run.Secondary with { SpillDirectory = directory, MemoryLimitBytes = _options.SplitterMemoryLimitBytes },
        };
    }

    /// <summary> Kills every running process and waits until each has exited. </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _disposing.Cancel();
        try { await Task.WhenAll(_running.Keys.ToArray()).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (TimeoutException) { /* the runner's finally kills synchronously; nothing more to do */ }
        _disposing.Dispose();
    }

    /// <inheritdoc/>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
