using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.Services;

namespace Snacks.MediaServer.Playback.Subtitles;

/// <summary> Tunables of <see cref="VttService"/>. </summary>
public sealed class VttOptions
{
    /// <summary> Overrides the metadata directory (tests). </summary>
    internal string? MetadataPathOverride { get; set; }

    /// <summary> How long one extraction may take (embedded tracks are demuxed from the whole file). </summary>
    public TimeSpan ExtractionTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> Extractions running at once. </summary>
    public int MaxConcurrentExtractions { get; set; } = 2;

    /// <summary> Extractions in flight (running or waiting for a slot) at most; more answer <c>503 capacity</c>. </summary>
    public int MaxPendingExtractions { get; set; } = 8;

    /// <summary> Largest WebVTT accepted per track (a runaway or binary track is refused). </summary>
    public long MaxTrackBytes { get; set; } = 32L << 20;

    /// <summary> Most font attachments of one file offered to a player (an anime release carries 5–40). </summary>
    public int MaxFonts { get; set; } = 64;

    /// <summary> Largest font attachment served (bytes; CJK fonts reach 15–20 MB). </summary>
    public long MaxFontBytes { get; set; } = 32L << 20;

    /// <summary> Most bytes of fonts one file offers together. </summary>
    public long MaxFontsTotalBytes { get; set; } = 128L << 20;

    /// <summary> Largest image (PGS) track extracted for burn-in (a feature's track is tens of MB). </summary>
    public long MaxImageTrackBytes { get; set; } = 512L << 20;

    /// <summary>
    ///     How long a conversion that failed for good (ffmpeg refused the track, a linked or missing sidecar …) is
    ///     remembered per file version and track: requests in that time fail at once instead of converting again.
    /// </summary>
    public TimeSpan FailureMemory { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Sidecar cue times are shifted by the video's container start time: sidecars are authored against the 0-based
    ///     clock desktop players show (mpv <c>--rebase-start-time</c>, VLC), while <c>t</c> is source PTS. Embedded tracks
    ///     already carry source PTS (<c>-copyts</c>).
    /// </summary>
    public bool ShiftSidecarsByStartTime { get; set; } = true;

    /// <summary>
    ///     How far before a burn-in chunk's first frame a seeked window extraction starts reading (the display sets
    ///     that define the screen there — the last epoch start — are normally within a caption's length of it).
    /// </summary>
    public double ImageWindowLeadSeconds { get; set; } = 30;

    /// <summary>
    ///     How far past a burn-in chunk's read end a window extraction reads (an input <c>-t</c> counts from where
    ///     the seek lands, up to a GOP before its target, so the tail also covers a long GOP).
    /// </summary>
    public double ImageWindowTailSeconds { get; set; } = 20;

    /// <summary> Window extractions that may run at once (outside the whole-track slots: they are small and urgent). </summary>
    public int MaxConcurrentImageWindows { get; set; } = 4;

    /// <summary> Bound of one window extraction. </summary>
    public TimeSpan ImageWindowTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     The lead of a second window read when the first does not define the screen at the chunk's first frame (it began
    ///     inside an epoch, or holds no epoch start before that frame). A caption on screen for longer than this without any
    ///     display set is not a real track (Blu-ray captions last seconds, forced signs well under a minute). 90 s: a 180 s
    ///     window of a 4K remux (≈ 40 Mb/s, ≈ 0.9 GB) adds 1–2 s to a cold tone-map + burn-in start.
    /// </summary>
    public double ImageWindowRetryLeadSeconds { get; set; } = 90;

    /// <summary> The most a window extraction may write (ffmpeg <c>-fs</c>); a larger window is not used. </summary>
    public long MaxImageWindowBytes { get; set; } = 32L << 20;

    /// <summary>
    ///     Whole-track image extractions running at once — their own slot, never one of the text conversions'
    ///     <see cref="MaxConcurrentExtractions"/> (two forced-PGS remuxes on a NAS can hold both for minutes).
    /// </summary>
    public int MaxConcurrentImageExtractions { get; set; } = 1;

    /// <summary>
    ///     The slowest read a whole-track image extraction is allowed — its bound is the
    ///     larger of <see cref="ExtractionTimeout"/> and the file's size at this rate (80 GB at 20 MB/s ≈ 67 min), so a large
    ///     remux on a slow share is not cut off and read again from its start after every timeout.
    /// </summary>
    public long MinImageExtractionBytesPerSecond { get; set; } = 20L << 20;
}

/// <summary> A text subtitle could not be provided. </summary>
public class SubtitleUnavailableException : Exception
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> Why. </param>
    public SubtitleUnavailableException(string message) : base(message) { }
}

/// <summary>
///     A text subtitle that cannot be provided for this file version — ffmpeg refused the track, the sidecar is a link, is
///     missing or too large — as opposed to a busy or slow conversion: the route answers <c>404</c>, not <c>503</c>, so
///     clients do not retry it.
/// </summary>
public sealed class SubtitleFailedException : SubtitleUnavailableException
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> Why. </param>
    public SubtitleFailedException(string message) : base(message) { }
}

/// <summary> A conversion ran past its bound (an image track's timeout is remembered, not retried at once). </summary>
public sealed class SubtitleTimeoutException : SubtitleUnavailableException
{
    /// <summary> Creates the exception. </summary>
    /// <param name="message"> Why. </param>
    public SubtitleTimeoutException(string message) : base(message) { }
}

/// <summary> Too many subtitle conversions are queued right now (answer <c>503 capacity</c>). </summary>
public sealed class SubtitleBusyException : SubtitleUnavailableException
{
    /// <summary> Creates the exception. </summary>
    public SubtitleBusyException() : base("Too many subtitle conversions are queued.") { }
}

/// <summary>
///     Text subtitles → WebVTT, once per (file version, subtitle id, timeline), stored under
///     <c>{metadataPath}/subtitles/{id%256:x2}/{fileId}-{size}-{mtime}-{subtitleId}[-o{shift µs}].vtt</c> and served by the
///     session layer as <c>text/vtt</c>. Cue times are the playback's time (source PTS minus its timeline shift).
/// </summary>
/// <remarks>
///     <para><b>Converter choice: ffmpeg <c>-c:s webvtt</c> + a C# sanitizer.</b> ffmpeg was validated in Chrome
///     (it parsed SRT and ASS output; bold/italic kept, line breaks kept), handles SRT, ASS/SSA, mov_text and WebVTT
///     with one code path and reads embedded tracks of any container; <see cref="WebVttSanitizer"/> fixes what it leaves
///     (escaping, SRT font tags, ASS drawings). A C#-only converter would still need ffmpeg to demux embedded tracks.</para>
///     <para><b>Timeline.</b> Embedded tracks: <c>-copyts</c> keeps source PTS (a file starting at 1.4 s gets cues at
///     1.4 s + cue time, matching what Chromium shows for Direct Play). Sidecars: shifted by the container start time
///     (<see cref="VttOptions.ShiftSidecarsByStartTime"/>; <c>-itsoffset</c>). An HLS playback whose time starts at the
///     file (MPEG-TS …, <c>SegmentPlan.Origin</c>) gets every cue moved by that shift.</para>
///     <para><b>Cost and lifetime.</b> Embedded tracks need the whole file demuxed, so all text tracks of a file are
///     extracted in one ffmpeg pass on the first request for any of them; single-flight per file version, at most
///     <see cref="VttOptions.MaxConcurrentExtractions"/> at once (ffmpeg and the sanitizer both inside the slot) and
///     <see cref="VttOptions.MaxPendingExtractions"/> in flight. A conversion nobody waits for any more is cancelled and
///     its ffmpeg killed; every ffmpeg is killed when the media server is turned off or the host stops; partial outputs
///     are removed when the media server starts. The source is leased while ffmpeg reads it.</para>
///     <para><b>Image tracks.</b> A PGS track to burn in is extracted the same way — once per (file version, track),
///     <c>-c copy -f sup</c> with <c>-copyts</c>, in the same slots, leases and lifetime — and stored next to the WebVTT files
///     as <c>.sup</c> (<see cref="GetImageTrackAsync"/>); the burn-in chunks re-time their own copy of it.</para>
///     <para><b>Sidecars</b> must be scanner-recorded names in the video's own directory (no separators, no traversal)
///     and regular files: a symbolic link is refused (it could point outside the library). They are read here and handed
///     to ffmpeg as a private copy; non-UTF-8 sidecars are decoded as Windows-1252.</para>
/// </remarks>
public sealed class VttService
{
    /// <summary> Codecs (ffprobe names and sidecar formats) this service converts. </summary>
    public static IReadOnlySet<string> TextCodecs { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt", "ass", "ssa", "mov_text", "webvtt", "vtt", "text",
    };

    private readonly VttOptions _options;
    private readonly Func<string> _metadataPath;
    private readonly ILogger<VttService>? _logger;
    private readonly PlaybackLeaseRegistry? _leases;
    private readonly SharedFlights<string, bool> _flights = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTime Until, string Message)> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Process> _running = new();
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _windowSlots;
    private readonly SemaphoreSlim _imageSlots;
    private readonly ConcurrentDictionary<string, (DateTime Until, string Message)> _timeouts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Length, DateTime Written, bool Styled)> _styled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<SubtitleFont>> _fonts = new(StringComparer.Ordinal);
    private CancellationTokenSource _lifetime = new();
    private readonly IPlaybackBinaries _binaries;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="paths"> Media server paths. </param>
    /// <param name="settings"> Settings (metadata path). </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="feature"> The media server switch: off kills every conversion; on removes leftovers. </param>
    /// <param name="leases"> Source leases (a reader lease while ffmpeg reads a video: a transcoder replace stops it). </param>
    /// <param name="binaries"> The ffmpeg conversions and the ffprobe font listings run (default <see cref="PlaybackBinaries.Default"/>). </param>
    public VttService(MediaServerPaths paths, MediaServerSettingsStore settings, VttOptions options, ILogger<VttService> logger,
                      MediaServerFeature? feature = null, PlaybackLeaseRegistry? leases = null, IPlaybackBinaries? binaries = null)
        : this(options, () => options.MetadataPathOverride ?? paths.ResolveMetadataPath(settings.Current), logger, feature, leases, binaries) { }

    /// <summary> Test constructor. </summary>
    /// <param name="options"> Tunables. </param>
    /// <param name="metadataPath"> Resolves the metadata directory. </param>
    /// <param name="logger"> Optional logger. </param>
    /// <param name="feature"> Optional media server switch. </param>
    /// <param name="leases"> Optional source leases. </param>
    /// <param name="binaries"> The ffmpeg and ffprobe to run (default <see cref="PlaybackBinaries.Default"/>). </param>
    internal VttService(VttOptions options, Func<string> metadataPath, ILogger<VttService>? logger = null, MediaServerFeature? feature = null,
                        PlaybackLeaseRegistry? leases = null, IPlaybackBinaries? binaries = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metadataPath);
        _binaries     = binaries ?? PlaybackBinaries.Default;
        _options      = options;
        _metadataPath = metadataPath;
        _logger       = logger;
        _leases       = leases;
        _slots        = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentExtractions));
        _windowSlots  = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentImageWindows));
        _imageSlots   = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentImageExtractions));
        if (feature != null) feature.StateChanged += OnFeatureStateChanged;
    }

    /// <summary> The tunables (read-only use: the burn-in source reads its window leads from them). </summary>
    public VttOptions Options => _options;

    private string Ffmpeg => _binaries.Ffmpeg;

    /// <summary> Conversion processes running now (diagnostics, tests). </summary>
    internal int Running => _running.Count;

    /// <summary> Conversions in flight (diagnostics, tests). </summary>
    internal int InFlight => _flights.Count;

    /// <summary> Whether <paramref name="subtitle"/> is a text track this service converts. </summary>
    /// <param name="subtitle"> A stored subtitle track. </param>
    public static bool IsConvertible(StoredSubtitleStream subtitle)
        => subtitle is { ImageBased: false } && TextCodecs.Contains(subtitle.Codec ?? "");

    /// <summary> The WebVTT file of <paramref name="subtitle"/> on the source timeline (Direct Play). </summary>
    /// <param name="file"> The video. </param>
    /// <param name="subtitle"> One of its tracks. </param>
    /// <param name="cancellationToken"> Cancels this wait. </param>
    public Task<string> GetPathAsync(LibraryFile file, StoredSubtitleStream subtitle, CancellationToken cancellationToken)
        => GetPathAsync(file, subtitle, 0, cancellationToken);

    /// <summary>
    ///     The WebVTT file of <paramref name="subtitle"/> (a track of <paramref name="file"/>) for a playback whose time 0 is
    ///     source PTS <paramref name="timelineShift"/>, converting it on first use.
    /// </summary>
    /// <param name="file"> The video (resolved through the session's policy-checked version). </param>
    /// <param name="subtitle"> One of the file's stored subtitle tracks. </param>
    /// <param name="timelineShift"> The playback's <c>TimelineShift</c> (0 for Direct Play). </param>
    /// <param name="cancellationToken">
    ///     Cancels this wait; a conversion shared with other callers keeps running, one nobody waits for any more stops.
    /// </param>
    /// <exception cref="SubtitleFailedException"> Image-based, unknown codec, missing or linked sidecar, failed conversion (for good). </exception>
    /// <exception cref="SubtitleUnavailableException"> A conversion that timed out or was stopped (try again). </exception>
    /// <exception cref="SubtitleBusyException"> Too many conversions are queued. </exception>
    public async Task<string> GetPathAsync(LibraryFile file, StoredSubtitleStream subtitle, double timelineShift, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(subtitle);
        if (!IsConvertible(subtitle)) throw new SubtitleFailedException($"Subtitle {subtitle.Id} is not a text track.");
        if (!SafeId(subtitle.Id)) throw new SubtitleFailedException("Invalid subtitle id.");
        if (!double.IsFinite(timelineShift) || timelineShift < 0) throw new ArgumentOutOfRangeException(nameof(timelineShift));
        var target = TargetPath(file, subtitle.Id, timelineShift);
        if (File.Exists(target)) return target;

        var flight = $"{Version(file)}|{ShiftTag(timelineShift)}";
        var failure = $"{flight}|{subtitle.Id}";
        if (_failures.TryGetValue(failure, out var known))
        {
            if (known.Until > DateTime.UtcNow) throw new SubtitleFailedException(known.Message);
            _failures.TryRemove(failure, out _);
        }
        try
        {
            await ConvertAsync(file, subtitle, timelineShift, target, flight, cancellationToken).ConfigureAwait(false);
        }
        catch (SubtitleFailedException ex)
        {
            // Remembered per file version (a replaced file gets a new version), bounded in time and in number.
            if (_failures.Count >= 1024) _failures.Clear();
            _failures[failure] = (DateTime.UtcNow + _options.FailureMemory, ex.Message);
            throw;
        }
        if (File.Exists(target)) return target;
        throw new SubtitleFailedException($"Subtitle {subtitle.Id} could not be converted.");
    }

    private async Task ConvertAsync(LibraryFile file, StoredSubtitleStream subtitle, double timelineShift, string target, string flight, CancellationToken cancellationToken)
    {
        if (!string.Equals(subtitle.Source, "embedded", StringComparison.Ordinal))
        {
            await RunOnceAsync($"{flight}|{subtitle.Id}", token => ConvertSidecarAsync(file, subtitle, timelineShift, token), cancellationToken).ConfigureAwait(false);
            return;
        }
        if (subtitle.Index is not >= 0) throw new SubtitleFailedException($"Subtitle {subtitle.Id} has no stream index.");
        try
        {
            // One read of the file for every text track (embedded tracks need the whole file demuxed).
            await RunOnceAsync($"{flight}|embedded", token => ExtractEmbeddedAsync(file, null, timelineShift, token), cancellationToken).ConfigureAwait(false);
        }
        catch (SubtitleFailedException) when (!File.Exists(target))
        {
            // A track ffmpeg cannot convert fails the whole pass: convert the requested track on its own.
            await RunOnceAsync($"{flight}|{subtitle.Id}", token => ExtractEmbeddedAsync(file, subtitle, timelineShift, token), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary> Single-flight with waiter counting: shared by concurrent callers, cancelled when nobody waits any more. </summary>
    private Task RunOnceAsync(string key, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
        => _flights.RunAsync(key, async token => { await work(token).ConfigureAwait(false); return true; }, cancellationToken,
                             Volatile.Read(ref _lifetime).Token, Math.Max(1, _options.MaxPendingExtractions), () => new SubtitleBusyException());

    /******************************************************************
     *  Embedded tracks: one pass for all text tracks of a file (or one track)
     ******************************************************************/

    private async Task ExtractEmbeddedAsync(LibraryFile file, StoredSubtitleStream? only, double timelineShift, CancellationToken cancellationToken)
    {
        var tracks = only != null
            ? [only]
            : StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson)
                .Where(s => s.Source == "embedded" && s.Index is >= 0 && IsConvertible(s) && SafeId(s.Id))
                .ToList();
        if (tracks.Count == 0) return;
        var directory = Path.GetDirectoryName(TargetPath(file, tracks[0].Id, timelineShift))!;
        Directory.CreateDirectory(directory);
        RemoveOtherVersions(file);

        var temps = tracks.ToDictionary(t => t.Id, t => Path.Combine(directory, $".{file.Id}-{t.Id}-{Guid.NewGuid():N}{DirectorySegmentSink.PartialSuffix}"), StringComparer.Ordinal);
        var args = new FfmpegArgumentList()
            .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y")
            .Add("-copyts");                                                   // cue times stay source PTS (t)
        if (timelineShift != 0) args.Add("-itsoffset", Seconds(-timelineShift));   // … minus the playback's shift
        args.Add("-i", PlaybackBinaries.FileUrl(file.Path));
        foreach (var track in tracks)
        {
            args.Add("-map", "0:" + track.Index!.Value.ToString(CultureInfo.InvariantCulture))
                .Add("-c:s", "webvtt").Add("-f", "webvtt")
                .Add(PlaybackBinaries.FileUrl(temps[track.Id]));
        }
        try
        {
            await RunInSlotAsync(args, file, cancellationToken, async token =>
            {
                foreach (var track in tracks) await PublishAsync(temps[track.Id], TargetPath(file, track.Id, timelineShift), token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            foreach (var temp in temps.Values) TryDelete(temp);
        }
    }

    /******************************************************************
     *  Sidecars
     ******************************************************************/

    private async Task ConvertSidecarAsync(LibraryFile file, StoredSubtitleStream subtitle, double timelineShift, CancellationToken cancellationToken)
    {
        var name = subtitle.File;
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\')
            || string.IsNullOrEmpty(file.Directory))
            throw new SubtitleFailedException("The sidecar is not a plain file name in the video's directory.");
        var source = Path.Combine(file.Directory, name);
        if (!Path.IsPathFullyQualified(source)) throw new SubtitleFailedException("The sidecar file is missing.");
        // Never follow a link: a sidecar symlinked to a file outside the library would be served to every profile that can
        // see the title. The bytes are read here and ffmpeg only ever sees our private copy.
        if (CheckSidecar(source) is { } refused) throw new SubtitleFailedException(refused);

        var target    = TargetPath(file, subtitle.Id, timelineShift);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        RemoveOtherVersions(file);
        var output = Path.Combine(directory, $".{file.Id}-{subtitle.Id}-{Guid.NewGuid():N}{DirectorySegmentSink.PartialSuffix}");
        var copy   = Path.Combine(directory, $".{file.Id}-{subtitle.Id}-{Guid.NewGuid():N}{Path.GetExtension(name)}{DirectorySegmentSink.PartialSuffix}");
        try
        {
            byte[] bytes;
            await using (var stream = OpenSidecar(source))
            {
                if (stream.Length > _options.MaxTrackBytes) throw new SubtitleFailedException("The sidecar file is too large.");
                bytes = new byte[stream.Length];
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            // Swapped for a link while it was read: refuse what was read.
            if (CheckSidecar(source) is { } swapped) throw new SubtitleFailedException(swapped);

            // ffmpeg's text demuxers expect UTF-8: re-encode Windows-1252 (the common legacy encoding) first.
            if (LooksUtf8OrUnicode(bytes))
            {
                await File.WriteAllBytesAsync(copy, bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                await File.WriteAllTextAsync(copy, Encoding.GetEncoding(1252).GetString(bytes), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            }
            var args = new FfmpegArgumentList().Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y").Add("-copyts");
            var start = _options.ShiftSidecarsByStartTime ? file.StartTimeSeconds ?? 0 : 0;
            var offset = start - timelineShift;
            if (offset != 0) args.Add("-itsoffset", Seconds(offset));            // sidecar time 0 = the container start
            var format = Path.GetExtension(name).TrimStart('.').ToLowerInvariant() switch
            {
                "srt" => "srt", "ass" or "ssa" => "ass", "vtt" => "webvtt", _ => null,
            };
            if (format != null) args.Add("-f", format);                       // the original extension (the copy has another)
            args.Add("-i", PlaybackBinaries.FileUrl(copy))
                .Add("-map", "0:s:0").Add("-c:s", "webvtt").Add("-f", "webvtt")
                .Add(PlaybackBinaries.FileUrl(output));
            await RunInSlotAsync(args, (LibraryFile?)null, cancellationToken, token => PublishAsync(output, target, token)).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(output);
            TryDelete(copy);
        }
    }

    /******************************************************************
     *  Image tracks: the PGS sidecar of a burn-in rung
     ******************************************************************/

    /// <summary>
    ///     The PGS <c>.sup</c> of an image subtitle track for burn-in: extracted once per (file version, track) with
    ///     <c>-map 0:{index} -c copy -f sup</c> and <c>-copyts</c> (without it ffmpeg rebases the first display set to 0), or a
    ///     <c>.sup</c> sidecar copied from the video's folder (never through a link), checked to be well-formed
    ///     PGS, and stored as <c>subtitles/{id%256:x2}/{fileId}-{size}-{mtime}-{subtitleId}[-{sidecar version}].sup</c> on the
    ///     source clock. Single-flight, in the same slots, lease and lifetime as the text conversions (a whole-file demux).
    /// </summary>
    /// <param name="input"> The video (version + absolute path, from the session's policy-checked version). </param>
    /// <param name="subtitle"> The burn-in track (embedded stream index, or sidecar file name). </param>
    /// <param name="cancellationToken"> Cancels this wait; an extraction shared with other callers keeps running. </param>
    /// <exception cref="SubtitleFailedException"> Not extractable for good (no PGS, bad sidecar, malformed track). </exception>
    /// <exception cref="SubtitleUnavailableException"> Timed out, stopped or busy (try again). </exception>
    public async Task<string> GetImageTrackAsync(PlaybackInput input, BurnInSubtitle subtitle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(subtitle);
        if (!SafeId(subtitle.Id) || (subtitle.SidecarVersion != null && !SafeId(subtitle.SidecarVersion)))
            throw new SubtitleFailedException("Invalid subtitle id.");
        var version = FormattableString.Invariant($"{input.Version.FileId}-{input.Version.Size}-{input.Version.Mtime}");
        var target  = ImageTrackPath(input, subtitle);
        if (ImageTrackReady(target, subtitle)) return target;
        var failure = version + "|" + subtitle.Canonical;
        if (_failures.TryGetValue(failure, out var known))
        {
            if (known.Until > DateTime.UtcNow) throw new SubtitleFailedException(known.Message);
            _failures.TryRemove(failure, out _);
        }
        // A whole-track read that ran past its bound is not started again from byte 0 by the next chunk — for FailureMemory
        // the chunks keep reading windows.
        if (_timeouts.TryGetValue(failure, out var slow))
        {
            if (slow.Until > DateTime.UtcNow) throw new SubtitleUnavailableException(slow.Message);
            _timeouts.TryRemove(failure, out _);
        }
        try
        {
            await RunOnceAsync(failure + "|sup", token => ExtractImageTrackAsync(input, subtitle, version, target, token), cancellationToken).ConfigureAwait(false);
        }
        catch (SubtitleFailedException ex)
        {
            if (_failures.Count >= 1024) _failures.Clear();
            _failures[failure] = (DateTime.UtcNow + _options.FailureMemory, ex.Message);
            throw;
        }
        catch (SubtitleTimeoutException ex)
        {
            if (_timeouts.Count >= 1024) _timeouts.Clear();
            _timeouts[failure] = (DateTime.UtcNow + _options.FailureMemory, ex.Message);
            throw;
        }
        if (ImageTrackReady(target, subtitle)) return target;
        throw new SubtitleFailedException($"Subtitle {subtitle.Id} could not be extracted.");
    }

    /// <summary> Whether the extracted track at <paramref name="target"/> is complete (a Matroska track also needs its event list). </summary>
    private static bool ImageTrackReady(string target, BurnInSubtitle subtitle) => File.Exists(target) && (!subtitle.Matroska || File.Exists(EventListPath(target)));

    /// <summary>
    ///     Where the packet times of an extracted VobSub or DVB track are kept (one per line, seconds on the
    ///     track's clock, ascending), written before the track itself is published.
    /// </summary>
    /// <param name="track"> The extracted <c>.mks</c>. </param>
    public static string EventListPath(string track) => track + ".pts";

    /// <summary>
    ///     The packet times of an extracted VobSub or DVB track (<see cref="EventListPath"/>): ascending seconds on
    ///     the track's clock; empty when the list is missing or unreadable.
    /// </summary>
    /// <param name="track"> The extracted <c>.mks</c>. </param>
    public static double[] ReadEventList(string track)
    {
        try
        {
            return File.ReadAllLines(EventListPath(track))
                       .Select(l => double.TryParse(l, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && double.IsFinite(t) ? t : double.NaN)
                       .Where(t => !double.IsNaN(t)).Order().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    ///     How far a sidecar's times are behind source PTS for <paramref name="file"/>: its container start time when
    ///     <see cref="VttOptions.ShiftSidecarsByStartTime"/> (sidecars are authored on the 0-based clock players show), else 0.
    ///     Text sidecars are converted with it; a burned <c>.sup</c> sidecar is read with it.
    /// </summary>
    /// <param name="file"> The video. </param>
    public double SidecarShiftSeconds(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return _options.ShiftSidecarsByStartTime && file.StartTimeSeconds is { } start && double.IsFinite(start) ? start : 0;   // the text rule (ConvertSidecarAsync)
    }

    /// <summary> Where the PGS sidecar of <paramref name="subtitle"/> for <paramref name="input"/> is stored. </summary>
    /// <param name="input"> The video. </param>
    /// <param name="subtitle"> The burn-in track. </param>
    public string ImageTrackPath(PlaybackInput input, BurnInSubtitle subtitle)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(subtitle);
        if (!SafeId(subtitle.Id) || (subtitle.SidecarVersion != null && !SafeId(subtitle.SidecarVersion))) throw new ArgumentException("Invalid subtitle id.", nameof(subtitle));
        var version = FormattableString.Invariant($"{input.Version.FileId}-{input.Version.Size}-{input.Version.Mtime}");
        var suffix  = subtitle.SidecarVersion is { } sidecar ? "-" + sidecar : "";
        return Path.Combine(Root, (input.Version.FileId % 256).ToString("x2", CultureInfo.InvariantCulture), $"{version}-{subtitle.Id}{suffix}{(subtitle.Matroska ? ".mks" : ".sup")}");
    }

    /// <summary>
    ///     Extracts only the display sets around one burn-in chunk — <c>-seek_timestamp 1 -ss (from − lead) -t …</c>
    ///     before the input, <c>-copyts</c>, so a few seconds of the file are read instead of all of it — for a chunk that would
    ///     otherwise wait for the whole-track extraction of a multi-GB file (a 4 GB file: 0.13–0.21 s instead of ≈ 2.5 s;
    ///     scaling with the file). Embedded tracks only (a <c>.sup</c> sidecar is small and copied whole). The output may be
    ///     empty (nothing in the window). Runs in its own small slots, with a reader lease, tracked like every conversion.
    /// </summary>
    /// <param name="input"> The video. </param>
    /// <param name="subtitle"> The burn-in track. </param>
    /// <param name="from"> Source time of the chunk's first output frame. </param>
    /// <param name="to"> Source time the chunk reads to. </param>
    /// <param name="output"> Where the window's <c>.sup</c> goes (the caller deletes it). </param>
    /// <param name="cancellationToken"> Cancels the extraction. </param>
    /// <returns> False when no window applies (a sidecar track); true when <paramref name="output"/> holds the window. </returns>
    /// <exception cref="SubtitleUnavailableException"> The extraction failed, timed out or was revoked (use the whole track). </exception>
    /// <param name="leadSeconds"> How far before <paramref name="from"/> to read (default <see cref="VttOptions.ImageWindowLeadSeconds"/>). </param>
    public async Task<bool> ExtractImageWindowAsync(PlaybackInput input, BurnInSubtitle subtitle, double from, double to, string output, CancellationToken cancellationToken,
                                                    double? leadSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(subtitle);
        ArgumentException.ThrowIfNullOrEmpty(output);
        if (subtitle.StreamIndex is not { } index || index < 0 || subtitle.Matroska) return false;   // PGS windows only
        if (!(double.IsFinite(from) && double.IsFinite(to)) || to < from) throw new ArgumentOutOfRangeException(nameof(to));
        var lead = leadSeconds is { } wanted && double.IsFinite(wanted) ? wanted : _options.ImageWindowLeadSeconds;
        var start = Math.Max(0, from - Math.Max(0, lead));
        var duration = to - start + Math.Max(0, _options.ImageWindowTailSeconds);
        var args = new FfmpegArgumentList()
            .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y")
            .Add("-copyts").Add("-seek_timestamp", "1")                        // -ss on the source clock, display sets keep source PTS
            .Add("-ss", start.ToString("0.###", CultureInfo.InvariantCulture))
            .Add("-t", duration.ToString("0.###", CultureInfo.InvariantCulture))
            .Add("-i", PlaybackBinaries.FileUrl(input.Path))
            .Add("-map", "0:" + index.ToString(CultureInfo.InvariantCulture))
            .Add("-c", "copy").Add("-f", "sup")
            .Add("-fs", (Math.Max(1, _options.MaxImageWindowBytes) + 1).ToString(CultureInfo.InvariantCulture))   // bounded output
            .Add(PlaybackBinaries.FileUrl(output));
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        bounded.CancelAfter(_options.ImageWindowTimeout);
        try
        {
            await _windowSlots.WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubtitleUnavailableException("Subtitle window extraction timed out waiting for a slot.");
        }
        try
        {
            await RunTrackedAsync(args, (input.Path, input.Version.Size, input.Version.Mtime), bounded.Token, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _windowSlots.Release();
        }
        if (!File.Exists(output)) await File.WriteAllBytesAsync(output, [], cancellationToken).ConfigureAwait(false);   // nothing in the window
        if (new FileInfo(output).Length > _options.MaxImageWindowBytes) throw new SubtitleUnavailableException("The subtitle window is too large.");
        return true;
    }

    private async Task ExtractImageTrackAsync(PlaybackInput input, BurnInSubtitle subtitle, string version, string target, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        RemoveOtherVersions(input.Version.FileId, version);
        var temp = Path.Combine(directory, $".{input.Version.FileId}-{subtitle.Id}-{Guid.NewGuid():N}{DirectorySegmentSink.PartialSuffix}");
        try
        {
            if (subtitle.StreamIndex is { } index)
            {
                if (index < 0) throw new SubtitleFailedException("Invalid subtitle stream index.");
                var args = new FfmpegArgumentList()
                    .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y")
                    .Add("-copyts")                                            // display sets keep source PTS (the chunks' clock)
                    .Add("-i", PlaybackBinaries.FileUrl(input.Path))
                    .Add("-map", "0:" + index.ToString(CultureInfo.InvariantCulture))
                    .Add("-c", "copy").Add("-f", subtitle.Matroska ? "matroska" : "sup")   // VobSub/DVB as Matroska
                    .Add("-fs", (Math.Max(1, _options.MaxImageTrackBytes) + 1).ToString(CultureInfo.InvariantCulture))   // never more than the cap
                    .Add(PlaybackBinaries.FileUrl(temp));
                // Its own slot (text conversions are never starved by it) and a bound that grows with the
                // file (a slow share is not cut off after 10 minutes and read again from its start).
                var bound = TimeSpan.FromSeconds(Math.Max(_options.ExtractionTimeout.TotalSeconds,
                                                          input.Version.Size / (double)Math.Max(1, _options.MinImageExtractionBytesPerSecond)));
                await RunInSlotAsync(args, (input.Path, input.Version.Size, input.Version.Mtime), cancellationToken,
                                     token => PublishImageTrackAsync(temp, target, subtitle, token), _imageSlots, bound).ConfigureAwait(false);
                return;
            }
            var name = subtitle.SidecarFile;
            var folder = Path.GetDirectoryName(input.Path);
            if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') || string.IsNullOrEmpty(folder))
                throw new SubtitleFailedException("The sidecar is not a plain file name in the video's directory.");
            var source = Path.Combine(folder, name);
            if (subtitle.Format == BurnInFormat.VobSub)
            {
                await ExtractVobSubSidecarAsync(input, subtitle, source, temp, target, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (subtitle.Matroska) throw new SubtitleFailedException("This subtitle format has no sidecar burn-in.");
            if (CheckSidecar(source) is { } refused) throw new SubtitleFailedException(refused);
            await using (var stream = OpenSidecar(source))
            {
                if (stream.Length > _options.MaxImageTrackBytes) throw new SubtitleFailedException("The sidecar file is too large.");
                await using var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            }
            if (CheckSidecar(source) is { } swapped) throw new SubtitleFailedException(swapped);
            await PublishImageTrackAsync(temp, target, subtitle, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>
    ///     A VobSub sidecar pair (<c>.idx</c> + its <c>.sub</c>, both scanner-recorded names in the video's own
    ///     folder) to the Matroska track: both files are read here without following a link, each under the size caps, into a
    ///     private folder, and ffmpeg's VobSub demuxer reads only those copies (it opens the <c>.sub</c> beside the <c>.idx</c> it
    ///     is given). Times stay on the sidecar's clock (the chunks add its shift).
    /// </summary>
    private async Task ExtractVobSubSidecarAsync(PlaybackInput input, BurnInSubtitle subtitle, string idx, string temp, string target, CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(idx)!;
        var companion = Path.ChangeExtension(Path.GetFileName(idx), ".sub");      // the scanner pairs them by name, any case
        var data = Directory.EnumerateFiles(folder).FirstOrDefault(p => string.Equals(Path.GetFileName(p), companion, StringComparison.OrdinalIgnoreCase));
        if (data == null) throw new SubtitleFailedException("The VobSub sidecar has no .sub file.");
        var work = Path.Combine(Path.GetDirectoryName(temp)!, "." + Path.GetFileName(temp) + ".vobsub");
        Directory.CreateDirectory(work);
        try
        {
            foreach (var (from, to, cap) in new[] { (idx, Path.Combine(work, "track.idx"), _options.MaxTrackBytes), (data, Path.Combine(work, "track.sub"), _options.MaxImageTrackBytes) })
            {
                if (CheckSidecar(from) is { } refused) throw new SubtitleFailedException(refused);
                await using (var stream = OpenSidecar(from))
                {
                    if (stream.Length > cap) throw new SubtitleFailedException("The sidecar file is too large.");
                    await using var copy = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                    await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                }
                if (CheckSidecar(from) is { } swapped) throw new SubtitleFailedException(swapped);
            }
            var args = new FfmpegArgumentList()
                .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y")
                .Add("-copyts")
                .Add("-f", "vobsub").Add("-i", PlaybackBinaries.FileUrl(Path.Combine(work, "track.idx")))
                .Add("-map", "0:s:0").Add("-c", "copy").Add("-f", "matroska")
                .Add("-fs", (Math.Max(1, _options.MaxImageTrackBytes) + 1).ToString(CultureInfo.InvariantCulture))
                .Add(PlaybackBinaries.FileUrl(temp));
            await RunInSlotAsync(args, null, cancellationToken, token => PublishImageTrackAsync(temp, target, subtitle, token), _imageSlots).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* removed with the partial files */ }
        }
    }

    /// <summary>
    ///     Checks the extracted track is well-formed PGS within the size cap, then renames it into place. A VobSub
    ///     or DVB track (Matroska) has its packet times listed by ffmpeg first (<see cref="EventListPath"/>, from the published
    ///     file's own millisecond times, which the per-chunk trims compare against); a track with no packet is refused for good.
    /// </summary>
    private async Task PublishImageTrackAsync(string temp, string target, BurnInSubtitle subtitle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(temp)) throw new SubtitleFailedException("The subtitle track has no display sets.");
        if (new FileInfo(temp).Length > _options.MaxImageTrackBytes) throw new SubtitleFailedException("The subtitle track is too large.");
        if (subtitle.Matroska)
        {
            var times = await ListPacketTimesAsync(temp, cancellationToken).ConfigureAwait(false);
            if (times.Count == 0) throw new SubtitleFailedException("The subtitle track has no pictures.");
            var list = EventListPath(target);
            await DirectorySegmentSink.WriteAtomicallyAsync(list, async (stream, ct) =>
            {
                var text = string.Join('\n', times.Select(t => t.ToString("R", CultureInfo.InvariantCulture))) + "\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            return;
        }
        try
        {
            using var stream = File.OpenRead(temp);
            if (PgsDisplaySets.Index(stream).Sets.Count == 0) throw new SubtitleFailedException("The subtitle track has no display sets.");
        }
        catch (PgsFormatException ex)
        {
            throw new SubtitleFailedException("The subtitle track is not valid PGS: " + ex.Message);
        }
        File.Move(temp, target, overwrite: true);
    }

    /// <summary>
    ///     The packet times (seconds, ascending) of the one stream of a Matroska subtitle file, from ffmpeg's
    ///     <c>framecrc</c> listing (stream-copied: nothing is decoded) written to a private file beside it.
    /// </summary>
    private async Task<IReadOnlyList<double>> ListPacketTimesAsync(string track, CancellationToken cancellationToken)
    {
        var listingPath = track + ".crc" + DirectorySegmentSink.PartialSuffix;   // track is a ".…partial" scratch name
        try
        {
            var args = new FfmpegArgumentList()
                .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y").Add("-copyts")
                .Add("-f", "matroska").Add("-i", PlaybackBinaries.FileUrl(track))
                .Add("-map", "0:0").Add("-c", "copy").Add("-f", "framecrc").Add(PlaybackBinaries.FileUrl(listingPath));
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Volatile.Read(ref _lifetime).Token);
            bounded.CancelAfter(_options.ImageWindowTimeout);
            await RunTrackedAsync(args, null, bounded.Token, cancellationToken).ConfigureAwait(false);
            return ParseFrameCrc(await File.ReadAllLinesAsync(listingPath, cancellationToken).ConfigureAwait(false));
        }
        catch (IOException)
        {
            return [];
        }
        finally
        {
            TryDelete(listingPath);
        }
    }

    /// <summary>
    ///     The packet times (seconds, ascending) in an ffmpeg <c>framecrc</c> listing of one stream: <c>#tb 0: num/den</c>, then one
    ///     <c>stream, dts, pts, duration, size, checksum</c> line per packet (times in that time base).
    /// </summary>
    /// <param name="lines"> The listing. </param>
    /// <remarks> A listing of a stream that is not a VobSub or DVB subtitle (an audio stream mapped by mistake) gives no time. </remarks>
    internal static IReadOnlyList<double> ParseFrameCrc(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        double tb = 0;
        var times = new List<double>();
        var all = lines.ToList();
        if (!all.Any(l => l.Trim() is "#media_type 0: subtitle")
            || !all.Any(l => l.Trim() is "#codec_id 0: dvd_subtitle" or "#codec_id 0: dvb_subtitle")) return times;
        foreach (var raw in all)
        {
            var line = raw.Trim();
            if (line.StartsWith("#tb 0:", StringComparison.Ordinal))
            {
                var parts = line[6..].Trim().Split('/');
                if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
                    && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var den) && num > 0 && den > 0)
                    tb = num / (double)den;
                continue;
            }
            if (line.Length == 0 || line[0] == '#' || tb <= 0) continue;
            var fields = line.Split(',');
            if (fields.Length < 3 || fields[0].Trim() != "0") continue;
            if (long.TryParse(fields[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts)) times.Add(Math.Round(pts * tb, 6));
        }
        times.Sort();
        return times;
    }

    /// <summary>
    ///     Writes one burn-in chunk's copy of an extracted VobSub or DVB track — <c>-c copy</c> from
    ///     <paramref name="from"/> (the last event that starts at or before the chunk's first frame, on the track's clock) to
    ///     <paramref name="to"/>, as Matroska, its times rebased so <paramref name="from"/> is 0 (the chunk adds it back with
    ///     <c>-itsoffset</c>). Reads only the small track file; in the window slots, bounded, tracked like every conversion.
    /// </summary>
    /// <param name="track"> The extracted track (<see cref="GetImageTrackAsync"/>). </param>
    /// <param name="from"> First event time kept (seconds on the track's clock; an event time of <see cref="ReadEventList"/>). </param>
    /// <param name="to"> Events from here on are left out. </param>
    /// <param name="output"> The chunk's file. </param>
    /// <param name="cancellationToken"> Cancels it. </param>
    /// <param name="sentinel">
    ///     The track time of an event the copy holds (its last), written once more at the copy's end
    ///     (<paramref name="to"/>, after every frame the chunk reads), or null — for a chunk past the track's last event
    ///     (<see cref="BurnInSubtitleSource.NeedsSentinel"/>): the overlay then never waits for the subtitle input's end, which
    ///     FFmpeg 7.1 can drop (<see cref="BurnInSubtitleSource.TrimRange"/>). The copy is cut as without it, the event alone into
    ///     a second file, and both joined by the concat demuxer, the second file starting at the copy's duration.
    /// </param>
    /// <exception cref="SubtitleUnavailableException"> It failed or timed out. </exception>
    public async Task TrimImageTrackAsync(string track, double from, double to, string output, CancellationToken cancellationToken, double? sentinel = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(track);
        ArgumentException.ThrowIfNullOrEmpty(output);
        if (!(double.IsFinite(from) && double.IsFinite(to)) || from < 0 || to <= from) throw new ArgumentOutOfRangeException(nameof(to));
        if (sentinel is { } at && !(double.IsFinite(at) && at >= from - 1e-6 && at < to)) throw new ArgumentOutOfRangeException(nameof(sentinel));
        var limit = (Math.Max(1, _options.MaxImageWindowBytes) + 1).ToString(CultureInfo.InvariantCulture);
        FfmpegArgumentList Cut(double start, double end, string file) => new FfmpegArgumentList()
            .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y").Add("-copyts")
            .Add("-f", "matroska").Add("-i", PlaybackBinaries.FileUrl(track))
            .Add("-map", "0:0").Add("-c", "copy")
            .Add("-ss", start.ToString("0.######", CultureInfo.InvariantCulture))      // output -ss: packets before it dropped, times rebased to it
            .Add("-to", end.ToString("0.######", CultureInfo.InvariantCulture))
            .Add("-f", "matroska")
            .Add("-fs", limit)
            .Add(PlaybackBinaries.FileUrl(file));
        // Scratch names the cache's startup cleanup removes (a leading dot, the partial suffix).
        var stem   = output.EndsWith(DirectorySegmentSink.PartialSuffix, StringComparison.Ordinal) ? output[..^DirectorySegmentSink.PartialSuffix.Length] : output;
        var copy   = sentinel == null ? output : stem + ".copy" + DirectorySegmentSink.PartialSuffix;
        var single = stem + ".sentinel" + DirectorySegmentSink.PartialSuffix;
        var list   = stem + ".ffconcat" + DirectorySegmentSink.PartialSuffix;
        var runs = new List<FfmpegArgumentList> { Cut(from, to, copy) };
        if (sentinel is { } again)
        {
            runs.Add(Cut(again, again + 0.001, single));
            static string Quoted(string path) => "'" + PlaybackBinaries.FileUrl(path).Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            File.WriteAllText(list, "ffconcat version 1.0\nfile " + Quoted(copy) + "\ninpoint 0\nduration "
                                    + (to - from).ToString("0.######", CultureInfo.InvariantCulture) + "\nfile " + Quoted(single) + "\n");
            runs.Add(new FfmpegArgumentList()
                .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y").Add("-copyts")
                .Add("-f", "concat").Add("-safe", "0").Add("-i", PlaybackBinaries.FileUrl(list))
                .Add("-map", "0:0").Add("-c", "copy")
                .Add("-f", "matroska")
                .Add("-fs", limit)
                .Add(PlaybackBinaries.FileUrl(output)));
        }
        try
        {
            await TrimAsync(runs, output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (sentinel != null)
                foreach (var scratch in new[] { copy, single, list })
                    try { File.Delete(scratch); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the cache's startup cleanup removes it */ }
        }
    }

    private async Task TrimAsync(IReadOnlyList<FfmpegArgumentList> runs, string output, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Volatile.Read(ref _lifetime).Token);
        bounded.CancelAfter(_options.ImageWindowTimeout);
        try
        {
            await _windowSlots.WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubtitleUnavailableException("Subtitle chunk trim timed out waiting for a slot.");
        }
        try
        {
            foreach (var args in runs) await RunTrackedAsync(args, null, bounded.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (SubtitleFailedException ex)
        {
            throw new SubtitleUnavailableException(ex.Message);
        }
        finally
        {
            _windowSlots.Release();
        }
        if (!File.Exists(output)) throw new SubtitleUnavailableException("The subtitle chunk was not written.");
        if (new FileInfo(output).Length > _options.MaxImageWindowBytes) throw new SubtitleUnavailableException("The subtitle chunk is too large.");
    }

    /// <summary>
    ///     Opens the sidecar for reading without following a link at its last component (so a link swapped in between the
    ///     check and the open is never read): <c>O_NOFOLLOW</c> on macOS and Linux, plus <c>O_NONBLOCK</c> so a FIFO
    ///     named like a sidecar cannot hang the open, and a handle that is not a seekable regular file is refused. Windows
    ///     (where creating a link needs a privilege) keeps the check before and after the read.
    /// </summary>
    /// <param name="path"> The sidecar's absolute path. </param>
    /// <exception cref="SubtitleFailedException"> A link, missing, not a regular file, or unreadable. </exception>
    internal static FileStream OpenSidecar(string path)
    {
        if (NoFollowFlags() is not { } flags)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new SubtitleFailedException("The sidecar cannot be read."); }
        }
        var fd = OpenNative(path, flags);
        if (fd < 0)
        {
            var errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            throw new SubtitleFailedException(errno == (OperatingSystem.IsMacOS() ? 62 : 40) ? "The sidecar is a link." /* ELOOP */
                                              : errno == 2 ? "The sidecar file is missing." : "The sidecar cannot be read.");
        }
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, ownsHandle: true);
        FileStream stream;
        try
        {
            stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            handle.Dispose();
            throw new SubtitleFailedException("The sidecar cannot be read.");
        }
        if (!stream.CanSeek)
        {
            stream.Dispose();
            throw new SubtitleFailedException("The sidecar is not a regular file.");
        }
        return stream;
    }

    /// <summary>
    ///     <c>O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC</c> of this platform, or null where a no-follow open is not
    ///     implemented. macOS: <c>sys/fcntl.h</c> (0x100, 0x4, 0x1000000). Linux: <c>asm-generic/fcntl.h</c> (x86, x64:
    ///     0x20000, 0x800, 0x80000), and arm/arm64's own <c>O_NOFOLLOW</c> (0x8000).
    /// </summary>
    private static int? NoFollowFlags()
    {
        if (OperatingSystem.IsMacOS()) return 0x0100 | 0x0004 | 0x0100_0000;
        if (!OperatingSystem.IsLinux()) return null;
        return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.X86 => 0x2_0000 | 0x0800 | 0x8_0000,
            System.Runtime.InteropServices.Architecture.Arm64 or System.Runtime.InteropServices.Architecture.Arm => 0x8000 | 0x0800 | 0x8_0000,
            _ => null,
        };
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int OpenNative([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, int flags);

    /// <summary> Why the sidecar at <paramref name="path"/> is refused (missing, a link, not a regular file), or null. </summary>
    internal static string? CheckSidecar(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (info.Attributes & FileAttributes.ReparsePoint) != 0 ? "The sidecar is a link." : "The sidecar file is missing.";
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null) return "The sidecar is a link.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "The sidecar cannot be read.";
        }
    }

    /// <summary> Valid UTF-8 (or a UTF-16/32 byte-order mark ffmpeg detects itself). </summary>
    internal static bool LooksUtf8OrUnicode(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))) return true;
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Absolute path of a track's WebVTT on the source timeline. </summary>
    /// <param name="file"> The video. </param>
    /// <param name="subtitleId"> Subtitle id (<c>e3</c>, sidecar <c>x…</c>). </param>
    public string TargetPath(LibraryFile file, string subtitleId) => TargetPath(file, subtitleId, 0);

    /// <summary> Absolute path of a track's WebVTT for a playback whose time 0 is source PTS <paramref name="timelineShift"/>. </summary>
    /// <param name="file"> The video. </param>
    /// <param name="subtitleId"> Subtitle id. </param>
    /// <param name="timelineShift"> The playback's shift. </param>
    public string TargetPath(LibraryFile file, string subtitleId, double timelineShift)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!SafeId(subtitleId)) throw new ArgumentException("Invalid subtitle id.", nameof(subtitleId));
        var suffix = timelineShift == 0 ? "" : "-o" + ShiftTag(timelineShift);
        return Path.Combine(Root, (file.Id % 256).ToString("x2", CultureInfo.InvariantCulture), $"{Version(file)}-{subtitleId}{suffix}.vtt");
    }

    private static string ShiftTag(double shift) => ((long)Math.Round(shift * 1_000_000)).ToString(CultureInfo.InvariantCulture);

    private static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private string Root => Path.Combine(_metadataPath(), "subtitles");

    private static string Version(LibraryFile file) => FormattableString.Invariant($"{file.Id}-{file.Size}-{file.Mtime}");

    private static bool SafeId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary> Deletes the subtitle files of older versions of the file (a replaced file never reuses them). </summary>
    private void RemoveOtherVersions(LibraryFile file) => RemoveOtherVersions(file.Id, Version(file));

    private void RemoveOtherVersions(int fileId, string version)
    {
        var directory = Path.Combine(Root, (fileId % 256).ToString("x2", CultureInfo.InvariantCulture));
        if (!Directory.Exists(directory)) return;
        var current = version + "-";
        foreach (var path in Directory.EnumerateFiles(directory, $"{fileId}-*"))   // .vtt, .sup, .mks(.pts), .ass, fonts
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith(current, StringComparison.Ordinal)) TryDelete(path);
        }
    }

    /// <summary> Sanitizes ffmpeg's output and publishes it atomically (inside the extraction slot, cancellable). </summary>
    private async Task PublishAsync(string temp, string target, CancellationToken cancellationToken)
    {
        if (!File.Exists(temp)) return;
        if (new FileInfo(temp).Length > _options.MaxTrackBytes) throw new SubtitleFailedException("The subtitle track is too large.");
        var text  = await File.ReadAllTextAsync(temp, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var clean = WebVttSanitizer.Sanitize(text, cancellationToken);
        await DirectorySegmentSink.WriteAtomicallyAsync(target, async (stream, ct) =>
        {
            var bytes = new UTF8Encoding(false).GetBytes(clean);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Runs ffmpeg (argv, no shell) and then <paramref name="publish"/> inside one extraction slot, bounded by
    ///     <see cref="VttOptions.ExtractionTimeout"/> and cancellable; the process is tracked (module off kills it), its
    ///     stderr is bounded, its pipes are released, and it is always gone afterwards. <paramref name="leased"/>'s source is
    ///     leased while ffmpeg reads it.
    /// </summary>
    private Task RunInSlotAsync(FfmpegArgumentList args, LibraryFile? leased, CancellationToken cancellationToken, Func<CancellationToken, Task> publish)
        => RunInSlotAsync(args, leased == null ? null : (leased.Path, leased.Size, leased.Mtime), cancellationToken, publish);

    private async Task RunInSlotAsync(FfmpegArgumentList args, (string Path, long Size, long Mtime)? leased, CancellationToken cancellationToken, Func<CancellationToken, Task> publish,
                                      SemaphoreSlim? slots = null, TimeSpan? bound = null)
    {
        slots ??= _slots;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(bound ?? _options.ExtractionTimeout);
        var token = bounded.Token;
        try
        {
            await slots.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubtitleUnavailableException("Subtitle extraction timed out waiting for a slot.");
        }
        try
        {
            await RunTrackedAsync(args, leased, token, cancellationToken).ConfigureAwait(false);
            try
            {
                await publish(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SubtitleTimeoutException("Subtitle extraction timed out.");
            }
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>
    ///     Runs one ffmpeg conversion to its end: a reader lease on the source while it reads (a transcoder replace or delete
    ///     stops it at once), tracked so the module switch and host stop kill it, stderr tail logged on failure.
    /// </summary>
    /// <param name="args"> ffmpeg arguments. </param>
    /// <param name="leased"> The source it reads, if any. </param>
    /// <param name="token"> The bounded token (timeout, lifetime). </param>
    /// <param name="cancellationToken"> The caller's token (its cancellation is rethrown as such). </param>
    private async Task RunTrackedAsync(FfmpegArgumentList args, (string Path, long Size, long Mtime)? leased, CancellationToken token, CancellationToken cancellationToken)
    {
        // A reader lease: a transcoder replace or delete of the video stops the extraction at once.
        using var lease = leased is not { } source ? null : _leases?.AcquireReader(source.Path, source.Size, source.Mtime, token);
        // One MediaProcess run, tracked (module off kills it), stderr tail 4 KiB.
        var run = await MediaProcess.RunAsync(new ProcessSpec
        {
            FileName = Ffmpeg, Arguments = args.Arguments, StandardErrorLimit = 4096,
            Started = process => _running[process.Id] = process,
            Ended = process => _running.TryRemove(process.Id, out _),
        }, lease?.Token ?? token).ConfigureAwait(false);
        if (run.End != MediaProcessEnd.Exited)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!token.IsCancellationRequested) throw new SubtitleUnavailableException("The video is being replaced; try again shortly.");
            throw new SubtitleTimeoutException("Subtitle extraction timed out.");
        }
        if (run.ExitCode != 0)
        {
            var tail = run.StandardError.Length > 400 ? run.StandardError[^400..] : run.StandardError;
            _logger?.LogWarning("Subtitle conversion failed (exit {Code}): {Error}", run.ExitCode, tail.Trim());
            throw new SubtitleFailedException("Subtitle conversion failed.");
        }
    }

    /// <summary> Module off: every conversion stops and its ffmpeg is killed. Module on: leftovers of an interrupted run go. </summary>
    private void OnFeatureStateChanged(object? sender, MediaServerStateChangedEventArgs e)
    {
        if (e.Current == MediaServerState.On)
        {
            _ = Task.Run(RemovePartialFiles);
            return;
        }
        var old = Interlocked.Exchange(ref _lifetime, new CancellationTokenSource());
        try { old.Cancel(); } catch (ObjectDisposedException) { /* disposed */ }
        foreach (var process in _running.Values) MediaProcess.TryKill(process);
    }

    /******************************************************************
     *  Styled ASS/SSA: the original track and the file's fonts
     ******************************************************************/

    /// <summary> Whether <paramref name="subtitle"/> is an ASS/SSA text track (served as ASS beside its WebVTT). </summary>
    /// <param name="subtitle"> A stored subtitle track. </param>
    public static bool IsAss(StoredSubtitleStream subtitle)
        => subtitle is { ImageBased: false } && (subtitle.Codec ?? "").ToLowerInvariant() is "ass" or "ssa";

    /// <summary>
    ///     The original ASS/SSA script of <paramref name="subtitle"/> for a playback whose time 0 is source PTS
    ///     <paramref name="timelineShift"/> — every style, override tag, position and drawing kept, which the WebVTT conversion
    ///     drops — for a player that renders ASS itself (libass). Extracted once per (file version, track, shift): an embedded
    ///     track with <c>-c:s copy -f ass</c> on the same clock as its WebVTT, a sidecar from a private copy (never through a link),
    ///     shifted by its start the way its WebVTT is. Size-capped like every text track; an event the shift moves before 0
    ///     starts at 0. Stored as <c>{fileId}-{size}-{mtime}-{subtitleId}[-o{shift µs}].ass</c> next to the WebVTT.
    /// </summary>
    /// <param name="file"> The video (from the session's policy-checked version). </param>
    /// <param name="subtitle"> One of its ASS/SSA tracks. </param>
    /// <param name="timelineShift"> The playback's <c>TimelineShift</c>. </param>
    /// <param name="cancellationToken"> Cancels this wait; an extraction shared with other callers keeps running. </param>
    /// <exception cref="SubtitleFailedException"> Not an ASS track, or it could not be extracted (for good). </exception>
    /// <exception cref="SubtitleUnavailableException"> Timed out, stopped or busy (try again). </exception>
    public async Task<string> GetAssPathAsync(LibraryFile file, StoredSubtitleStream subtitle, double timelineShift, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(subtitle);
        if (!IsAss(subtitle)) throw new SubtitleFailedException($"Subtitle {subtitle.Id} is not an ASS track.");
        if (!SafeId(subtitle.Id)) throw new SubtitleFailedException("Invalid subtitle id.");
        if (!double.IsFinite(timelineShift) || timelineShift < 0) throw new ArgumentOutOfRangeException(nameof(timelineShift));
        var target = Path.ChangeExtension(TargetPath(file, subtitle.Id, timelineShift), ".ass");
        if (File.Exists(target)) return target;
        var failure = $"{Version(file)}|{ShiftTag(timelineShift)}|{subtitle.Id}|ass";
        if (_failures.TryGetValue(failure, out var known))
        {
            if (known.Until > DateTime.UtcNow) throw new SubtitleFailedException(known.Message);
            _failures.TryRemove(failure, out _);
        }
        try
        {
            await RunOnceAsync(failure, token => ExtractAssAsync(file, subtitle, timelineShift, target, token), cancellationToken).ConfigureAwait(false);
        }
        catch (SubtitleFailedException ex)
        {
            if (_failures.Count >= 1024) _failures.Clear();
            _failures[failure] = (DateTime.UtcNow + _options.FailureMemory, ex.Message);
            throw;
        }
        if (File.Exists(target)) return target;
        throw new SubtitleFailedException($"Subtitle {subtitle.Id} could not be extracted.");
    }

    /// <summary>
    ///     Whether the extracted ASS script at <paramref name="path"/> is styled (<see cref="AssScript.IsStyled"/>),
    ///     cached per (path, length, write time); null when it has not been extracted.
    /// </summary>
    /// <param name="path"> An extracted <c>.ass</c> (<see cref="GetAssPathAsync"/>). </param>
    public bool? Styled(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (_styled.TryGetValue(path, out var cached) && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc) return cached.Styled;
            var styled = AssScript.IsStyled(File.ReadAllText(path, Encoding.UTF8));
            if (_styled.Count >= 1024) _styled.Clear();
            _styled[path] = (info.Length, info.LastWriteTimeUtc, styled);
            return styled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary> Whether the ASS script of <paramref name="subtitle"/> for this shift is extracted, and then whether it is styled; null when not yet. </summary>
    /// <param name="file"> The video. </param>
    /// <param name="subtitle"> An ASS/SSA track. </param>
    /// <param name="timelineShift"> The playback's shift. </param>
    public bool? Styled(LibraryFile file, StoredSubtitleStream subtitle, double timelineShift)
        => IsAss(subtitle) && SafeId(subtitle.Id) ? Styled(Path.ChangeExtension(TargetPath(file, subtitle.Id, timelineShift), ".ass")) : null;

    private async Task ExtractAssAsync(LibraryFile file, StoredSubtitleStream subtitle, double timelineShift, string target, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        RemoveOtherVersions(file);
        var output = Path.Combine(directory, $".{file.Id}-{subtitle.Id}-{Guid.NewGuid():N}.ass{DirectorySegmentSink.PartialSuffix}");
        string? copy = null;
        try
        {
            var args = new FfmpegArgumentList().Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y").Add("-copyts");
            (string Path, long Size, long Mtime)? leased = null;
            if (string.Equals(subtitle.Source, "embedded", StringComparison.Ordinal))
            {
                if (subtitle.Index is not >= 0) throw new SubtitleFailedException($"Subtitle {subtitle.Id} has no stream index.");
                if (timelineShift != 0) args.Add("-itsoffset", Seconds(-timelineShift));   // the WebVTT's clock
                args.Add("-i", PlaybackBinaries.FileUrl(file.Path)).Add("-map", "0:" + subtitle.Index.Value.ToString(CultureInfo.InvariantCulture));
                leased = (file.Path, file.Size, file.Mtime);
            }
            else
            {
                var name = subtitle.File;
                if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\')
                    || string.IsNullOrEmpty(file.Directory))
                    throw new SubtitleFailedException("The sidecar is not a plain file name in the video's directory.");
                var source = Path.Combine(file.Directory, name);
                if (CheckSidecar(source) is { } refused) throw new SubtitleFailedException(refused);
                byte[] bytes;
                await using (var stream = OpenSidecar(source))
                {
                    if (stream.Length > _options.MaxTrackBytes) throw new SubtitleFailedException("The sidecar file is too large.");
                    bytes = new byte[stream.Length];
                    await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                }
                if (CheckSidecar(source) is { } swapped) throw new SubtitleFailedException(swapped);
                copy = Path.Combine(directory, $".{file.Id}-{subtitle.Id}-{Guid.NewGuid():N}.ass.src{DirectorySegmentSink.PartialSuffix}");
                if (LooksUtf8OrUnicode(bytes)) await File.WriteAllBytesAsync(copy, bytes, cancellationToken).ConfigureAwait(false);
                else
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    await File.WriteAllTextAsync(copy, Encoding.GetEncoding(1252).GetString(bytes), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                }
                var start = _options.ShiftSidecarsByStartTime ? file.StartTimeSeconds ?? 0 : 0;
                var offset = start - timelineShift;
                if (offset != 0) args.Add("-itsoffset", Seconds(offset));       // sidecar time 0 = the container start (its WebVTT's rule)
                args.Add("-f", "ass").Add("-i", PlaybackBinaries.FileUrl(copy)).Add("-map", "0:s:0");
            }
            args.Add("-c:s", "copy").Add("-f", "ass")
                .Add("-fs", (Math.Max(1, _options.MaxTrackBytes) + 1).ToString(CultureInfo.InvariantCulture))
                .Add(PlaybackBinaries.FileUrl(output));
            await RunInSlotAsync(args, leased, cancellationToken, async token =>
            {
                if (!File.Exists(output)) throw new SubtitleFailedException("The subtitle track is empty.");
                if (new FileInfo(output).Length > _options.MaxTrackBytes) throw new SubtitleFailedException("The subtitle track is too large.");
                var text = await File.ReadAllTextAsync(output, Encoding.UTF8, token).ConfigureAwait(false);
                if (!AssScript.LooksLikeScript(text)) throw new SubtitleFailedException("The subtitle track is not an ASS script.");
                var clean = AssScript.ClampTimes(text);
                await DirectorySegmentSink.WriteAtomicallyAsync(target, async (stream, ct) =>
                    await stream.WriteAsync(new UTF8Encoding(false).GetBytes(clean), ct).ConfigureAwait(false), token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(output);
            if (copy != null) TryDelete(copy);
        }
    }

    /// <summary>
    ///     The fonts a Matroska file carries as attachments (what an ASS script's styles name), in stream order —
    ///     at most <see cref="VttOptions.MaxFonts"/>, each a TrueType/OpenType/WOFF attachment (by MIME type or file extension) of at
    ///     most <see cref="VttOptions.MaxFontBytes"/>, together at most <see cref="VttOptions.MaxFontsTotalBytes"/>. Read once per
    ///     file version with ffprobe (the container header only), cached in memory.
    /// </summary>
    /// <param name="file"> The video. </param>
    /// <param name="cancellationToken"> Cancels the read. </param>
    public async Task<IReadOnlyList<SubtitleFont>> GetFontsAsync(LibraryFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        var version = Version(file);
        if (_fonts.TryGetValue(version, out var known)) return known;
        var listing = await ProbeAttachmentsAsync(file, cancellationToken).ConfigureAwait(false);
        var fonts = new List<SubtitleFont>();
        long total = 0;
        foreach (var attachment in listing)
        {
            if (fonts.Count >= Math.Max(0, _options.MaxFonts)) break;
            if (SubtitleFont.ContentTypeOf(attachment.MimeType, attachment.FileName) is not { } type) continue;
            if (attachment.Size is not { } size || size <= 0 || size > _options.MaxFontBytes || total + size > _options.MaxFontsTotalBytes) continue;
            total += size;
            fonts.Add(new SubtitleFont(fonts.Count, attachment.StreamIndex, SubtitleFont.SafeName(attachment.FileName, fonts.Count, type), type, size));
        }
        if (_fonts.Count >= 256) _fonts.Clear();
        _fonts[version] = fonts;
        return fonts;
    }

    /// <summary>
    ///     The file of font <paramref name="font"/> of <paramref name="file"/> (<see cref="GetFontsAsync"/>),
    ///     dumped once per file version with ffmpeg's <c>-dump_attachment</c> to a name of ours (never the attachment's own) and
    ///     checked to be a font (its first bytes: an attachment whose type or name says font but whose bytes are not one is never
    ///     served as <c>font/*</c>, and it leaves the version's list).
    /// </summary>
    /// <param name="file"> The video. </param>
    /// <param name="font"> One of its fonts. </param>
    /// <param name="cancellationToken"> Cancels this wait. </param>
    /// <exception cref="SubtitleFailedException"> It is not a font, or could not be read (for good). </exception>
    /// <exception cref="SubtitleUnavailableException"> Timed out or busy (try again). </exception>
    public async Task<string> GetFontPathAsync(LibraryFile file, SubtitleFont font, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(font);
        var target = Path.Combine(Root, (file.Id % 256).ToString("x2", CultureInfo.InvariantCulture),
                                  $"{Version(file)}-font{font.Ordinal.ToString(CultureInfo.InvariantCulture)}.font");
        if (File.Exists(target)) return target;
        var failure = $"{Version(file)}|font{font.Ordinal.ToString(CultureInfo.InvariantCulture)}";
        if (_failures.TryGetValue(failure, out var known))
        {
            if (known.Until > DateTime.UtcNow) throw new SubtitleFailedException(known.Message);
            _failures.TryRemove(failure, out _);
        }
        try
        {
            await RunOnceAsync(failure, async token =>
            {
                var directory = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(directory);
                RemoveOtherVersions(file);
                var output = Path.Combine(directory, $".{file.Id}-font{font.Ordinal.ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}{DirectorySegmentSink.PartialSuffix}");
                try
                {
                    var args = new FfmpegArgumentList()
                        .Add("-hide_banner").Add("-loglevel", "error").Add("-nostdin").Add("-y")
                        .Add("-dump_attachment:" + font.StreamIndex.ToString(CultureInfo.InvariantCulture), output)
                        .Add("-i", PlaybackBinaries.FileUrl(file.Path)).Add("-t", "0").Add("-f", "null").Add("-");
                    await RunInSlotAsync(args, file, token, ct =>
                    {
                        var length = File.Exists(output) ? new FileInfo(output).Length : 0;
                        if (length <= 0 || length > _options.MaxFontBytes) throw new SubtitleFailedException("The font attachment could not be read.");
                        var head = new byte[4];
                        using (var stream = File.OpenRead(output)) stream.ReadAtLeast(head, 4, throwOnEndOfStream: false);
                        if (!SubtitleFont.LooksLikeFont(head)) throw new SubtitleFailedException("The attachment is not a font.");
                        File.Move(output, target, overwrite: true);
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);
                }
                finally
                {
                    TryDelete(output);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (SubtitleFailedException ex)
        {
            if (_failures.Count >= 1024) _failures.Clear();
            _failures[failure] = (DateTime.UtcNow + _options.FailureMemory, ex.Message);
            // A font that is none (its bytes, whatever its type or name says) or cannot be read leaves the version's list, so
            // the fonts route stops offering a URL that can only answer 404. The others keep their ordinals.
            var version = Version(file);
            if (_fonts.TryGetValue(version, out var listed) && listed.Any(f => f.Ordinal == font.Ordinal))
                _fonts.TryUpdate(version, listed.Where(f => f.Ordinal != font.Ordinal).ToList(), listed);
            throw;
        }
        if (File.Exists(target)) return target;
        throw new SubtitleFailedException("The font could not be read.");
    }

    /// <summary> One attachment stream as ffprobe lists it. </summary>
    private sealed record AttachmentListing(int StreamIndex, string? FileName, string? MimeType, long? Size);

    /// <summary> The attachment streams of <paramref name="file"/> (ffprobe, the container header only); empty when it has none or fails. </summary>
    private async Task<IReadOnlyList<AttachmentListing>> ProbeAttachmentsAsync(LibraryFile file, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Volatile.Read(ref _lifetime).Token);
        try
        {
            // One MediaProcess run, tracked (module off kills it), bounded by the image-window timeout.
            var output = new CapturedOutput();
            MediaProcessResult run;
            try
            {
                run = await MediaProcess.RunAsync(new ProcessSpec
                {
                    FileName = _binaries.Ffprobe,
                    Arguments = ["-v", "error", "-select_streams", "t", "-show_entries", "stream=index,codec_type,extradata_size:stream_tags=filename,mimetype",
                                 "-of", "json", PlaybackBinaries.FileUrl(file.Path)],
                    Timeout = _options.ImageWindowTimeout, StandardErrorLimit = 2048, ReadOutput = output.ReadAsync,
                    Started = process => _running[process.Id] = process,
                    Ended = process => _running.TryRemove(process.Id, out _),
                }, bounded.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception)
            {
                return [];
            }
            if (run.End != MediaProcessEnd.Exited)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return [];
            }
            var json = output.Text;
            if (run.ExitCode != 0 || json.Length > 1 << 20) return [];
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
            var list = new List<AttachmentListing>();
            foreach (var stream in streams.EnumerateArray())
            {
                if (!stream.TryGetProperty("index", out var index) || !index.TryGetInt32(out var streamIndex)) continue;
                long? size = stream.TryGetProperty("extradata_size", out var extradata) && extradata.TryGetInt64(out var bytes) ? bytes : null;
                string? Tag(string name) => stream.TryGetProperty("tags", out var tags) && tags.ValueKind == System.Text.Json.JsonValueKind.Object
                                            && tags.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
                list.Add(new AttachmentListing(streamIndex, Tag("filename"), Tag("mimetype"), size));
            }
            return list;
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Text.Json.JsonException or IOException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return [];
        }
    }

    /// <summary> Deletes <c>.*.partial</c> files under <c>subtitles/</c> (outputs of an interrupted conversion). </summary>
    internal int RemovePartialFiles()
    {
        var removed = 0;
        try
        {
            var root = Root;
            if (!Directory.Exists(root)) return 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 2 };
            foreach (var path in Directory.EnumerateFiles(root, "." + "*" + DirectorySegmentSink.PartialSuffix, options))
            {
                try { File.Delete(path); removed++; } catch { /* in use */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Removing partial subtitle files failed");
        }
        return removed;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
