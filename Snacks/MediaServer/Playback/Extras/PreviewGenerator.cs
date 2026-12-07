using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> Tunables and test seams of motion previews (<see cref="PreviewGenerator"/>, <see cref="PreviewService"/>). </summary>
public sealed class PreviewOptions
{
    /// <summary>
    ///     The most CPU time one encode (or one keyframe pass, or the poster grab) may use — a failure past it (a
    ///     20 s 4K HDR clip needs ≈ 50 s). CPU time, not wall-clock time: an encode at the lowest priority behind busy encoders may
    ///     get ≈ 1.5 % of a core, and is slow, not stuck.
    /// </summary>
    public TimeSpan EncodeCpuLimit { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary> CPU time an ffmpeg may use without a new frame (or a moving frame count) before it counts as stuck (a failure). </summary>
    public TimeSpan StallCpu { get; set; } = FfmpegLimits.DefaultStall;

    /// <summary> Wall-clock time without progress after which the job is deferred (starved or blocked; no attempt). </summary>
    public TimeSpan IdleTimeout { get; set; } = FfmpegLimits.DefaultIdle;

    /// <summary> The limits of one of the job's ffmpegs. </summary>
    internal FfmpegLimits Limits => new(EncodeCpuLimit, StallCpu, IdleTimeout);

    /// <summary> JPEG quality of a preview's poster (its first frame). </summary>
    public int PosterQuality { get; set; } = 90;

    /// <summary> How long one title is not asked for again by <c>/home</c> (its preview is being made, or cannot be). </summary>
    public TimeSpan RequestWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> Test seam: no preview is requested or listed whatever the settings say (the session harnesses' default). </summary>
    internal bool Disabled { get; set; }

    /// <summary> Test seam: whether a CPU tone mapper (zscale) may be used, instead of the encoder registry's validation. </summary>
    internal Func<LibraryFile, CancellationToken, Task<bool>>? ToneMapAvailableOverride { get; set; }

    /// <summary> Test seam: the metadata path. </summary>
    internal string? MetadataPathOverride { get; set; }

    /// <summary> Test seam: the detectors stage 2 runs (instead of what the host's ffmpeg lists). </summary>
    internal PreviewPlan.Detectors? DetectorsOverride { get; set; }
}

/// <summary>
///     Makes motion previews for the background media-job service, on the
///     CPU at the lowest priority:
///     <list type="number">
///         <item>the file's keyframe index (built in the job when missing);</item>
///         <item><b>stage 1</b>: up to <see cref="PreviewPlan.MaxCandidates"/> candidate windows sampled at a few keyframes each as
///               64×36 luma in one keyframes-only ffmpeg (<see cref="KeyframeDecoder"/>), ranked by <see cref="PreviewPlan.Rank"/>;</item>
///         <item><b>stage 2</b>: the best window is encoded (libx264, <see cref="PreviewPlan.EncodeArguments"/>) with its analysis
///               branch; a window the analysis rejects is discarded and the next one tried (at most <see cref="PreviewPlan.MaxTries"/>);
///               a file over <see cref="PreviewPlan.MaxBytes"/> is encoded once more at the lower cap;</item>
///         <item>the poster — the clip's own first frame — is ingested into the artwork store;</item>
///         <item>the clip is moved into <c>metadataPath/previews/{u[0..2]}/{u}.mp4</c> (<c>u</c> = the asset's hex URL key).</item>
///     </list>
///     A step boundary (<see cref="IMediaJobContext.StepAsync"/>: playback demand, a pause, a better job, a changed file) comes
///     before each ffmpeg (≈ 8 s for a 1080p encode, ≈ 30 s for a 4K HDR source at one thread). A playing title's
///     request stops a running encode at once (the job is queued again). Under <see cref="FfmpegWatch"/>, an ffmpeg that
///     uses CPU without progress, or more CPU than such a job needs, is a failure; one that only gets no CPU (starved behind busy
///     encoders, or blocked on its file) is deferred — never judged by the wall clock alone. An encode that ended
///     early (ffmpeg exits 0 after a read error, with a valid shorter clip) is never published — deferred when its file could not be
///     read meanwhile, a failure otherwise (<see cref="CutShortAsync"/>).
/// </summary>
public sealed partial class PreviewGenerator : IMediaJobHandler, IMediaJobCapped, IMediaJobSettled, IMediaJobVersioned, IMediaJobMaintained
{
    /// <summary>
    ///     Previews the idle path queued (<see cref="MediaJobPriority.Recent"/> or <see cref="MediaJobPriority.Backfill"/>, not
    ///     running) of titles no Home list holds (<see cref="PreviewService.HomeCandidatesAsync"/>): an earlier idle path queued one
    ///     for every title, and they would still be made. A preview <c>/home</c> asked for (<see cref="MediaJobPriority.HomeCandidate"/>:
    ///     a card it showed, featured's never-watched picks included) is kept; finished previews stay until the cap evicts them.
    /// </summary>
    /// <param name="db"> A context. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<IReadOnlyList<int>> StaleAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (_settings == null) return [];
        var queued = await (from a in db.MediaAssets.AsNoTracking()
                            where a.Kind == MediaAssetKind.Preview && a.State == MediaAssetState.Queued && a.Priority >= (int)MediaJobPriority.Recent
                            join i in db.CatalogItems.AsNoTracking() on a.CatalogItemId equals (int?)i.Id
                            select new { a.Id, i.Type, ItemId = i.Id, Show = i.GrandparentId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (queued.Count == 0) return [];
        var cards = (await PreviewService.HomeCandidatesAsync(db, _settings.Current.HomeMinGenreRowItems, cancellationToken).ConfigureAwait(false)).ToHashSet();
        // A movie's card is the movie; an episode's preview is its show's card.
        return queued.Where(q => q.Type == CatalogItemType.Episode ? q.Show is not { } show || !cards.Contains(show) : !cards.Contains(q.ItemId))
                     .Select(q => q.Id).Take(500).ToList();
    }

    /// <summary> Units of a preview job: keyframes + samples, up to <see cref="PreviewPlan.MaxTries"/> encodes, the poster. </summary>
    public const int Units = PreviewPlan.MaxTries + 2;

    /// <summary> Files younger than this are never swept (a job may be writing them). </summary>
    internal static readonly TimeSpan SweepGrace = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, PreviewPlan.Detectors> DetectorsByFfmpeg = new(StringComparer.Ordinal);

    private readonly MediaServerPaths? _paths;
    private readonly MediaServerSettingsStore? _settings;
    private readonly KeyframeIndexService _keyframes;
    private readonly PreviewOptions _options;
    private readonly IArtworkStore? _artwork;
    private readonly PlaybackEncoderRegistry? _encoders;
    private readonly ILogger<PreviewGenerator>? _logger;
    private readonly PreviewIndex? _index;
    private readonly Microsoft.EntityFrameworkCore.IDbContextFactory<MediaServerDbContext>? _contexts;

    /// <summary> Creates the generator (DI). </summary>
    /// <param name="paths"> Storage paths. </param>
    /// <param name="settings"> Settings (metadata path, cap). </param>
    /// <param name="keyframes"> Keyframe indexes. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="artwork"> The artwork store (posters); optional (none). </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="encoders"> Tone-mapper validation (HDR sources); optional. </param>
    /// <param name="index"> The ready previews in memory, kept by this handler's hooks; optional. </param>
    /// <param name="contexts"> mediaserver.db (a ready preview's episode facts for the index); optional. </param>
    public PreviewGenerator(MediaServerPaths paths, MediaServerSettingsStore settings, KeyframeIndexService keyframes, PreviewOptions options, IArtworkStore? artwork = null,
                            ILogger<PreviewGenerator>? logger = null, PlaybackEncoderRegistry? encoders = null, PreviewIndex? index = null,
                            Microsoft.EntityFrameworkCore.IDbContextFactory<MediaServerDbContext>? contexts = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(options);
        _paths     = paths;
        _settings  = settings;
        _keyframes = keyframes;
        _options   = options;
        _artwork   = artwork;
        _logger    = logger;
        _encoders  = encoders;
        _index     = index;
        _contexts  = contexts;
    }

    /// <summary> Test constructor: previews under <see cref="PreviewOptions.MetadataPathOverride"/>, no settings. </summary>
    /// <param name="keyframes"> Keyframe indexes. </param>
    /// <param name="options"> Tunables (the metadata path override is required). </param>
    /// <param name="artwork"> The artwork store, if posters are wanted. </param>
    internal PreviewGenerator(KeyframeIndexService keyframes, PreviewOptions options, IArtworkStore? artwork = null)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.MetadataPathOverride);
        _keyframes = keyframes;
        _options   = options;
        _artwork   = artwork;
    }

    /// <inheritdoc/>
    public MediaAssetKind Kind => MediaAssetKind.Preview;

    /// <inheritdoc/>
    public long CapBytes(MediaServerSettings settings) => (long)Math.Max(1, settings.PreviewCacheMaxGb) << 30;

    /// <inheritdoc/>
    public int GeneratorVersion => PreviewPlan.GeneratorVersion;

    /// <summary> Folder of every preview. </summary>
    public string PreviewRoot => Path.Combine(_options.MetadataPathOverride ?? _paths!.ResolveMetadataPath(_settings!.Current), "previews");

    /// <summary> Where the preview of URL key <paramref name="urlKey"/> lives (no request text ever reaches a path: the key is validated hex). </summary>
    /// <param name="urlKey"> An asset URL key (64 lower-case hex). </param>
    public string PreviewPath(string urlKey)
    {
        if (!TrickplayLayout.IsKey(urlKey)) throw new ArgumentException("Not a URL key.", nameof(urlKey));
        return Path.Combine(PreviewRoot, urlKey[..2], urlKey + ".mp4");
    }

    /******************************************************************
     *  URL tokens
     ******************************************************************/

    /// <summary> Path prefix of every preview URL. </summary>
    public const string UrlPrefix = "/api/media/v1/previews/";

    /// <summary> The preview URL of an asset's hex URL key: <c>/api/media/v1/previews/{base64url of its 32 bytes}.mp4</c> (43 characters). </summary>
    /// <param name="urlKey"> The asset's URL key (64 lower-case hex). </param>
    public static string Url(string urlKey) => UrlPrefix + Token(urlKey) + ".mp4";

    /// <summary> The URL token of a hex URL key (base64url without padding: the player's <c>[A-Za-z0-9_-]{16,128}</c>). </summary>
    /// <param name="urlKey"> The asset's URL key (64 lower-case hex). </param>
    public static string Token(string urlKey)
    {
        if (!TrickplayLayout.IsKey(urlKey)) throw new ArgumentException("Not a URL key.", nameof(urlKey));
        return Convert.ToBase64String(Convert.FromHexString(urlKey)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    ///     The hex URL key of a URL token: false unless it is exactly 43 base64url characters in their one canonical form (the last
    ///     character's unused bits zero) — so one file has exactly one URL, and case or padding variants are not found.
    /// </summary>
    /// <param name="token"> The URL segment before <c>.mp4</c>. </param>
    /// <param name="urlKey"> The hex key. </param>
    public static bool TryResolve(string? token, out string urlKey)
    {
        urlKey = "";
        if (token is not { Length: 43 }) return false;
        foreach (var c in token)
            if (c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "="); }
        catch (FormatException) { return false; }
        if (bytes.Length != 32) return false;
        var hex = Convert.ToHexStringLower(bytes);
        if (!string.Equals(Token(hex), token, StringComparison.Ordinal)) return false;
        urlKey = hex;
        return true;
    }

    /******************************************************************
     *  Run
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var asset = context.Asset;
        var file  = context.File;
        if (PreviewPlan.FromJson(asset.ParamsJson) is not { } plan) return MediaJobResult.Unavailable("The preview parameters are not readable.");
        if (asset.UrlKey is not { } urlKey || !TrickplayLayout.IsKey(urlKey)) return MediaJobResult.Failure("The asset has no URL key.");
        if (file.Path.IndexOfAny(['\n', '\r', '\0']) >= 0) return MediaJobResult.Unavailable("The file name cannot be read by the preview generator.");
        if (PreviewPlan.For(file) is null) return MediaJobResult.Unavailable("The file cannot have a preview (no picture, too short, or Dolby Vision profile 5).");
        if (plan.ToneMap && !await ToneMapAvailableAsync(file, cancellationToken).ConfigureAwait(false))
            return MediaJobResult.Unavailable("No CPU tone mapper (zscale) is validated on this host.");

        // ---- 1. keyframes ----
        await context.StepAsync(0, 0, cancellationToken).ConfigureAwait(false);
        // A busy index builder, or a packet scan its file cut short, defers the job (KeyframeDecoder.IndexAsync).
        var index = await KeyframeDecoder.IndexAsync(_keyframes, file, cancellationToken).ConfigureAwait(false);
        if (index is not { } built || !built.IsWellFormed()) return MediaJobResult.Failure("No keyframe index could be built.");
        var candidates = plan.Candidates(built.Keyframes);
        if (candidates.Count == 0) return MediaJobResult.Unavailable("No keyframe inside the preview range.");

        // ---- 2. stage 1: luma samples of every candidate, one keyframes-only pass ----
        await context.StepAsync(1, 0, cancellationToken).ConfigureAwait(false);
        var (samples, sampleFailure) = await SampleAsync(context, plan, candidates, built.Keyframes, cancellationToken).ConfigureAwait(false);
        if (sampleFailure != null) return MediaJobResult.Failure(sampleFailure);
        var ranked = plan.Rank(samples);
        var usable = ranked.Where(c => c.Rejected == null).Take(PreviewPlan.MaxTries).ToList();
        // A title dark throughout still gets its best window (stage 2 still refuses black, frozen or flashing ones).
        if (usable.Count == 0) usable = ranked.Where(c => c.Rejected == "dark").Take(PreviewPlan.MaxTries).ToList();
        if (usable.Count == 0)
            return MediaJobResult.Unavailable("No window passed the picture checks (" + string.Join(", ", ranked.Select(c => c.Rejected).Distinct()) + ").");

        // ---- 3. stage 2: encode the best window with its analysis branch; the next on a rejection ----
        var detectors = _options.DetectorsOverride ?? await DetectorsAsync(context.FfmpegPath, cancellationToken).ConfigureAwait(false);
        var clip = Path.Combine(context.ScratchDirectory, "preview.mp4");
        var verdicts = new List<string>();
        for (var attempt = 0; attempt < usable.Count; attempt++)
        {
            await context.StepAsync(2 + attempt, 0, cancellationToken).ConfigureAwait(false);
            var start = usable[attempt].Start;
            var sightings = context.FileUnreachableSightings();
            var (exit, log, end, advanced, readFailed) = await RunAsync(context, plan.EncodeArguments(file, start, PreviewPlan.RateKbps, clip, detectors), null,
                                                                        cancellationToken).ConfigureAwait(false);
            if (Ended(end, advanced, "The preview encode") is { } stopped) return stopped;
            if (exit != 0 || !File.Exists(clip)) return MediaJobResult.Failure("The preview encode failed: " + Tail(log));
            if (await CutShortAsync(context, plan, start, clip, readFailed, sightings, "The preview encode", cancellationToken).ConfigureAwait(false) is { } shortClip)
                return shortClip;
            var verdict = PreviewPlan.Verify(log);
            if (!verdict.Passed)
            {
                verdicts.Add(verdict.Rejected!);
                File.Delete(clip);
                continue;
            }
            var rate = PreviewPlan.RateKbps;
            if (new FileInfo(clip).Length > PreviewPlan.MaxBytes)
            {
                // The re-encode is a unit of its own (pause, playback demand and better work are honoured first).
                await context.StepAsync(2 + attempt, 0, cancellationToken).ConfigureAwait(false);
                rate = PreviewPlan.FallbackRateKbps;
                sightings = context.FileUnreachableSightings();
                (exit, log, end, advanced, readFailed) = await RunAsync(context, plan.EncodeArguments(file, start, rate, clip, new PreviewPlan.Detectors(false, false, false)),
                                                                        null, cancellationToken).ConfigureAwait(false);
                if (Ended(end, advanced, "The preview re-encode") is { } refused) return refused;
                if (exit != 0 || !File.Exists(clip)) return MediaJobResult.Failure("The preview encode failed: " + Tail(log));
                if (await CutShortAsync(context, plan, start, clip, readFailed, sightings, "The preview re-encode", cancellationToken).ConfigureAwait(false) is { } shortAgain)
                    return shortAgain;
                if (new FileInfo(clip).Length > PreviewPlan.MaxBytes) return MediaJobResult.Failure("The preview stays over the player's size limit.");
            }

            // ---- 4. the poster: the clip's own first frame ----
            await context.StepAsync(2 + PreviewPlan.MaxTries, 0, cancellationToken).ConfigureAwait(false);
            var poster = await PosterAsync(context, plan, clip, cancellationToken).ConfigureAwait(false);

            // ---- 5. publish the file (temp + rename) ----
            var bytes = Publish(urlKey, clip);
            return MediaJobResult.Done(bytes, poster, plan.ResultJson(start, rate, attempt + 1, verdicts));
        }
        return MediaJobResult.Unavailable("Every tried window failed the picture checks (" + string.Join(", ", verdicts) + ").");
    }

    /// <summary>
    ///     An ffmpeg that did not run to its end: stuck or over its CPU limit → a failure; starved → deferred
    ///     (thrown: no attempt counted, nothing published; after frames came, not counted in a row); null when it ran to its end.
    /// </summary>
    private static MediaJobResult? Ended(KeyframeDecodeEnd end, bool advanced, string what)
    {
        if (KeyframeDecoder.Deferral(end, advanced, char.ToLowerInvariant(what[0]) + what[1..]) is { } deferral) throw deferral;
        return KeyframeDecoder.Failure(end, what) is { } failure ? MediaJobResult.Failure(failure) : null;
    }

    /// <summary>
    ///     An encode that ran to its end but made a clip shorter than its window — ffmpeg exits 0 after a read error
    ///     (<c>Error during demuxing: Input/output error</c>) with a valid, shorter MP4. The clip's duration (ffprobe, exact) must reach
    ///     <c>min(ClipSeconds, file end − start)</c> less one frame. A shorter one is deferred, without progress, when the encode's
    ///     stderr said the file could not be read (<see cref="KeyframeDecoder.IsReadFailure"/>) or a look at the job's file found it out
    ///     of reach meanwhile (<paramref name="sightings"/>); otherwise it is a failure (the video ends inside the window). Null when
    ///     the clip is whole.
    /// </summary>
    /// <param name="context"> The job. </param>
    /// <param name="plan"> The preview plan (container start, output frame rate). </param>
    /// <param name="start"> The window's first keyframe (source PTS). </param>
    /// <param name="clip"> The encoded clip. </param>
    /// <param name="readFailed"> Whether the encode's stderr had a read failure. </param>
    /// <param name="sightings"> <see cref="IMediaJobContext.FileUnreachableSightings"/> before the encode. </param>
    /// <param name="what"> What was encoded, as the start of a sentence. </param>
    /// <param name="cancellationToken"> The job's token. </param>
    /// <exception cref="MediaJobInterruptedException"> Deferred: the file could not be read while it was encoded. </exception>
    private async Task<MediaJobResult?> CutShortAsync(IMediaJobContext context, PreviewPlan plan, double start, string clip, bool readFailed, long sightings, string what,
                                                      CancellationToken cancellationToken)
    {
        var file = context.File;
        var rate = plan.FrameRate ?? file.FrameRate ?? 24;
        var frame = double.IsFinite(rate) && rate > 0 ? 1 / rate : 1 / 24.0;
        var left = file.DurationSeconds is { } duration && double.IsFinite(duration) ? plan.ContainerStart + duration - start : double.PositiveInfinity;
        var wanted = Math.Min(PreviewPlan.ClipSeconds, left);
        var encoded = await ClipSecondsAsync(context, clip, cancellationToken).ConfigureAwait(false);
        if (encoded is { } seconds && seconds >= wanted - frame - 0.001) return null;
        var made = encoded is { } known ? known.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " s" : "an unreadable clip";
        if (readFailed || context.FileUnreachableSightings(lookNow: true) != sightings)
            throw KeyframeDecoder.Deferral(KeyframeDecodeEnd.Unreadable, false, char.ToLowerInvariant(what[0]) + what[1..])!;
        return MediaJobResult.Failure($"{what} ended early ({made} of {wanted.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} s).");
    }

    /// <summary> The duration of an encoded clip (ffprobe <c>format=duration</c>, adopted by the job), or null when it cannot be read. </summary>
    private static async Task<double?> ClipSecondsAsync(IMediaJobContext context, string clip, CancellationToken cancellationToken)
    {
        // The job's own ffprobe (not PlaybackBinaries.FfprobePath directly): one MediaProcess run adopted by the job (lowest
        // priority, killed with it), 30 s.
        var output = new CapturedOutput();
        MediaProcessResult run;
        try
        {
            run = await MediaProcess.RunAsync(new ProcessSpec
            {
                FileName = context.FfprobePath, Arguments = ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", PlaybackBinaries.FileUrl(clip)],
                Timeout = TimeSpan.FromSeconds(30), ReadOutput = output.ReadAsync, Started = context.Adopt,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
        if (run.End == MediaProcessEnd.Cancelled) cancellationToken.ThrowIfCancellationRequested();
        return run.Succeeded && double.TryParse(output.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
               && double.IsFinite(seconds) ? seconds : null;
    }

    private async Task<bool> ToneMapAvailableAsync(LibraryFile file, CancellationToken cancellationToken)
    {
        if (_options.ToneMapAvailableOverride is { } over) return await over(file, cancellationToken).ConfigureAwait(false);
        if (_encoders == null) return false;
        var mappers = await _encoders.ToneMappersAsync(cancellationToken).ConfigureAwait(false);
        var hlg = string.Equals(file.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase) || file.HdrFormat == HdrFormat.Hlg;
        return mappers.Mappers.Any(m => m.Mapper == ToneMapper.Zscale && m.SoftwareFrames && (!hlg || m.Hlg));
    }

    /// <summary>
    ///     Stage 1: the 64×36 luma samples of every candidate window (one keyframes-only ffmpeg over their distinct keyframes),
    ///     with a failure text when that ffmpeg was stuck or over its CPU limit (never ranked from a cut-short pass). Keyframes
    ///     that decoded nothing are read once more (the decoder's retry), and a pass its file cut short is deferred.
    /// </summary>
    private async Task<(Dictionary<double, IReadOnlyList<LumaSample>> Samples, string? Failure)> SampleAsync(IMediaJobContext context, PreviewPlan plan, IReadOnlyList<double> candidates,
                                                                                  IReadOnlyList<double> keyframes, CancellationToken cancellationToken)
    {
        var perWindow = candidates.ToDictionary(start => start, start => PreviewPlan.SampleKeyframes(start, keyframes));
        var distinct = perWindow.Values.SelectMany(k => k).Distinct().Order().ToList();
        var chain = (plan.Deinterlace ? FfmpegPlaybackArgs.Deinterlacer + "," : "")
                    + (plan.ToneMap
                          ? FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Zscale, PreviewPlan.SampleWidth, PreviewPlan.SampleHeight)
                          : $"scale={PreviewPlan.SampleWidth}:{PreviewPlan.SampleHeight}:flags=area{KeyframeDecoder.MatrixOption(context.File.ColorSpace, context.File.Width, context.File.Height)}")
                    + ",format=gray";
        var frames = new byte[distinct.Count][];
        var decoded = await KeyframeDecoder.DecodeAsync(context, distinct, keyframes, KeyframeDecoder.MarginOf(context.File), chain, "gray", PreviewPlan.SampleWidth * PreviewPlan.SampleHeight,
                                                        (entry, frame) => frames[entry] = (byte[])frame.Clone(), _options.Limits, _logger, cancellationToken).ConfigureAwait(false);
        if (KeyframeDecoder.Deferral(decoded, "the preview's keyframe samples") is { } deferral) throw deferral;
        if (KeyframeDecoder.Failure(decoded.End, "The preview's keyframe samples") is { } failure) return ([], failure);
        var byTime = new Dictionary<double, LumaSample>();
        for (var i = 0; i < distinct.Count; i++)
            if (frames[i] is { } pixels) byTime[distinct[i]] = new LumaSample(distinct[i], pixels);
        return (perWindow.ToDictionary(w => w.Key, w => (IReadOnlyList<LumaSample>)w.Value.Where(byTime.ContainsKey).Select(k => byTime[k]).ToList()), null);
    }

    /// <summary> The poster (the clip's first frame) ingested into the artwork store; null without a store or when it fails (the preview still ships). </summary>
    private async Task<string?> PosterAsync(IMediaJobContext context, PreviewPlan plan, string clip, CancellationToken cancellationToken)
    {
        if (_artwork == null) return null;
        var frame = new byte[plan.Width * plan.Height * 4];
        var (exit, _, end, _, _) = await RunAsync(context, plan.PosterArguments(clip), frame, cancellationToken).ConfigureAwait(false);
        if (exit != 0 || end != KeyframeDecodeEnd.Finished) return null;
        try
        {
            var jpeg = KeyframeDecoder.EncodeJpeg(frame, plan.Width, plan.Height, _options.PosterQuality);
            return (await _artwork.IngestFromBytesAsync(jpeg, cancellationToken).ConfigureAwait(false)).Key;
        }
        catch (Exception ex) when (ex is ArtworkRejectedException or IOException or InvalidOperationException)
        {
            _logger?.LogDebug(ex, "Previews: the poster of file {FileId} could not be stored", context.File.Id);
            return null;
        }
    }

    /// <summary>
    ///     Runs one ffmpeg of the job (adopted: lowest priority, killed with the job). Fills <paramref name="stdout"/> when given (else
    ///     stdout is drained); returns the exit code (−1 when killed), the stderr lines (bounded), how it ended and whether it advanced.
    ///     ffmpeg reports its progress every 2 s (<c>-progress pipe:2</c>); a moving frame count (or output bytes)
    ///     is progress. An <see cref="FfmpegWatch"/> under <see cref="PreviewOptions.Limits"/> stops it — stuck after
    ///     <see cref="PreviewOptions.StallCpu"/> of CPU without progress, over <see cref="PreviewOptions.EncodeCpuLimit"/> of CPU in all,
    ///     or starved after <see cref="PreviewOptions.IdleTimeout"/> of wall-clock time without progress. Also returned: whether a
    ///     stderr line said the file could not be read (<see cref="KeyframeDecoder.IsReadFailure"/>; kept or not in the log tail).
    /// </summary>
    private async Task<(int Exit, List<string> Log, KeyframeDecodeEnd End, bool Advanced, bool ReadFailed)> RunAsync(IMediaJobContext context,
                                                                                     IReadOnlyList<string> arguments, byte[]? stdout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Started (adopted by the job: lowest priority, killed with it) and stopped through MediaProcess; the readers
        // below follow its progress and output.
        using var process = MediaProcess.Start(new ProcessSpec
        {
            FileName = context.FfmpegPath, Arguments = ["-progress", "pipe:2", "-stats_period", "2", .. arguments], Started = context.Adopt,
        });
        using var kill = limit.Token.Register(() => MediaProcess.TryKill(process));
        var watch = new FfmpegWatch(process, _options.Limits, limit);
        var lastFrame = -1L;
        // The detectors' findings are kept whole (bounded); of everything else only the tail (the reason of a failure).
        var findings = new List<string>();
        var tail = new Queue<string>();
        var readFailed = false;
        var stderr = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (line.Length > 4096) continue;
                    if (ProgressLine().IsMatch(line))
                    {
                        // -progress: a moving frame count is progress; the key=value lines are not kept in the log.
                        if (line.StartsWith("frame=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(6), out var frame) && frame > lastFrame)
                        {
                            lastFrame = frame;
                            watch.Progress();
                        }
                        continue;
                    }
                    if (!readFailed && KeyframeDecoder.IsReadFailure(line)) readFailed = true;
                    lock (findings)
                    {
                        if (line.Contains("black_start", StringComparison.Ordinal) || line.Contains("freezedetect.freeze_start", StringComparison.Ordinal)
                            || line.Contains("lavfi.scd.", StringComparison.Ordinal))
                        {
                            if (findings.Count < 2000) findings.Add(line);
                        }
                        else
                        {
                            tail.Enqueue(line);
                            if (tail.Count > 40) tail.Dequeue();
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* gone */ }
        }, CancellationToken.None);
        var output = Task.Run(async () =>
        {
            try
            {
                var stream = process.StandardOutput.BaseStream;
                if (stdout == null)
                {
                    var sink = new byte[64 * 1024];
                    while (await stream.ReadAsync(sink, CancellationToken.None).ConfigureAwait(false) > 0) { /* drained */ }
                    return;
                }
                var read = 0;
                while (read < stdout.Length)
                {
                    var n = await stream.ReadAsync(stdout.AsMemory(read), CancellationToken.None).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                    watch.Progress();
                }
                var rest = new byte[64 * 1024];
                while (await stream.ReadAsync(rest, CancellationToken.None).ConfigureAwait(false) > 0) { /* past the one frame */ }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* gone */ }
        }, CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogDebug("Previews: an ffmpeg of file {FileId} stopped: {End}", context.File.Id, watch.End);
        }
        finally
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            await MediaProcess.StopAsync(process, TimeSpan.FromSeconds(10)).ConfigureAwait(false);   // killed; reaped by the job after it
            try { await Task.WhenAll(stderr, output).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { /* the pipes close with the process */ }
            PlaybackProcess.DisposeStreams(process);
        }
        cancellationToken.ThrowIfCancellationRequested();
        int exit;
        try { exit = process.HasExited ? process.ExitCode : -1; }
        catch (InvalidOperationException) { exit = -1; }
        lock (findings) return (exit, [.. findings, .. tail], watch.End, watch.Advanced, readFailed);
    }

    /// <summary> A <c>-progress</c> line (<c>key=value</c>, no spaces). </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9_]+=\S*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ProgressLine();

    private static string Tail(List<string> log) => string.Join(" | ", log.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(3));

    /// <summary> Which stage-2 detectors the ffmpeg at <paramref name="ffmpeg"/> has (asked once per binary; none when the question fails). </summary>
    private static async Task<PreviewPlan.Detectors> DetectorsAsync(string ffmpeg, CancellationToken cancellationToken)
    {
        if (DetectorsByFfmpeg.TryGetValue(ffmpeg, out var known)) return known;
        var found = new PreviewPlan.Detectors(false, false, false);
        try
        {
            // One MediaProcess run at the lowest priority, 30 s (a run past it is killed).
            var output = new CapturedOutput();
            var run = await MediaProcess.RunAsync(new ProcessSpec
            {
                FileName = ffmpeg, Arguments = ["-hide_banner", "-nostdin", "-filters"], RedirectStandardInput = false,
                Timeout = TimeSpan.FromSeconds(30), ReadOutput = output.ReadAsync, Started = process => BackgroundProcessPriority.Apply(process),
            }, cancellationToken).ConfigureAwait(false);
            if (run.End == MediaProcessEnd.Cancelled) cancellationToken.ThrowIfCancellationRequested();
            if (run.End == MediaProcessEnd.Exited)
            {
                var text = output.Text;
                static bool Has(string list, string name) => list.Split('\n').Any(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var filter, ..] && filter == name);
                found = new PreviewPlan.Detectors(Has(text, "blackdetect"), Has(text, "freezedetect"), Has(text, "scdet"));
                if (!Has(text, "nullsink") || !Has(text, "split")) found = new PreviewPlan.Detectors(false, false, false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // An ffmpeg that cannot list its filters: stage 2 is skipped (stage 1 still chose the window).
        }
        DetectorsByFfmpeg[ffmpeg] = found;
        return found;
    }

    /// <summary> Moves a finished clip into place (temp file + rename); returns its length. </summary>
    private long Publish(string urlKey, string clip)
    {
        var path = PreviewPath(urlKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(clip, temp);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return new FileInfo(path).Length;
    }

    /******************************************************************
     *  Life cycle hooks (the in-memory index /home reads)
     ******************************************************************/

    /// <inheritdoc/>
    public async Task ReadyAsync(MediaAsset asset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (_index == null || _contexts == null) return;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in await PreviewService.QueryAsync(db, asset.Id, cancellationToken).ConfigureAwait(false)) _index.Add(entry);
    }

    /// <inheritdoc/>
    public Task DroppedAsync(MediaAsset asset, MediaAssetState wasState, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        _index?.Remove(asset.Id);
        return Task.CompletedTask;
    }

    /******************************************************************
     *  Housekeeping
     ******************************************************************/

    /// <inheritdoc/>
    public long Delete(MediaAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.UrlKey is not { } urlKey || !TrickplayLayout.IsKey(urlKey)) return 0;
        try
        {
            var info = new FileInfo(PreviewPath(urlKey));
            if (!info.Exists) return 0;
            var length = info.Length;
            info.Delete();
            return length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Previews: a file could not be deleted (the next sweep retries)");
            return 0;
        }
    }

    /// <inheritdoc/>
    public int Sweep(IReadOnlyCollection<MediaAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var root = PreviewRoot;
        if (!Directory.Exists(root)) return 0;
        var named = new HashSet<string>(assets.Select(a => a.UrlKey).OfType<string>().Where(TrickplayLayout.IsKey), StringComparer.Ordinal);
        var deleted = 0;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(folder);
            if (name.Length != 2 || !name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) continue;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var fileName = Path.GetFileName(file);
                var orphan = fileName.EndsWith(".tmp", StringComparison.Ordinal)
                             || (fileName.EndsWith(".mp4", StringComparison.Ordinal) && TrickplayLayout.IsKey(fileName[..^4]) && !named.Contains(fileName[..^4]));
                if (!orphan) continue;                               // never a file this generator did not name
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < SweepGrace) continue;
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogDebug(ex, "Previews: an orphaned file could not be deleted");
                }
            }
        }
        return deleted;
    }
}
