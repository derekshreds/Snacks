using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Music;

/// <summary> What a track is served as. </summary>
public enum MusicDelivery
{
    /// <summary> The original file, byte for byte. </summary>
    Original,

    /// <summary> A cached whole-file FLAC (lossless sources the client cannot play). </summary>
    Flac,

    /// <summary> A cached whole-file AAC-LC in MP4 with <c>+faststart</c> (lossy sources the client cannot play). </summary>
    Aac,
}

/// <summary> Tunables of <see cref="MusicTranscodeService"/>. </summary>
public sealed class MusicTranscodeOptions
{
    /// <summary> Music transcodes running at once (more wait). </summary>
    public int MaxConcurrent { get; init; } = 2;

    /// <summary> Music transcodes in flight (running or waiting) at most; another track answers <c>503 capacity</c>. </summary>
    public int MaxPending { get; init; } = 8;

    /// <summary> Longest one whole-file transcode may take. </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary> AAC bitrate (bits/s). </summary>
    public int AacBitrate { get; init; } = 256_000;
}

/// <summary> Too many music transcodes are queued right now (answer <c>503 capacity</c>). </summary>
public sealed class MusicTranscodeBusyException : Exception
{
    /// <summary> Creates the exception. </summary>
    public MusicTranscodeBusyException() : base("Too many music transcodes are queued.") { }
}

/// <summary>
///     Whole-file music transcodes for <c>GET /items/{id}/stream</c>: when the client's
///     <c>?codecs=</c> lacks the track's <b>probed</b> codec (never its extension), a lossless source (ALAC, PCM/AIFF/WAV,
///     APE, WavPack, DSD, TTA …) becomes FLAC (when the client plays FLAC) and anything else AAC-in-MP4 with
///     <c>+faststart</c>; the result is cached in the transcode cache (<c>f/music/{fileId}-{size}-{mtime}.{flac|m4a}</c>, so a
///     replaced file never reuses it), produced once per key (single-flight) with bounded concurrency, written atomically
///     (temp + rename) and served with Range. The source is leased while it is read. Music never uses HLS or sessions and
///     never counts against stream limits. Turning the media server off kills running transcodes; a transcode every
///     requester gave up on stops (its ffmpeg killed), and at most <see cref="MusicTranscodeOptions.MaxPending"/> are in
///     flight.
/// </summary>
public sealed class MusicTranscodeService
{
    /// <summary> Cache folder of music transcodes. </summary>
    public const string CacheKind = "music";

    /// <summary> Codecs (probed names) that are lossless. </summary>
    public static IReadOnlySet<string> LosslessCodecs { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "alac", "flac", "ape", "wavpack", "tta", "mlp", "truehd", "shorten", "wmalossless", "tak",
    };

    private readonly PlaybackEngine          _engine;
    private readonly PlaybackLeaseRegistry   _leases;
    private readonly MusicTranscodeOptions   _options;

    /// <summary> The AAC transcode's bitrate (bits/s). </summary>
    public int AacBitrate => _options.AacBitrate;
    private readonly ILogger<MusicTranscodeService> _logger;
    private readonly IPlaybackBinaries       _binaries;
    private readonly SemaphoreSlim           _slots;
    private readonly SharedFlights<string, string> _inflight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Process> _running = new();
    private CancellationTokenSource _lifetime = new();
    private long _runs;

    /// <summary> Creates the service. </summary>
    /// <param name="engine"> The playback engine (its cache holds the outputs). </param>
    /// <param name="leases"> Source leases. </param>
    /// <param name="feature"> The media server switch (off → running transcodes are killed). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="binaries"> The ffmpeg to run (default <see cref="PlaybackBinaries.Default"/>, the transcoder's). </param>
    public MusicTranscodeService(PlaybackEngine engine, PlaybackLeaseRegistry leases, MediaServerFeature feature, MusicTranscodeOptions options,
                                 ILogger<MusicTranscodeService> logger, IPlaybackBinaries? binaries = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(leases);
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _engine  = engine;
        _leases  = leases;
        _options  = options;
        _logger   = logger;
        _binaries = binaries ?? PlaybackBinaries.Default;
        _slots    = new SemaphoreSlim(Math.Max(1, options.MaxConcurrent));
        feature.StateChanged += (_, args) =>
        {
            if (args.Current == MediaServerState.On) return;
            var old = Interlocked.Exchange(ref _lifetime, new CancellationTokenSource());
            try { old.Cancel(); } catch (ObjectDisposedException) { }
        };
    }

    /// <summary> Pins a cached output against eviction while a response reads it. </summary>
    /// <param name="path"> The output path from <see cref="GetAsync"/>. </param>
    public IDisposable Pin(string path) => _engine.Cache.Pin(path);

    /// <summary> ffmpeg runs started since the server started (tests: single-flight). </summary>
    internal long Runs => Interlocked.Read(ref _runs);

    /// <summary> Processes running now. </summary>
    internal int Running => _running.Count;

    /******************************************************************
     *  Decision
     ******************************************************************/

    /// <summary>
    ///     How to serve a track whose first audio stream has <paramref name="probedCodec"/> to a client that plays
    ///     <paramref name="clientCodecs"/> (<see langword="null"/> = the client did not say: the original; no probed codec:
    ///     the original too — there is nothing to judge by).
    /// </summary>
    /// <param name="probedCodec"> ffprobe codec name of the track's audio. </param>
    /// <param name="clientCodecs"> <c>?codecs=</c>, or null. </param>
    public static MusicDelivery Decide(string? probedCodec, IReadOnlyCollection<string>? clientCodecs)
    {
        var codec = Family(probedCodec);
        // No list, or no probed codec to judge by (a file the probe could not read): the original, as before.
        if (clientCodecs == null || codec.Length == 0) return MusicDelivery.Original;
        if (clientCodecs.Contains(codec, StringComparer.OrdinalIgnoreCase)) return MusicDelivery.Original;
        return IsLossless(probedCodec) && clientCodecs.Contains("flac", StringComparer.OrdinalIgnoreCase) ? MusicDelivery.Flac : MusicDelivery.Aac;
    }

    /// <summary> Whether a probed codec is lossless (incl. every <c>pcm_*</c> and <c>dsd_*</c>). </summary>
    /// <param name="probedCodec"> ffprobe codec name. </param>
    public static bool IsLossless(string? probedCodec)
    {
        var name = (probedCodec ?? "").Trim().ToLowerInvariant();
        return LosslessCodecs.Contains(name) || name.StartsWith("pcm_", StringComparison.Ordinal) || name.StartsWith("dsd_", StringComparison.Ordinal);
    }

    /// <summary> The client-facing name of a probed codec (<c>mp3float</c> → <c>mp3</c>; PCM stays <c>pcm_*</c>). </summary>
    private static string Family(string? probedCodec)
    {
        var name = (probedCodec ?? "").Trim().ToLowerInvariant();
        return name switch
        {
            "mp3float" or "mp3" => "mp3",
            "aac" or "aac_latm" => "aac",
            _ => name,
        };
    }

    /// <summary> The probed codec of a track's first audio stream, or null. </summary>
    /// <param name="file"> The track's file. </param>
    public static string? ProbedCodec(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StoredJson.DeserializeList<StoredAudioStream>(file.AudioStreamsJson).FirstOrDefault()?.Codec;
    }

    /// <summary> MIME type of a delivery's output. </summary>
    /// <param name="delivery"> Flac or Aac. </param>
    public static string ContentType(MusicDelivery delivery) => delivery == MusicDelivery.Flac ? "audio/flac" : "audio/mp4";

    /******************************************************************
     *  Transcode
     ******************************************************************/

    /// <summary>
    ///     The cached output of <paramref name="file"/> as <paramref name="delivery"/>, transcoding it first when missing.
    ///     Concurrent callers for the same key share one ffmpeg run; a caller that cancels stops waiting, not the run.
    /// </summary>
    /// <param name="file"> The track's file (from the profile's policy). </param>
    /// <param name="delivery"> Flac or Aac. </param>
    /// <param name="cancellationToken"> The request's abort. </param>
    /// <exception cref="InvalidOperationException"> The transcode failed. </exception>
    public async Task<string> GetAsync(LibraryFile file, MusicDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (delivery == MusicDelivery.Original) throw new ArgumentException("Nothing to transcode.", nameof(delivery));
        var directory = _engine.Cache.FilesDirectory(CacheKind);
        var target = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture,
            $"{file.Id}-{file.Size}-{file.Mtime}.{(delivery == MusicDelivery.Flac ? "flac" : "m4a")}"));
        if (File.Exists(target))
        {
            _engine.Cache.Touch(target);
            return target;
        }

        return await _inflight.RunAsync(target, token => TranscodeOnceAsync(file, delivery, target, token), cancellationToken,
                                        Volatile.Read(ref _lifetime).Token, Math.Max(1, _options.MaxPending), () => new MusicTranscodeBusyException())
                              .ConfigureAwait(false);
    }

    private async Task<string> TranscodeOnceAsync(LibraryFile file, MusicDelivery delivery, string target, CancellationToken lifetime)
    {
        await _slots.WaitAsync(lifetime).ConfigureAwait(false);
        try
        {
            if (File.Exists(target)) return target;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N")[..12] + ".partial");
            using var lease = _leases.Acquire(file.Path, file.Size, file.Mtime);
            var args = Arguments(file, delivery, temp, ProbedCodec(file));
            var watch = Stopwatch.StartNew();
            try
            {
                await RunAsync(args, lifetime).ConfigureAwait(false);
                var size = new FileInfo(temp).Length;
                if (size == 0) throw new InvalidOperationException("The music transcode produced no output.");
                File.Move(temp, target, overwrite: true);
                _engine.Cache.Record(target, size);
                _engine.RequestTrim();                             // off this thread
                _logger.LogInformation("Music transcode of file {FileId} to {Delivery}: {Bytes} bytes in {Ms} ms", file.Id, delivery, size, watch.ElapsedMilliseconds);
                return target;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort; the cache cleans *.partial at start */ }
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary> The ffmpeg argv (no shell; <c>file:</c> URLs; first audio stream only, tags kept, no cover art). </summary>
    internal FfmpegArgumentList Arguments(LibraryFile file, MusicDelivery delivery, string output, string? probedCodec)
    {
        var args = new FfmpegArgumentList()
            .Add("-hide_banner").Add("-nostdin").Add("-loglevel", "error").Add("-y")
            .Add("-i", PlaybackBinaries.FileUrl(file.Path))
            .Add("-map", "0:a:0").Add("-map_metadata", "0").Add("-vn").Add("-sn").Add("-dn");
        if (delivery == MusicDelivery.Flac)
        {
            // DSD runs at MHz rates FLAC cannot carry: 176.4 kHz PCM keeps it lossless in practice.
            if ((probedCodec ?? "").StartsWith("dsd_", StringComparison.OrdinalIgnoreCase)) args.Add("-ar", "176400");
            args.Add("-c:a", "flac").Add("-compression_level", "5").Add("-f", "flac");
        }
        else
        {
            args.Add("-c:a", "aac").Add("-b:a", _options.AacBitrate.ToString(CultureInfo.InvariantCulture))
                .Add("-movflags", "+faststart").Add("-f", "mp4");
        }
        return args.Add(PlaybackBinaries.FileUrl(output));
    }

    private async Task RunAsync(FfmpegArgumentList args, CancellationToken lifetime)
    {
        // One MediaProcess run, tracked while it runs (Running), bounded by the timeout and the module's lifetime.
        var run = await MediaProcess.RunAsync(new ProcessSpec
        {
            FileName = _binaries.Ffmpeg, Arguments = args.Arguments, Timeout = _options.Timeout, StandardErrorLimit = 4096,
            Started = process =>
            {
                Interlocked.Increment(ref _runs);
                _running[process.Id] = process;
            },
            Ended = process => _running.TryRemove(process.Id, out _),
        }, lifetime).ConfigureAwait(false);
        if (run.End != MediaProcessEnd.Exited)
        {
            lifetime.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The music transcode timed out.");
        }
        if (run.ExitCode != 0)
        {
            var tail = run.StandardError.Length > 400 ? run.StandardError[^400..] : run.StandardError;
            _logger.LogWarning("Music transcode failed (exit {Code}): {Error}", run.ExitCode, tail.Trim());
            throw new InvalidOperationException("The music transcode failed.");
        }
    }
}
