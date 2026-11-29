using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Sessions;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary> Tunables and test seams of resume frames (<see cref="ResumeFrameGenerator"/>, <see cref="ResumeFrameService"/>). </summary>
public sealed class ResumeFrameOptions
{
    /// <summary> JPEG quality of a resume frame. </summary>
    public int JpegQuality { get; set; } = 90;

    /// <summary> The most CPU time the one-frame decode may use (a failure past it). </summary>
    public TimeSpan DecodeCpuLimit { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> CPU time the decode may use without a frame before it counts as stuck (a failure). </summary>
    public TimeSpan StallCpu { get; set; } = FfmpegLimits.DefaultStall;

    /// <summary> Wall-clock time without a frame after which the job is deferred (starved or blocked; no attempt). </summary>
    public TimeSpan IdleTimeout { get; set; } = FfmpegLimits.DefaultIdle;

    /// <summary> The limits of the decode's ffmpeg. </summary>
    internal FfmpegLimits Limits => new(DecodeCpuLimit, StallCpu, IdleTimeout);

    /// <summary> Test seam: no resume frame is requested (the session harnesses' default; tests that want them turn them on). </summary>
    internal bool Disabled { get; set; }

    /// <summary>
    ///     Frames one profile may ask for per <see cref="SavedWindow"/> through positions saved without a session
    ///     (<c>PUT /items/{id}/state</c>); more are dropped (asked again by the next save). 0 = none (only sessions make frames).
    /// </summary>
    public int SavedPerWindow { get; set; } = 20;

    /// <summary> The window of <see cref="SavedPerWindow"/>. </summary>
    public TimeSpan SavedWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Frames one profile may ask for per <see cref="EndedWindow"/> through ended sessions and late final
    ///     positions; more are dropped (the next session end asks again). 0 = none.
    /// </summary>
    public int EndedPerWindow { get; set; } = 30;

    /// <summary> The window of <see cref="EndedPerWindow"/>. </summary>
    public TimeSpan EndedWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary> Frames kept per profile (the newest; maintenance drops the rest). </summary>
    public int MaxPerProfile { get; set; } = 200;

    /// <summary>
    ///     A dropped frame's picture stored this recently is not deleted at once (a job may have just made the same picture and
    ///     not recorded it yet); a later maintenance pass deletes it instead (pending list).
    /// </summary>
    public TimeSpan PictureDeleteGrace { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary> Pictures waiting for that later delete (more are left to the artwork collector). </summary>
    public int MaxPendingPictureDeletes { get; set; } = 4096;

    /// <summary>
    ///     A late final position of an ended session asks for its frame once no other late position came for this
    ///     long (the request then reads the position stored last).
    /// </summary>
    public TimeSpan LateFrameQuiet { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary> … but never later than this after the first late position. </summary>
    public TimeSpan LateFrameMaxWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Test seam: whether a CPU tone mapper (zscale) may be used, instead of the encoder registry's validation. </summary>
    internal Func<LibraryFile, CancellationToken, Task<bool>>? ToneMapAvailableOverride { get; set; }
}

/// <summary>
///     The plan of one resume frame — pure: the picture at the keyframe at or before a profile's stored resume position
///     (seconds from the container start, so source PTS <c>start + position</c>), the source's display size fitted into
///     <see cref="BoxWidth"/>×<see cref="BoxHeight"/> (never enlarged; ≥ 1280 wide for any HD source), tone-mapped from HDR.
/// </summary>
/// <param name="Width"> Output width, px. </param>
/// <param name="Height"> Output height, px. </param>
/// <param name="ToneMap"> Whether the picture is tone-mapped from HDR (zscale). </param>
/// <param name="Deinterlace"> Whether the source is interlaced. </param>
/// <param name="PositionSeconds"> The stored resume position it is for. </param>
/// <param name="ContainerStart"> The container start (source PTS of the first packet). </param>
public sealed record ResumeFramePlan(int Width, int Height, bool ToneMap, bool Deinterlace, double PositionSeconds, double ContainerStart)
{
    /// <summary> Version of the generator: bump when the output for the same inputs changes (part of every content key). </summary>
    public const int GeneratorVersion = 1;

    /// <summary>
    ///     The largest frame — a 4K source's own width, so a Continue stage on a 4K-density screen shows the picture unscaled
    ///     (a 1920 frame there is enlarged 2.04×). Smaller sources keep their size; the output size is part of the content key,
    ///     so frames of another size stay valid until the next stop replaces them.
    /// </summary>
    public const int BoxWidth = 3840;

    /// <summary> Height of the box of <see cref="BoxWidth"/>. </summary>
    public const int BoxHeight = 2160;

    /// <summary> Source PTS of the resume position. </summary>
    public double Target => ContainerStart + PositionSeconds;

    /// <summary> The plan for <paramref name="file"/> at <paramref name="storedPosition"/>, or null when the file has no picture (or is Dolby Vision profile 5). </summary>
    /// <param name="file"> The version the profile resumes. </param>
    /// <param name="storedPosition"> The stored resume position (seconds from the container start). </param>
    public static ResumeFramePlan? For(LibraryFile file, double storedPosition)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Kind != LibraryFileKind.Video || string.IsNullOrEmpty(file.VideoCodec) || file.Width is not > 0 || file.Height is not > 0) return null;
        if (file.DolbyVisionProfile == 5 || !double.IsFinite(storedPosition) || storedPosition <= 0) return null;
        var (width, height) = PreviewPlan.FitDisplay(file.Width.Value, file.Height.Value, file.SarNum, file.SarDen, file.Rotation, BoxWidth, BoxHeight);
        var start = file.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
        return new ResumeFramePlan(width, height, TrickplaySource.Of(file).NeedsToneMap, PreviewPlan.IsInterlaced(file.FieldOrder), storedPosition, start);
    }

    /// <summary>
    ///     The keyframe shown: the last one at or before <see cref="Target"/> (a millisecond of rounding allowed), else the first.
    ///     <paramref name="keyframes"/> are ascending source PTS.
    /// </summary>
    /// <param name="keyframes"> The file's keyframes. </param>
    public double KeyframeFor(IReadOnlyList<double> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        if (keyframes.Count == 0) throw new ArgumentException("No keyframes.", nameof(keyframes));
        var chosen = keyframes[0];
        foreach (var keyframe in keyframes)
        {
            if (keyframe > Target + 0.001) break;
            chosen = keyframe;
        }
        return chosen;
    }

    /// <summary>
    ///     The content key: SHA-256 over the profile, the title, the file version, the generator version, the position
    ///     (ms) and the output, 64 lower-case hex — one frame per profile and position. Never sent to players.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="itemId"> The movie or episode. </param>
    /// <param name="file"> The version. </param>
    public string ContentKey(int userId, int itemId, LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var text = string.Join('|', "snacks-asset-v1", "resumeframe", "u" + userId.ToString(CultureInfo.InvariantCulture), "i" + itemId.ToString(CultureInfo.InvariantCulture),
                               file.Id.ToString(CultureInfo.InvariantCulture), file.Size.ToString(CultureInfo.InvariantCulture),
                               file.Mtime.ToString(CultureInfo.InvariantCulture), GeneratorVersion.ToString(CultureInfo.InvariantCulture),
                               "p" + ((long)Math.Round(PositionSeconds * 1000)).ToString(CultureInfo.InvariantCulture),
                               Width.ToString(CultureInfo.InvariantCulture) + "x" + Height.ToString(CultureInfo.InvariantCulture), ToneMap ? "tonemap" : "sdr");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary> The picture chain: deinterlace, scale (or zscale tone map) to the output size, square pixels, RGBA. </summary>
    /// <param name="file"> The source (its colour tags decide the untagged-matrix rule). </param>
    public string Chain(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return (Deinterlace ? FfmpegPlaybackArgs.Deinterlacer + "," : "")
               + (ToneMap
                     ? FfmpegPlaybackArgs.ScaleAndMap(ToneMapper.Zscale, Width, Height)
                     : string.Create(CultureInfo.InvariantCulture, $"scale={Width}:{Height}:flags=bicubic{KeyframeDecoder.MatrixOption(file.ColorSpace, file.Width, file.Height)}"))
               + ",setsar=1,format=rgba";
    }

    /// <summary> JSON of the plan (<see cref="MediaAsset.ParamsJson"/>). </summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary> The plan stored in <paramref name="json"/>, or null. </summary>
    /// <param name="json"> <see cref="MediaAsset.ParamsJson"/>. </param>
    public static ResumeFramePlan? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var plan = JsonSerializer.Deserialize<ResumeFramePlan>(json, Json);
            return plan is { Width: > 0, Height: > 0 } && double.IsFinite(plan.PositionSeconds) ? plan : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

/// <summary>
///     Makes resume frames for the background media-job service: one
///     keyframes-only decode of the keyframe at or before the profile's resume position (<see cref="KeyframeDecoder"/>, one entry;
///     no transcode), tone-mapped and scaled, JPEG q90, ingested into the artwork store (its key on the asset row, referenced for
///     the artwork garbage collector). Players see it as <c>userState.resumeFrame</c> (an artwork token URL), read in
///     <c>UserStates.ReadAsync</c> — every <c>userState</c> of that title for that profile — while the title is in progress: the frame
///     of the stored position once it is ready, until then the newest one, of the previous stop.
///     <list type="bullet">
///         <item><b>Ready:</b> older frames of the same profile and title are dropped, and the profile's new state is published
///               (<c>userState.changed</c>; the state revision moves every ETag that carries it).</item>
///         <item><b>Dropped</b> (a ready frame): the profile's state revision is bumped; the picture is deleted from the artwork
///               store at once unless another asset or a catalog column still names it, or it was stored within
///               <see cref="ResumeFrameOptions.PictureDeleteGrace"/> (a running job may have just made the same picture) — such a
///               young picture is deleted by a later maintenance pass (<see cref="HousekeepAsync"/>).</item>
///         <item><b>Maintenance:</b> frames whose profile moved on (watched, hidden from Continue, out of Continue's window, or no
///               state; another position only once a newer frame is ready) are dropped; also frames of
///               a purged title (no item any more) and all but the newest <see cref="ResumeFrameOptions.MaxPerProfile"/> of a
///               profile.</item>
///     </list>
/// </summary>
public sealed class ResumeFrameGenerator : IMediaJobHandler, IMediaJobSettled, IMediaJobMaintained, IMediaJobHousekeeping
{
    /// <summary> A frame whose position is this close to the stored one is shown (the stored position is the frame's). </summary>
    public const double PositionTolerance = 1.0;

    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly KeyframeIndexService _keyframes;
    private readonly ResumeFrameOptions _options;
    private readonly IArtworkStore? _artwork;
    private readonly UserStateNotifier? _notifier;
    private readonly MediaServerPeers? _peers;
    private readonly PlaybackEncoderRegistry? _encoders;
    private readonly ILogger<ResumeFrameGenerator>? _logger;

    /// <summary> Pictures of dropped frames that were too young to delete (key → maintenance passes tried). </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _pendingPictures = new(StringComparer.Ordinal);

    /// <summary> Maintenance passes a young picture is retried for before it is left to the artwork collector. </summary>
    internal const int PendingPicturePasses = 20;

    /// <summary> Pictures waiting for a later delete (diagnostics, tests). </summary>
    internal int PendingPictureDeletes => _pendingPictures.Count;

    /// <summary> Creates the generator (DI). </summary>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="keyframes"> Keyframe indexes. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="artwork"> The artwork store (where frames live); optional (none: every job fails). </param>
    /// <param name="notifier"> Per-profile state revisions and <c>userState.changed</c>; optional. </param>
    /// <param name="peers"> The media-job service, resolved on first use (it depends on this handler); optional. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="encoders"> Tone-mapper validation (HDR sources); optional. </param>
    public ResumeFrameGenerator(IDbContextFactory<MediaServerDbContext> contexts, KeyframeIndexService keyframes, ResumeFrameOptions options, IArtworkStore? artwork = null,
                                UserStateNotifier? notifier = null, MediaServerPeers? peers = null, ILogger<ResumeFrameGenerator>? logger = null,
                                PlaybackEncoderRegistry? encoders = null)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(options);
        _contexts  = contexts;
        _keyframes = keyframes;
        _options   = options;
        _artwork   = artwork;
        _notifier  = notifier;
        _peers     = peers;
        _logger    = logger;
        _encoders  = encoders;
    }

    /// <inheritdoc/>
    public MediaAssetKind Kind => MediaAssetKind.ResumeFrame;

    /******************************************************************
     *  Run
     ******************************************************************/

    /// <inheritdoc/>
    public async Task<MediaJobResult> RunAsync(IMediaJobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var file = context.File;
        if (ResumeFramePlan.FromJson(context.Asset.ParamsJson) is not { } plan) return MediaJobResult.Unavailable("The resume-frame parameters are not readable.");
        if (_artwork == null) return MediaJobResult.Failure("No artwork store.");
        if (file.Path.IndexOfAny(['\n', '\r', '\0']) >= 0) return MediaJobResult.Unavailable("The file name cannot be read by the frame generator.");
        if (ResumeFramePlan.For(file, plan.PositionSeconds) is null) return MediaJobResult.Unavailable("The file has no picture to show.");
        if (plan.ToneMap && !await ToneMapAvailableAsync(file, cancellationToken).ConfigureAwait(false))
            return MediaJobResult.Unavailable("No CPU tone mapper (zscale) is validated on this host.");

        await context.StepAsync(0, 0, cancellationToken).ConfigureAwait(false);
        // A busy index builder, or a packet scan its file cut short, defers the job (KeyframeDecoder.IndexAsync).
        var index = await KeyframeDecoder.IndexAsync(_keyframes, file, cancellationToken).ConfigureAwait(false);
        if (index is not { } built || !built.IsWellFormed()) return MediaJobResult.Failure("No keyframe index could be built.");
        var keyframe = plan.KeyframeFor(built.Keyframes);

        byte[]? picture = null;
        // The frame of that keyframe or none (never the next keyframe a longer read reaches: "at or before" holds).
        var got = await KeyframeDecoder.DecodeAsync(context, [keyframe], built.Keyframes, KeyframeDecoder.MarginOf(file), plan.Chain(file), "rgba", plan.Width * plan.Height * 4,
                                                    (_, frame) => picture = (byte[])frame.Clone(), _options.Limits, _logger, cancellationToken).ConfigureAwait(false);
        // (An entry that decoded nothing is read once more by the decoder, for every container; a decode the file cut short defers.)
        if (KeyframeDecoder.Deferral(got, "the resume frame's decode") is { } deferral) throw deferral;
        if (KeyframeDecoder.Failure(got.End, "The resume frame's decode") is { } failure) return MediaJobResult.Failure(failure);
        if (picture == null) return MediaJobResult.Failure("The keyframe at the resume position could not be decoded.");
        await context.StepAsync(1, 0, cancellationToken).ConfigureAwait(false);
        byte[] jpeg;
        string key;
        try
        {
            jpeg = KeyframeDecoder.EncodeJpeg(picture, plan.Width, plan.Height, _options.JpegQuality);
            key  = (await _artwork.IngestFromBytesAsync(jpeg, cancellationToken).ConfigureAwait(false)).Key;
        }
        catch (ArtworkRejectedException ex)
        {
            return MediaJobResult.Failure("The frame was refused by the artwork store: " + ex.Message);
        }
        var decided = JsonSerializer.Serialize(new
        {
            width = plan.Width, height = plan.Height, toneMap = plan.ToneMap, positionSeconds = plan.PositionSeconds, containerStart = plan.ContainerStart,
            keyframe = Math.Round(keyframe, 6),
        });
        return MediaJobResult.Done(jpeg.Length, key, decided.Length <= 4096 ? decided : null);
    }

    private async Task<bool> ToneMapAvailableAsync(LibraryFile file, CancellationToken cancellationToken)
    {
        if (_options.ToneMapAvailableOverride is { } over) return await over(file, cancellationToken).ConfigureAwait(false);
        if (_encoders == null) return false;
        var mappers = await _encoders.ToneMappersAsync(cancellationToken).ConfigureAwait(false);
        var hlg = string.Equals(file.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase) || file.HdrFormat == HdrFormat.Hlg;
        return mappers.Mappers.Any(m => m.Mapper == ToneMapper.Zscale && m.SoftwareFrames && (!hlg || m.Hlg));
    }

    /******************************************************************
     *  Life cycle hooks
     ******************************************************************/

    /// <inheritdoc/>
    public async Task ReadyAsync(MediaAsset asset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.PlayerUserId is not { } userId || asset.CatalogItemId is not { } itemId) return;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // A newer frame of the same profile and title replaces the older ones (they are hidden already: their positions differ).
        var older = await db.MediaAssets.AsNoTracking()
                            .Where(a => a.PlayerUserId == userId && a.CatalogItemId == itemId && a.Kind == MediaAssetKind.ResumeFrame && a.Id != asset.Id
                                        && a.State != MediaAssetState.Queued && a.State != MediaAssetState.Running)
                            .Select(a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (older.Count > 0 && _peers?.Jobs is { } jobs) await jobs.DropAsync(older, cancellationToken).ConfigureAwait(false);
        await PublishAsync(db, userId, itemId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task DroppedAsync(MediaAsset asset, MediaAssetState wasState, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (wasState == MediaAssetState.Ready && asset.PlayerUserId is { } userId) _notifier?.Bump(userId);
        if (asset.ArtworkKey is { } key && _artwork != null) await DeletePictureAsync(key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Deletes a dropped frame's picture from the artwork store now — its token stops resolving at once and a
    ///     client that keeps moving its position cannot pile up pictures for the collector's grace — unless anything still names it
    ///     (another frame: two profiles at the same keyframe make the same picture; a preview poster; a catalog image) or it was
    ///     stored too recently.
    /// </summary>
    private async Task DeletePictureAsync(string key, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await DeletePictureAsync(db, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Deletes the picture unless something names it; a picture still too young to delete goes on the pending list (bounded)
    ///     that the next maintenance passes retry — left to the artwork collector's day-long grace, a client saving positions
    ///     seconds apart would leave one picture per save behind. Returns whether the key is settled (named, deleted or gone)
    ///     rather than still waiting.
    /// </summary>
    private async Task<bool> DeletePictureAsync(MediaServerDbContext db, string key, CancellationToken cancellationToken)
    {
        var named = await db.MediaAssets.AnyAsync(a => a.ArtworkKey == key, cancellationToken).ConfigureAwait(false)
                    || await db.CatalogItems.AnyAsync(i => i.PosterKey == key || i.BackdropKey == key || i.LogoKey == key || i.ThumbKey == key
                                                           || (i.BackdropsJson != null && i.BackdropsJson.Contains(key)), cancellationToken).ConfigureAwait(false)
                    || await db.People.AnyAsync(p => p.ProfileKey == key, cancellationToken).ConfigureAwait(false);
        // Named: in use (the asset that names it retries when it is dropped in turn).
        if (named || await _artwork!.DeleteOriginalAsync(key, _options.PictureDeleteGrace, cancellationToken).ConfigureAwait(false) || _artwork.GetInfo(key) == null)
        {
            _pendingPictures.TryRemove(key, out _);
            return true;
        }
        if (!_pendingPictures.ContainsKey(key) && _pendingPictures.Count < Math.Max(0, _options.MaxPendingPictureDeletes)) _pendingPictures.TryAdd(key, 0);
        return false;
    }

    /// <inheritdoc/>
    public async Task HousekeepAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (_artwork == null || _pendingPictures.IsEmpty) return;
        foreach (var (key, passes) in _pendingPictures.ToArray().OrderBy(p => p.Value).Take(500))
        {
            if (await DeletePictureAsync(db, key, cancellationToken).ConfigureAwait(false)) continue;
            // Still young (stored again since): tried again next pass, for a while; then the artwork collector has it.
            if (passes + 1 >= PendingPicturePasses) _pendingPictures.TryRemove(key, out _);
            else _pendingPictures[key] = passes + 1;
        }
    }

    /// <summary>
    ///     Publishes the profile's state of the title (<c>userState.changed</c> with the frame): the StateChange is built through the
    ///     profile's own policy as the routes build it; a profile that cannot be loaded (gone) only has its revision bumped.
    /// </summary>
    private async Task PublishAsync(MediaServerDbContext db, int userId, int itemId, CancellationToken cancellationToken)
    {
        if (_notifier == null) return;
        var user = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false);
        if (user == null)
        {
            _notifier.Bump(userId);
            return;
        }
        var libraries = user.AllLibraries
            ? []
            : await db.PlayerUserLibraries.AsNoTracking().Where(l => l.PlayerUserId == userId).Select(l => l.LibraryId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var principal = new PlayerPrincipal
        {
            AuthClass = PlayerAuthClass.Access, UserId = userId, DeviceId = 0, UserVersion = user.Version, Policy = PlayerViewerPolicy.For(user, libraries),
        };
        var change = await Api.State.UserStateService.BuildChangeAsync(db, principal, [itemId], null, cancellationToken).ConfigureAwait(false);
        if (change.Changed.Count > 0) _notifier.Publish(userId, change);
        else _notifier.Bump(userId);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<int>> StaleAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var cutoff = DateTime.UtcNow - Api.State.PlaybackRules.ContinueWindow;
        var states = db.UserItemStates.AsNoTracking();
        // A frame of a purged title (its item link was set to null) or of no profile is never shown again.
        var orphans = await db.MediaAssets.AsNoTracking()
                              .Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.State != MediaAssetState.Running && (a.CatalogItemId == null || a.PlayerUserId == null))
                              .OrderBy(a => a.Id).Select(a => a.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        // … and no profile keeps more than MaxPerProfile (the newest stay): a soft ceiling on per-profile pictures.
        var ceiling = Math.Max(1, _options.MaxPerProfile);
        var crowded = await db.MediaAssets.AsNoTracking().Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.PlayerUserId != null)
                              .GroupBy(a => a.PlayerUserId).Where(g => g.Count() > ceiling).Select(g => g.Key!.Value).Take(50)
                              .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var userId in crowded)
            orphans.AddRange(await db.MediaAssets.AsNoTracking()
                                     .Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.PlayerUserId == userId && a.State != MediaAssetState.Running)
                                     .OrderByDescending(a => a.Id).Skip(ceiling).Select(a => a.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false));
        // A ready frame of another position than the stored one stays while it is the profile's newest ready frame of
        // a title still in progress — Continue keeps the picture of the previous stop until the new one is ready (which drops it,
        // ReadyAsync) instead of falling back to the backdrop; a queued or failed one of another position goes.
        var assets = db.MediaAssets.AsNoTracking();
        var moved = await assets
                       .Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.State != MediaAssetState.Running && a.PlayerUserId != null && a.CatalogItemId != null
                                   && !states.Any(s => s.PlayerUserId == a.PlayerUserId && s.CatalogItemId == a.CatalogItemId && !s.Completed && s.PositionSeconds > 0
                                                       && s.LastPlayedAt != null && s.LastPlayedAt >= cutoff
                                                       && (s.HiddenFromContinueAt == null || s.HiddenFromContinueAt < s.LastPlayedAt)
                                                       && a.PositionSeconds != null && a.PositionSeconds >= s.PositionSeconds - PositionTolerance
                                                       && a.PositionSeconds <= s.PositionSeconds + PositionTolerance)
                                   && (a.State != MediaAssetState.Ready
                                       || assets.Any(b => b.Kind == MediaAssetKind.ResumeFrame && b.PlayerUserId == a.PlayerUserId && b.CatalogItemId == a.CatalogItemId
                                                          && b.State == MediaAssetState.Ready && b.Id > a.Id)
                                       || !states.Any(s => s.PlayerUserId == a.PlayerUserId && s.CatalogItemId == a.CatalogItemId && !s.Completed && s.PositionSeconds > 0
                                                           && s.LastPlayedAt != null && s.LastPlayedAt >= cutoff
                                                           && (s.HiddenFromContinueAt == null || s.HiddenFromContinueAt < s.LastPlayedAt))))
                       .OrderBy(a => a.Id).Select(a => a.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        return orphans.Concat(moved).Distinct().Take(500).ToList();
    }

    /// <inheritdoc/>
    public long Delete(MediaAsset asset) => 0;           // the picture lives in the artwork store; its garbage collector removes it once unreferenced

    /// <inheritdoc/>
    public int Sweep(IReadOnlyCollection<MediaAsset> assets) => 0;
}

/// <summary>
///     Asks for resume frames: when a playback session ends (the session manager's
///     <see cref="PlaybackSessionManager.Finished"/>, after the final save; any reason but the media server turning off or the
///     profile losing access) and when a late final position is saved for a session that already ended (once per ended session;
///     after <see cref="ResumeFrameOptions.LateFrameQuiet"/> without another late position, so the frame is of the
///     position stored last).
///     The profile's stored state decides: a title still in progress (not watched, not hidden from Continue) gets one
///     <see cref="MediaJobPriority.Interactive"/> job for the version the session played at the stored position. Off the request;
///     inert while the media server is off (and on a node).
///     <para>Bounded per profile: session ends and late positions share <see cref="ResumeFrameOptions.EndedPerWindow"/>
///     requests per profile per window, saved positions keep <see cref="ResumeFrameOptions.SavedPerWindow"/>; and at most one frame
///     job of a (profile, title) is queued — a newer position drops the queued older one first.</para>
/// </summary>
public sealed class ResumeFrameService : MediaServerBackgroundService
{
    private readonly MediaJobService _jobs;
    private readonly PlaybackSessionManager _sessions;
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly ResumeFrameOptions _options;
    private readonly ILogger<ResumeFrameService>? _logger;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="jobs"> The background media-job service. </param>
    /// <param name="sessions"> Playback sessions (their ends trigger frames). </param>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="options"> Tunables. </param>
    /// <param name="logger"> Logger. </param>
    public ResumeFrameService(MediaServerFeature feature, MediaJobService jobs, PlaybackSessionManager sessions, IDbContextFactory<MediaServerDbContext> contexts,
                              ResumeFrameOptions options, ILogger<ResumeFrameService>? logger = null)
        : base(feature)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        _jobs     = jobs;
        _sessions = sessions;
        _contexts = contexts;
        _options  = options;
        _logger   = logger;
    }

    /// <inheritdoc/>
    protected override string WorkerName => "resume frames";

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        _sessions.Finished += OnFinished;
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // the media server stopped
        }
        finally
        {
            _sessions.Finished -= OnFinished;
            lock (_late)
            {
                foreach (var pending in _late.Values) pending.Timer.Dispose();
                _late.Clear();
            }
        }
    }

    private void OnFinished(EndedPlaybackSession ended)
    {
        // Revoked: the profile lost access to the title (or signed out) — a picture it can no longer see is not made.
        // An access end is a revocation by another name (its player recreates the session at once).
        if (ended.Reason is PlaybackEndReason.Disabled or PlaybackEndReason.Shutdown or PlaybackEndReason.Revoked or PlaybackEndReason.Access) return;
        Trigger(ended.UserId, ended.ItemId, ended.FileId);
    }

    /// <summary>
    ///     Asks for the frame of a session that ended (off the caller's thread; never throws): at most
    ///     <see cref="ResumeFrameOptions.EndedPerWindow"/> per profile per window.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="itemId"> The movie or episode. </param>
    /// <param name="fileId"> The version the session played. </param>
    public void Trigger(int userId, int itemId, int fileId)
    {
        if (_options.Disabled || !_jobs.IsRunning || !TakeSlot(_ended, userId, _options.EndedPerWindow, _options.EndedWindow)) return;
        _ = Task.Run(async () =>
        {
            try { await RequestAsync(userId, itemId, fileId, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger?.LogDebug(ex, "Resume frames: a request failed");
            }
        });
    }

    /// <summary>
    ///     Asks for the frame of a resume position saved without a playback session (<c>PUT /items/{id}/state</c> — another
    ///     app, an import, the demo's seeded progress), off the caller's thread, never throwing: on the version that profile
    ///     resumes (the one it played last if it may still use it, else its default playable version). At most
    ///     <see cref="ResumeFrameOptions.SavedPerWindow"/> per profile per window, so a client that saves positions in a loop
    ///     cannot queue a frame for each; older frames of the title go once the newer one is ready (as after a session).
    /// </summary>
    /// <param name="principal"> The profile that saved it (its library access chooses the version). </param>
    /// <param name="itemId"> The movie or episode. </param>
    public void TriggerSaved(PlayerPrincipal principal, int itemId)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (_options.Disabled || !_jobs.IsRunning || !TakeSlot(_saved, principal.UserId, _options.SavedPerWindow, _options.SavedWindow)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                int? fileId;
                await using (var db = await _contexts.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    var last = await db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == principal.UserId && s.CatalogItemId == itemId)
                                       .Select(s => s.LastFileId).FirstOrDefaultAsync().ConfigureAwait(false);
                    var fallback = await db.CatalogItems.AsNoTracking().Where(i => i.Id == itemId).Select(i => i.DefaultFileId).FirstOrDefaultAsync().ConfigureAwait(false);
                    fileId = (await Api.Browse.VersionViews.PlayableFileAsync(db, principal, itemId, last ?? fallback, CancellationToken.None).ConfigureAwait(false))?.Id;
                }
                if (fileId is { } id) await RequestAsync(principal.UserId, itemId, id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger?.LogDebug(ex, "Resume frames: a request for a saved position failed");
            }
        });
    }

    /******************************************************************
     *  Late final positions
     ******************************************************************/

    /// <summary> A late frame request waiting for its quiet time: the version to use and when the first late position came. </summary>
    private sealed class LatePending
    {
        public Timer Timer = null!;
        public DateTime First;
        public int FileId;
    }

    private readonly Dictionary<(int UserId, int ItemId), LatePending> _late = new();

    /// <summary>
    ///     A final position was saved for <paramref name="ended"/>, a session that had already ended: its frame is asked for once no
    ///     other late position of that profile and title came for <see cref="ResumeFrameOptions.LateFrameQuiet"/> (never later than
    ///     <see cref="ResumeFrameOptions.LateFrameMaxWait"/> after the first), and the request reads the position stored then — a
    ///     client that sends several late positions gets the frame of the last one. Once per ended session (a client looping late
    ///     saves never queues a frame per call), and within <see cref="ResumeFrameOptions.EndedPerWindow"/>. Never throws.
    /// </summary>
    /// <param name="ended"> The ended session the position was saved for. </param>
    public void TriggerLate(EndedPlaybackSession ended)
    {
        ArgumentNullException.ThrowIfNull(ended);
        if (_options.Disabled || !_jobs.IsRunning) return;
        var key = (ended.UserId, ended.ItemId);
        var now = DateTime.UtcNow;
        lock (_late)
        {
            if (_late.TryGetValue(key, out var waiting))
            {
                // Another late position of the same title: wait for quiet again (bounded by the first one's maximum).
                waiting.FileId = ended.FileId;
                waiting.Timer.Change(LateDue(waiting.First, now), Timeout.InfiniteTimeSpan);
                return;
            }
            if (_late.Count >= 1024 || !ended.TakeLateFrame()) return;
            var pending = new LatePending { First = now, FileId = ended.FileId };
            pending.Timer = new Timer(_ => FireLate(key, pending), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _late[key] = pending;
            pending.Timer.Change(LateDue(now, now), Timeout.InfiniteTimeSpan);
        }
    }

    private TimeSpan LateDue(DateTime first, DateTime now)
    {
        var due = Math.Min(_options.LateFrameQuiet.Ticks, (first + _options.LateFrameMaxWait - now).Ticks);
        return TimeSpan.FromTicks(Math.Max(0, due));
    }

    private void FireLate((int UserId, int ItemId) key, LatePending pending)
    {
        lock (_late)
        {
            if (!_late.TryGetValue(key, out var current) || !ReferenceEquals(current, pending)) return;
            _late.Remove(key);
        }
        pending.Timer.Dispose();
        Trigger(key.UserId, key.ItemId, pending.FileId);
    }

    private readonly Dictionary<int, (DateTime Start, int Count)> _saved = new();
    private readonly Dictionary<int, (DateTime Start, int Count)> _ended = new();
    private readonly SemaphoreSlim _requests = new(1, 1);

    /// <summary> One of the profile's frame requests of <paramref name="windows"/>' kind in the current window (fixed windows per profile). </summary>
    private static bool TakeSlot(Dictionary<int, (DateTime Start, int Count)> windows, int userId, int perWindow, TimeSpan length)
    {
        if (perWindow <= 0) return false;
        var now = DateTime.UtcNow;
        lock (windows)
        {
            if (windows.Count > 4096) windows.Clear();                         // bounded: profiles are few; a flood of ids starts over
            if (!windows.TryGetValue(userId, out var window) || now - window.Start >= length) window = (now, 0);
            if (window.Count >= perWindow) return false;
            windows[userId] = (window.Start, window.Count + 1);
            return true;
        }
    }

    /// <summary>
    ///     The request for the profile's stored state of <paramref name="itemId"/> on <paramref name="fileId"/>: dropped when the title
    ///     is not in progress (or hidden from Continue), the file is gone or has no picture.
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="itemId"> The movie or episode. </param>
    /// <param name="fileId"> The version. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<MediaJobRequestOutcome> RequestAsync(int userId, int itemId, int fileId, CancellationToken cancellationToken)
    {
        if (_options.Disabled || !_jobs.IsRunning) return MediaJobRequestOutcome.Dropped;
        // One request at a time (they are rare and off any request path): the "one queued frame per profile and title" rule below
        // is read-then-write.
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RequestOneAsync(userId, itemId, fileId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requests.Release();
        }
    }

    private async Task<MediaJobRequestOutcome> RequestOneAsync(int userId, int itemId, int fileId, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var state = await db.UserItemStates.AsNoTracking().FirstOrDefaultAsync(s => s.PlayerUserId == userId && s.CatalogItemId == itemId, cancellationToken)
                            .ConfigureAwait(false);
        if (state is not { Completed: false, PositionSeconds: > 0 } || (state.HiddenFromContinueAt != null && !(state.LastPlayedAt > state.HiddenFromContinueAt)))
            return MediaJobRequestOutcome.Dropped;
        var file = await db.LibraryFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.MissingSince == null, cancellationToken).ConfigureAwait(false);
        if (file == null || !File.Exists(file.Path) || ResumeFramePlan.For(file, state.PositionSeconds) is not { } plan) return MediaJobRequestOutcome.Dropped;
        var contentKey = plan.ContentKey(userId, itemId, file);
        // One queued frame per (profile, title) — a newer position replaces the queued older one (a running one
        // finishes; the ready hook then drops whichever is older).
        var queued = await db.MediaAssets.AsNoTracking()
                             .Where(a => a.Kind == MediaAssetKind.ResumeFrame && a.PlayerUserId == userId && a.CatalogItemId == itemId
                                         && a.State == MediaAssetState.Queued && a.ContentKey != contentKey)
                             .Select(a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (queued.Count > 0) await _jobs.DropQueuedAsync(queued, cancellationToken).ConfigureAwait(false);
        return await _jobs.RequestAsync(new MediaJobRequest
        {
            Kind = MediaAssetKind.ResumeFrame, ContentKey = contentKey, LibraryFileId = file.Id, FileSize = file.Size, FileMtime = file.Mtime,
            GeneratorVersion = ResumeFramePlan.GeneratorVersion, ParamsJson = plan.ToJson(), Units = 2, Priority = MediaJobPriority.Interactive,
            CatalogItemId = itemId, PlayerUserId = userId, PositionSeconds = state.PositionSeconds,
        }, cancellationToken).ConfigureAwait(false);
    }
}
