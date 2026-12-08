using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Markers;
using Snacks.MediaServer.Playback.Timeline;

namespace Snacks.MediaServer.Api.Playback;

/// <summary>
///     The business of the playback session routes — everything that reads the catalog does it here,
///     through <see cref="PlayerPolicy"/>, once per create/PATCH/progress/DELETE; the hot routes (playlists, init,
///     segments, file, WebVTT) read only the in-memory session.
///     <list type="bullet">
///         <item><b>Create</b>: stream slot (<c>429 stream_limit</c>), the item and version through the profile's policy
///               (its default version), the resume position, audio and subtitle defaults from <c>/me/preferences</c>,
///               the decider, the keyframe index and plan, admission (<c>503 capacity</c>), the engine stream set and the
///               source lease, chapters, markers and <c>next</c>.</item>
///         <item><b>PATCH</b>: re-decides with the changed options; the same renditions → the session seeks in place;
///               different ones → a new stream set swaps in (the old one answers a few seconds longer).</item>
///         <item><b>HDR and burn-in</b>: an HDR source's decision sees the tone mappers validated on this host; an image
///               (PGS) subtitle — selected or a default — is burned into every rung (VobSub/DVB: <c>422
///               subtitle_burnin_unavailable</c>), and turning it on or off swaps the renditions, primed at the rung the client
///               was playing.</item>
///         <item><b>Progress</b>: lease renewal, the engine's playhead, and <see cref="UserStateService.SaveProgressAsync"/>
///               with the version actually played.</item>
///     </list>
/// </summary>
public sealed partial class PlaybackSessionService
{

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly PlaybackSessionManager                  _manager;
    private readonly PlaybackCapabilityProbe                 _probe;
    private readonly KeyframeIndexService                    _keyframes;
    private readonly VttService                              _vtt;
    private readonly PlayerAccountService                    _accounts;
    private readonly UserStateService                        _states;
    private readonly ILogger<PlaybackSessionService>         _logger;
    private readonly LibraryScanService?                     _scans;
    private readonly PlaybackEncoderRegistry?                _encoders;
    private readonly PlaybackAdmissionController?            _admission;
    private readonly IRenditionProducers?                    _producers;
    private readonly Snacks.MediaServer.Playback.Extras.TrickplayService? _trickplay;

    /// <summary> Creates the service. </summary>
    /// <param name="contextFactory"> mediaserver.db. </param>
    /// <param name="manager"> Session store and lifecycle. </param>
    /// <param name="probe"> ffmpeg capabilities. </param>
    /// <param name="keyframes"> Keyframe indexes. </param>
    /// <param name="vtt"> WebVTT conversion. </param>
    /// <param name="accounts"> Preferences. </param>
    /// <param name="states"> Progress saves. </param>
    /// <param name="logger"> Logger. </param>
    /// <param name="scans"> Library scans (a file found changed on disk is re-read); optional. </param>
    /// <param name="encoders"> Encoder self-tests (usable encoders, per-segment inits) and speeds (admission); optional. </param>
    /// <param name="admission"> Admission budgets (encode throughput, upload, cache); optional. </param>
    /// <param name="producers">
    ///     Whether cluster nodes may write a rung (it is then opened as an open, per-segment-init rendition); optional (this
    ///     host's encoder only).
    /// </param>
    /// <param name="trickplay"> Trickplay sets (the session's <c>trickplayUrl</c> and its generation); optional (none). </param>
    /// <param name="resumeFrames"> Resume frames (a late final position asks for a new one); optional (none). </param>
    public PlaybackSessionService(IDbContextFactory<MediaServerDbContext> contextFactory, PlaybackSessionManager manager, PlaybackCapabilityProbe probe,
                                  KeyframeIndexService keyframes, VttService vtt, PlayerAccountService accounts, UserStateService states,
                                  ILogger<PlaybackSessionService> logger, LibraryScanService? scans = null, PlaybackEncoderRegistry? encoders = null,
                                  PlaybackAdmissionController? admission = null, IRenditionProducers? producers = null,
                                  Snacks.MediaServer.Playback.Extras.TrickplayService? trickplay = null,
                                  Snacks.MediaServer.Playback.Extras.ResumeFrameService? resumeFrames = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(keyframes);
        ArgumentNullException.ThrowIfNull(vtt);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(logger);
        _contextFactory = contextFactory;
        _manager        = manager;
        _probe          = probe;
        _keyframes      = keyframes;
        _vtt            = vtt;
        _accounts       = accounts;
        _states         = states;
        _logger         = logger;
        _scans          = scans;
        _encoders       = encoders;
        _admission      = admission;
        _producers      = producers;
        _trickplay      = trickplay;
        _resumeFrames   = resumeFrames;
    }

    private readonly Snacks.MediaServer.Playback.Extras.ResumeFrameService? _resumeFrames;

    /// <summary> Trickplay sets (null when not composed). </summary>
    public Snacks.MediaServer.Playback.Extras.TrickplayService? Trickplay => _trickplay;

    /// <summary> The session store. </summary>
    public PlaybackSessionManager Manager => _manager;

    private PlaybackEngine Engine => _manager.Engine;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SubtitleIdShape();

    /******************************************************************
     *  Create
     ******************************************************************/

    /// <summary> <c>POST /playback/sessions</c>. </summary>
    /// <param name="principal"> The request's profile. </param>
    /// <param name="request"> The body. </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    public async Task<IActionResult> CreateAsync(PlayerPrincipal principal, CreateSessionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);
        var received = System.Diagnostics.Stopwatch.GetTimestamp();      // the start timeline's zero
        var problems = new List<string>();
        if (request.ItemId <= 0) problems.Add("itemId must be a positive id");
        if (request.VersionId is <= 0) problems.Add("versionId must be a positive id");
        if (request.StartPositionSeconds is { } start && (!double.IsFinite(start) || start < 0)) problems.Add("startPositionSeconds must be ≥ 0");
        var quality = request.Quality ?? "auto";
        if (!PlaybackOptions.Qualities.Contains(quality)) problems.Add("quality must be one of " + string.Join(", ", PlaybackOptions.Qualities));
        if (request.MaxBitrate is <= 0) problems.Add("maxBitrate must be positive");
        if (request.SubtitleId is { } wanted && wanted != "off" && !SubtitleIdShape().IsMatch(wanted)) problems.Add("subtitleId is malformed");
        if (request.Profile == null) problems.Add("profile is required");
        DeviceProfile? profile = null;
        if (request.Profile != null)
        {
            profile = DeviceProfile.Normalize(request.Profile, out var errors);
            problems.AddRange(errors);
        }
        if (problems.Count > 0 || profile == null) return MediaApiError.BadRequest(string.Join("; ", problems) + ".");
        if (!_manager.Rates.TryTake(principal.UserId, PlaybackRateKind.Create, out var wait)) return TooManyRequests(wait);
        _manager.Engine.Activity?.Created();                     // a playback starts — background work yields

        // Any credential change of this profile or device from now on ends the new session at registration.
        var credentials = _manager.CredentialStamp;
        var reservation = _manager.TryReserve(principal.UserId);
        if (reservation == null) return await StreamLimitAsync(principal, cancellationToken);
        try
        {
            return await CreateReservedAsync(principal, request, profile, quality, reservation, credentials, received, cancellationToken);
        }
        finally
        {
            _manager.Release(reservation);
        }
    }

    private async Task<IActionResult> CreateReservedAsync(PlayerPrincipal principal, CreateSessionRequest request, DeviceProfile profile, string quality,
                                                          PlaybackSessionManager.Reservation reservation, long credentials, long received, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var itemId = request.ItemId;
        var item = await PlayerPolicy.Items(db, principal).Where(i => i.Id == itemId)
            .Select(i => new { i.Id, i.Type, i.Title, i.DurationSeconds, i.DefaultFileId, i.GrandparentId, i.ParentIndex })
            .FirstOrDefaultAsync(cancellationToken);
        if (item == null) return await PlayerNotFound.ItemAsync(db, principal, itemId, cancellationToken);
        if (item.Type is not (CatalogItemType.Movie or CatalogItemType.Episode))
            return MediaApiError.BadRequest("Only movies and episodes play through playback sessions; tracks stream from /items/{id}/stream.");

        var userId = principal.UserId;
        var state = await db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId && s.CatalogItemId == itemId)
                            .Select(s => new { s.PositionSeconds, s.Completed, s.LastFileId }).FirstOrDefaultAsync(cancellationToken);
        var versions = await PlayerPolicy.VersionsOf(db, principal, itemId).AsNoTracking().ToListAsync(cancellationToken);
        var env = Usable(await _probe.GetAsync(cancellationToken: cancellationToken));

        LibraryFile? file;
        if (request.VersionId is { } versionId)
        {
            file = versions.FirstOrDefault(f => f.Id == versionId);
            if (file == null) return MediaApiError.NotFound("No such version of this title.");
        }
        else
        {
            file = ChooseVersion(versions, item.DefaultFileId, state?.LastFileId, profile, quality, request.MaxBitrate, env.Capabilities);
        }
        if (file == null || file.MissingSince != null || !File.Exists(file.Path)) return Unavailable();
        if (await ChangedOnDiskAsync(file, cancellationToken) is { } changedOnDisk) return changedOnDisk;

        var source = PlaybackSource.From(file);
        var preferences = await _accounts.GetPreferencesAsync(userId, cancellationToken) ?? new PlayerPreferences();

        // Audio: the request's stream, else the preferred language, else the file's default.
        var audioIndex = request.AudioIndex;
        if (audioIndex is { } chosenAudio && source.Audio.All(a => a.Index != chosenAudio))
            return MediaApiError.BadRequest("audioIndex is not an audio stream of this version.");
        audioIndex ??= PreferredAudio(source, preferences.AudioLanguage);

        // Subtitles: the request's track, "off", or the preference default. An image track (PGS) is burned in: the
        // session transcodes every rung with it; defaults may choose one too (forced PGS), but only one that can be burned in,
        // and no forced track at all when the profile keeps them out of automatic picks (autoForcedSubtitles).
        var tracks = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson);
        string? subtitleId;
        switch (request.SubtitleId)
        {
            case null:
                var audioLanguage = PlaybackDecider.SelectAudio(source, audioIndex)?.Language;
                subtitleId = SubtitleDefaults.Choose(tracks, audioLanguage, preferences.SubtitleLanguage, preferences.AudioLanguage, preferences.SubtitleMode,
                                                     burnable: t => env.Capabilities.Overlay && PlaybackDecider.BurnInFor(t) != null, type: preferences.SubtitleType,
                                                     allowForced: preferences.AutoForcedSubtitles);
                break;
            case "off":
                subtitleId = null;
                break;
            default:
                var track = tracks.FirstOrDefault(t => t.Id == request.SubtitleId);
                if (track == null) return MediaApiError.BadRequest("subtitleId is not a subtitle track of this version.");
                if (track.ImageBased && PlaybackDecider.BurnInFor(track) == null) return Unplayable(UnplayableReasons.SubtitleBurnInUnavailable);
                subtitleId = track.Id;
                break;
        }

        var burnIn = BurnIn(file, tracks, subtitleId);
        if (burnIn != null && !await BurnableAsync(file, burnIn, cancellationToken))
        {
            // A track that cannot be burned in is refused when it was asked for, and dropped when a default chose it (the
            // title plays without it rather than not at all).
            if (request.SubtitleId != null) return Unplayable(UnplayableReasons.SubtitleBurnInUnavailable);
            _logger.LogInformation("Default subtitle {Id} of version {FileId} cannot be burned in; playing without it", subtitleId, file.Id);
            subtitleId = null;
            burnIn = null;
        }
        var options = new PlaybackOptions { AudioStreamIndex = audioIndex, Quality = quality, MaxBitrate = request.MaxBitrate, BurnIn = burnIn };
        var built = await PrepareAsync(file, source, profile, options, env, cancellationToken, videoBytesWait: _manager.Options.VideoBytesScanWait);
        if (built.BurnInUnplaceable && request.SubtitleId == null)
        {
            // A default image track no producer online can burn in is dropped, as one that cannot be burned in at all (the
            // title plays without it rather than not at all); an explicit one is refused (422).
            _logger.LogInformation("Default subtitle {Id} of version {FileId} cannot be burned in by any encoder online; playing without it", subtitleId, file.Id);
            subtitleId = null;
            options = options with { BurnIn = null };
            built = await PrepareAsync(file, source, profile, options, env, cancellationToken, videoBytesWait: _manager.Options.VideoBytesScanWait);
        }
        if (built.Failure != null) return built.Failure;
        source = built.Clamped ?? source;
        DecisionFault?.Invoke();                                 // a test stands for a slow decision here
        var decided = System.Diagnostics.Stopwatch.GetTimestamp();

        // Resume: the profile's position unless completed, or a different edition / a duration that differs by more than
        // 3 % from the version last played. Stored positions count from the container start, so they mean the same on
        // every version and method; this playback's time adds its offset back.
        var shift = built.Plan?.Origin ?? 0;
        var (storeOffset, timelineEnd) = Offsets(source, shift);
        double startSeconds;
        if (request.StartPositionSeconds is { } requested) startSeconds = requested;
        else if (state == null || state.Completed || state.PositionSeconds <= 0) startSeconds = 0;
        else
        {
            startSeconds = state.PositionSeconds + storeOffset;
            if (state.LastFileId is { } lastId && lastId != file.Id)
            {
                var last = versions.FirstOrDefault(f => f.Id == lastId);
                if (last == null || !string.Equals(last.Edition ?? "", file.Edition ?? "", StringComparison.OrdinalIgnoreCase) || DurationDiffers(last, file))
                    startSeconds = 0;
            }
        }
        if (startSeconds >= timelineEnd - 1 || startSeconds < 0) startSeconds = 0;

        var sessionId = PlaybackSession.NewId();
        var chapters  = Shifted(VersionViews.Chapters(file), shift);
        var detected  = await MarkerAnalyzer.ForFileAsync(db, file, cancellationToken);
        var markers   = Markers(chapters, detected, shift);
        var playback  = Open(sessionId, file, source, profile, options, built, tracks, subtitleId, startSeconds, markers.CreditsStartSeconds, env, detected: detected);

        try
        {
            var deviceName = await db.PlayerDevices.Where(d => d.Id == principal.DeviceId).Select(d => d.Name).FirstOrDefaultAsync(cancellationToken);
            var next = item.Type == CatalogItemType.Episode ? await NextEpisodeAsync(db, principal, item.Id, item.GrandparentId, item.ParentIndex, file.Id, cancellationToken) : null;
            var now = _manager.Now;
            var session = new PlaybackSession(sessionId, principal, string.IsNullOrWhiteSpace(deviceName) ? "Unknown device" : deviceName,
                                              new PlaybackItem(item.Id, item.Type, item.Title, item.DurationSeconds), playback, now, now + _manager.Options.Lease)
            {
                StartTimeline = new PlaybackStartTimeline(_logger, sessionId, playback.Method, received, decided),
            };
            playback.View = BuildView(session, playback, startSeconds, next);
            switch (_manager.Register(session, reservation, credentials))
            {
                case PlaybackRegistration.Disabled:
                    await _manager.DiscardAsync(playback);
                    return MediaApiError.ServerDisabled();
                case PlaybackRegistration.Revoked:
                    await _manager.DiscardAsync(playback);
                    return MediaApiError.Result(StatusCodes.Status401Unauthorized, MediaApiErrorCodes.Unauthorized,
                                                "This profile's sign-in changed while playback was starting. Sign in again.");
            }
            Prewarm(playback);
            _logger.LogInformation("Playback session {SessionId}: item {ItemId} version {FileId} by {Method} ({Reason})",
                                   sessionId, item.Id, file.Id, playback.Method, playback.Decision.Reason ?? "direct play");
            session.StartTimeline.Created();
            return PlayerJson.Ok(playback.View);
        }
        catch
        {
            await _manager.DiscardAsync(playback);
            throw;
        }
    }

    /// <summary>
    ///     Decides how <paramref name="file"/> plays and prepares its plan: the decider (Direct Play / Direct Stream /
    ///     Transcode); for HLS the keyframe index and plan — without an index yet (MPEG-TS, no Cues …) the video cannot be
    ///     copied, so the decision is re-made transcode-only on a fixed plan — and transcode admission.
    /// </summary>
    /// <remarks>
    ///     A Direct Stream decision over an index without video-only byte offsets — Matroska Cues
    ///     (cluster positions, which count every interleaved track) or a container index without positions (1.5 × the file's
    ///     bitrate) — waits up to <paramref name="videoBytesWait"/> for the file's one-time video packet scan
    ///     (<see cref="KeyframeIndexService.VideoBytesAsync"/>) and plans from that index (plan, copy peak and ladder from the
    ///     same keyframes and video-only offsets). Without it in time, the container estimate (an upper bound) is used.
    /// </remarks>
    /// <remarks>
    ///     When admission finds an HEVC rung that no device could make now (no live HEVC producer — not a budget trim), the
    ///     decision is made once more without HEVC (<paramref name="withoutHevc"/>), so the 1080 class comes as H.264 instead of
    ///     an HEVC client losing it. A new HLS session whose copy and audio runs would not fit is refused with
    ///     <c>503 capacity</c> <c>reason: "busy"</c>; a transcode with no encoder online with <c>reason: "no_encoder"</c>.
    /// </remarks>
    private async Task<Prepared> PrepareAsync(LibraryFile file, PlaybackSource source, DeviceProfile profile, PlaybackOptions options,
                                              PlaybackEnvironment env, CancellationToken cancellationToken, IDisposable? replacing = null, bool capped = false,
                                              TimeSpan videoBytesWait = default, bool withoutHevc = false, KeyframeIndex? planned = null)
    {
        env = await WithToneMappersAsync(source, env, cancellationToken);
        options = options with { CopyPeak = null };            // resolved below from this call's plan
        var decision = PlaybackDecider.Decide(source, profile, options, env.Capabilities);
        if (!decision.Playable) return new Prepared(Unplayable(decision.UnplayableReason!));
        if (decision.Method == PlaybackMethod.DirectPlay) return await AdmitAsync(new Prepared(decision, options, null, null));

        // A copy that a maxBitrate cap refused only because the file's rate (every audio track) is above it is measured like
        // any copy — and decided again against what it would send.
        var cappedCopy = decision.Method == PlaybackMethod.Transcode && options.AllowCopy && options.MaxBitrate != null
                         && decision.Reason == PlaybackDecider.CappedReason;
        KeyframeIndex? index = planned;
        var keyframeSource = new KeyframeSource(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path, file.Container, file.VideoCodec,
                                                UnratedCopiedAudio(source));
        // A PATCH of the version a playback plays keeps the index that playback was planned from (planned), as it
        // keeps its source: the one-time video packet scan that finished meanwhile (VideoBytesScanWait is 1 s) serves the title's
        // next sessions, and a PATCH that changes nothing else keeps its renditions instead of swapping them for the new offsets.
        if (index == null)
        {
            try
            {
                index = await _keyframes.GetAsync(keyframeSource, cancellationToken);
            }
            catch (KeyframeIndexBusyException)
            {
                return new Prepared(Capacity("The server is still reading other titles. Try again in a moment.", 5, CapacityReasons.Busy));
            }
            if (index != null && index.ByteSpan != KeyframeByteSpan.Video && (decision.Method == PlaybackMethod.DirectStream || cappedCopy))
                index = await _keyframes.VideoBytesAsync(keyframeSource, videoBytesWait, cancellationToken) ?? index;
        }
        // A timeline that runs an hour and more past what the keyframe index holds ends where the index does (the session's
        // duration and resume use it too: Prepared.Clamped).
        PlaybackSource? clamped = null;
        if (index != null && source.ClampedTo(index) is var shorter && !ReferenceEquals(shorter, source))
        {
            _logger.LogInformation("File {FileId}: its {Duration:0} s duration runs far past its keyframe index; playing to {End:0} s",
                                   file.Id, source.TimelineEnd, shorter.TimelineEnd);
            clamped  = shorter;
            source   = shorter;
            decision = PlaybackDecider.Decide(source, profile, options, env.Capabilities);
            if (!decision.Playable) return new Prepared(Unplayable(decision.UnplayableReason!));
            if (decision.Method == PlaybackMethod.DirectPlay) return await AdmitAsync(new Prepared(decision, options, null, null));   // a fallback (PlaybackDecider.Fallback)
            cappedCopy = cappedCopy && decision.Method == PlaybackMethod.Transcode && decision.Reason == PlaybackDecider.CappedReason;
        }
        // A timeline longer than any plan — a duration neither the probe nor the index could check — is refused, never
        // planned (a million segments, 31 MB playlists).
        if (SegmentPlanner.TooLong(source.TimelineEnd, source.TimelineOrigin))
        {
            // Never refused while the file itself is left to try: Direct Play has no plan to outgrow.
            if (options.AllowDirectPlay && options.BurnIn == null && profile.DirectPlayContainers.Count > 0)
            {
                _logger.LogInformation("File {FileId}: its {Duration:0} s timeline is longer than any playback plan; sent as it is", file.Id, source.TimelineEnd);
                var asItIs = new PlaybackDecision
                {
                    Method = PlaybackMethod.DirectPlay, Reason = PlaybackDecider.FallbackReason + "its duration is longer than any stream plan",
                    SelectedAudioIndex = decision.SelectedAudioIndex,
                };
                return await AdmitAsync(new Prepared(asItIs, options, null, null));
            }
            _logger.LogInformation("File {FileId}: its {Duration:0} s timeline is longer than any playback plan; refused", file.Id, source.TimelineEnd);
            return new Prepared(Unplayable(UnplayableReasons.DurationUnsupported));
        }
        // A copied AAC track without a stream bitrate (Matroska) declares the rate the scan measured.
        if (WithMeasuredAudio(source, index) is { } measuredAudio)
        {
            source   = measuredAudio;
            decision = PlaybackDecider.Decide(source, profile, options, env.Capabilities);
            if (!decision.Playable) return new Prepared(Unplayable(decision.UnplayableReason!));
            if (decision.Method == PlaybackMethod.DirectPlay) return await AdmitAsync(new Prepared(decision, options, null, null));   // a fallback (PlaybackDecider.Fallback)
            cappedCopy = cappedCopy && decision.Method == PlaybackMethod.Transcode && decision.Reason == PlaybackDecider.CappedReason;
        }
        if (index != null && cappedCopy)
        {
            var copyPlan = SegmentPlanner.Plan(index, source.TimelineEnd, SegmentPlanMode.Copy, source.FrameRate, source.StartTimeSeconds,
                                               origin: source.TimelineOrigin, seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
            if (copyPlan.Mode == SegmentPlanMode.Copy && !TooLongToCopy(copyPlan, index))
            {
                var copy = CopyBandwidth(copyPlan, index, source.Bitrate, source.FrameRate);
                var measured = PlaybackDecider.Decide(source, profile, options with { CopyPeak = new CopyPeakBound(copy.Peak, PeakWindow(copyPlan), copy.Average) },
                                                      env.Capabilities);
                // The plan, peak and ladder are resolved below as for any Direct Stream decision.
                if (measured.Playable && measured.Method == PlaybackMethod.DirectStream) decision = measured;
            }
        }
        if (index == null && decision.Method == PlaybackMethod.DirectStream)
        {
            // A scan that stopped before the end of the file or failed lately is not "not ready yet".
            options  = options with { CopyRefusal = _keyframes.ScanFailedLately(keyframeSource.Version) ? CopyRefusal.IndexUnreadable : CopyRefusal.IndexPending };
            decision = PlaybackDecider.Decide(source, profile, options, env.Capabilities);
            if (!decision.Playable) return new Prepared(Unplayable(decision.UnplayableReason!));
            if (decision.Method == PlaybackMethod.DirectPlay) return await AdmitAsync(new Prepared(decision, options, null, null));   // a fallback (PlaybackDecider.Fallback)
        }
        var origin = source.TimelineOrigin;
        // MPEG-TS and other containers ffmpeg seeks by timestamp search: every later transcode chunk seeks early and trims
        // (a keyframe + 0.135 s seek lands past the keyframe there).
        var search = PlaybackTimeline.SeeksBySearch(source.Container);
        var plan = SegmentPlanner.Plan(index, source.TimelineEnd, decision.PlanMode!.Value, source.FrameRate, source.StartTimeSeconds, origin: origin, seekBySearch: search);
        if (index != null && plan.Mode != SegmentPlanMode.Fixed && CopyLimit(plan, index) is { Refusal: not CopyRefusal.None } limit)
        {
            // Keyframes minutes apart (screen recordings, broken encodes): copy segments that long overflow the player's
            // buffer and the splitter's memory, and chunks could only start at them. Transcode on fixed ~4 s segments,
            // each chunk seeking accurately to its boundary, as without an index. The transcode reason names the limit
            // (keyframes too far apart, the file running on past its last keyframe, too many bytes).
            if (decision.Method == PlaybackMethod.DirectStream)
            {
                options  = options with { CopyRefusal = limit.Refusal, CopyRefusalAmount = limit.Amount };
                decision = PlaybackDecider.Decide(source, profile, options, env.Capabilities);
                if (!decision.Playable) return new Prepared(Unplayable(decision.UnplayableReason!));
                if (decision.Method == PlaybackMethod.DirectPlay) return await AdmitAsync(new Prepared(decision, options, null, null));   // a fallback (PlaybackDecider.Fallback)
            }
            plan = SegmentPlanner.Plan(index, source.TimelineEnd, SegmentPlanMode.Fixed, source.FrameRate, source.StartTimeSeconds, origin: origin, seekBySearch: search);
        }
        if (decision.Method == PlaybackMethod.DirectStream && plan.Mode == SegmentPlanMode.Copy)
        {
            // The ladder's rungs are planned under the copy's peak — the number the master declares for the Original (the
            // same plan, index and window) — so every rung is listed below an honest Original.
            var copy = CopyBandwidth(plan, index, source.Bitrate, source.FrameRate);
            options  = options with { CopyPeak = new CopyPeakBound(copy.Peak, PeakWindow(plan), copy.Average) };
            decision = PlaybackDecider.Decide(source, profile, options, env.Capabilities);
            if (!decision.Playable) return new Prepared(Unplayable(decision.UnplayableReason!));
            if (decision.Method == PlaybackMethod.DirectPlay) return await AdmitAsync(new Prepared(decision, options, null, null));   // a fallback (PlaybackDecider.Fallback)
        }
        var engineAdmission = Engine.GetAdmission();
        // The session's copy and audio runs (never on a node) must fit beside the open sessions' — else it would be admitted
        // and then wait for another session to end. A PATCH keeps its session's place (its old set is retired).
        if (replacing == null && !engineAdmission.CanStartRuns(ContinuousRuns(decision)))
        {
            _logger.LogInformation("Playback of file {FileId} refused: {Demand} of {Slots} live copy runs are needed by open sessions",
                                   file.Id, engineAdmission.ResidentDemand, engineAdmission.ResidentSlots);
            return new Prepared(Capacity("This server is already streaming to as many players as it can. Try again in a moment.", 10, CapacityReasons.Busy));
        }
        if (decision.Method == PlaybackMethod.Transcode && !engineAdmission.CanMeet(Engine.Options.AdmissionWaitHorizon))
            return new Prepared(engineAdmission.TranscodeSlots <= 0
                ? Capacity("No playback encoder is online right now. Try again in a moment.", 5, CapacityReasons.NoEncoder)
                : Capacity("Every playback encoder is busy right now. Try again in a moment.", 5, CapacityReasons.Busy));
        var result = await AdmitAsync(new Prepared(decision, options, plan, index));
        return clamped != null && result.Failure == null && result.Clamped == null ? result with { Clamped = clamped } : result;

        // Admission budgets: the session's share of encode throughput, upload and cache. Short of a budget the
        // ladder shrinks from the top (recorded as transcode.limitedBy); a version over the upload budget is decided once
        // more under a bitrate cap that fits; with nothing left it is refused (503 capacity). Running sessions keep theirs.
        async Task<Prepared> AdmitAsync(Prepared prepared)
        {
            if (_admission == null) return prepared;
            var admitted = _admission.Admit(prepared.Decision!, source, replacing);
            if (admitted.BurnInUnplaceable)
            {
                // No producer burns this track's format now (nodes of an earlier build, local encoding off): not a full
                // budget. The caller drops a default track and decides again; an explicit one is refused.
                admitted.Reservation?.Dispose();
                _logger.LogInformation("Playback of file {FileId}: no playback encoder online burns in its {Format} subtitle", file.Id, options.BurnIn?.Format);
                return new Prepared(Unplayable(UnplayableReasons.SubtitleBurnInUnavailable)) { BurnInUnplaceable = true };
            }
            if (admitted.HevcUnplaceable && !withoutHevc && env.Capabilities.HevcEncoder != null)
            {
                // No producer of HEVC is live — decide once more with H.264 only (its reservation, if any, goes back first).
                admitted.Reservation?.Dispose();
                // HDR rungs are HEVC too, so they go with it (the HDR session then lists its Original only).
                return await PrepareAsync(file, source, profile, options, env with { Capabilities = env.Capabilities with { HevcEncoder = null, HdrEncoder = null } },
                                          cancellationToken, replacing, capped, withoutHevc: true, planned: planned);
            }
            if (admitted.Admitted) return prepared with { Decision = admitted.Decision, Reservation = admitted.Reservation, LimitedBy = admitted.LimitedBy };
            if (admitted.MaxBitrate is { } cap && !capped && (options.MaxBitrate is not { } own || own > cap))
            {
                // The scan was waited for once already (its index is in memory if it landed): the capped decision does not wait again.
                var lower = await PrepareAsync(file, source, profile, options with { MaxBitrate = cap }, env, cancellationToken, replacing, capped: true,
                                               withoutHevc: withoutHevc, planned: planned);
                return lower.Failure == null ? lower with { LimitedBy = lower.LimitedBy ?? "bandwidth" } : lower;
            }
            _logger.LogInformation("Playback of file {FileId} refused: the server's {Budget} budget is used up", file.Id, admitted.LimitedBy);
            return new Prepared(Capacity(admitted.LimitedBy switch
            {
                "bandwidth" => "This server's playback upload limit is reached right now. Try again in a moment.",
                "cache"     => "This server's playback cache is full right now. Try again in a moment.",
                _           => "This server is transcoding as much as it can right now. Try again in a moment.",
            }, 10, CapacityReasons.Busy));
        }
    }

    /// <summary>
    ///     The AAC streams of <paramref name="source"/> a session would copy whose bitrate the probe did not report (Matroska
    ///     and WebM give none per stream): the file's packet scan tallies them. <see langword="null"/>
    ///     when there is none.
    /// </summary>
    /// <param name="source"> The version. </param>
    internal static IReadOnlyList<int>? UnratedCopiedAudio(PlaybackSource source)
    {
        var copyable = (source.Container ?? "").ToLowerInvariant() is "" or "mp4" or "m4v" or "mov" or "matroska" or "webm" or "m4a";
        if (!copyable) return null;
        var streams = source.Audio.Where(a => a.Bitrate is not > 0 && PlaybackDecider.Normalize(a.Codec) == "aac").Select(a => a.Index).ToList();
        return streams.Count == 0 ? null : streams;
    }

    /// <summary>
    ///     <paramref name="source"/> with the measured rate of each audio stream the probe gave none for and
    ///     <paramref name="index"/>'s scan tallied: its packet bytes plus the fMP4 framing a copied rendition adds
    ///     (<see cref="FramingBytesPerFrame"/> per packet, <see cref="FramingBytesPerSegment"/> per ~4 s segment), over the time
    ///     they span. <see langword="null"/> when nothing changes.
    /// </summary>
    /// <param name="source"> The version. </param>
    /// <param name="index"> Its keyframe index. </param>
    internal static PlaybackSource? WithMeasuredAudio(PlaybackSource source, KeyframeIndex? index)
    {
        if (index?.AudioStreams is not { Count: > 0 } tallies) return null;
        var changed = false;
        var audio = source.Audio.Select(stream =>
        {
            if (stream.Bitrate is > 0 || !tallies.TryGetValue(stream.Index, out var tally) || tally.Seconds <= 0) return stream;
            changed = true;
            var bits = (tally.Bytes + tally.Packets * FramingBytesPerFrame) * 8.0 + Math.Ceiling(tally.Seconds / 4) * FramingBytesPerSegment * 8.0;
            return stream with { Bitrate = (long)Math.Ceiling(bits / tally.Seconds) };
        }).ToList();
        return changed ? source with { Audio = audio } : null;
    }

    /// <summary>
    ///     The environment with encoders their self-test found unusable left out: a hardware HEVC encoder that cannot run here
    ///     is not offered, and an unusable VideoToolbox H.264 falls back to libx264. Encoders not tested yet are kept and their
    ///     self-test is started in the background. A GPU vendor's encoder is kept only once its self-test passed (fail closed:
    ///     until then, and when it fails, rungs use libx264; <see cref="PlaybackEncoderRegistry.Offered"/>).
    /// </summary>
    private PlaybackEnvironment Usable(PlaybackEnvironment env)
    {
        if (_encoders == null) return env;
        var caps = _encoders.Offered(env.Capabilities, env.FallbackH264);
        // A master without an HEVC encoder of its own (Linux) offers HEVC when a ready node makes it — only while
        // local encoding is off, as this host would otherwise be handed an encoder it does not have.
        if (caps.HevcEncoder == null && _producers?.RemoteHevcEncoder() is { } remote) caps = caps with { HevcEncoder = remote };
        // Likewise HDR rungs, when a ready node's HEVC encoder passed the HDR self-test.
        if (caps.HdrEncoder == null && caps.HevcEncoder != null && _producers?.RemoteHdrEncoder() is { } remoteHdr) caps = caps with { HdrEncoder = remoteHdr };
        return ReferenceEquals(caps, env.Capabilities) ? env : env with { Capabilities = caps };
    }

    /// <summary>
    ///     The copy and audio runs (the master's resident processes) a playback of <paramref name="decision"/>
    ///     needs: none for Direct Play; a transcode's audio rendition; a Direct Stream's copied video and its audio — one single-demux
    ///     run where the engine makes one (Linux, macOS), two on Windows.
    /// </summary>
    private int ContinuousRuns(PlaybackDecision decision)
    {
        if (decision.Method == PlaybackMethod.DirectPlay) return 0;
        var audio = decision.Audio.Any(a => a.Selected) ? 1 : 0;
        if (decision.Method != PlaybackMethod.DirectStream) return audio;
        var singleDemux = audio == 1 && Engine.Options.SingleDemuxDirectStream && !OperatingSystem.IsWindows();
        return 1 + (singleDemux ? 0 : audio);
    }

    /// <summary> Whether a rung's segments may come from producers with different inits (its encoder's self-test found its init unstable). </summary>
    private bool PerSegmentInit(VideoTranscodeSpec rung) => _encoders?.Traits(rung.Encoder) is { InitStable: false };

    /// <summary>
    ///     Whether a rung opens as an <b>open</b> rendition — keyed by its declared spec, a producer init per segment — because
    ///     a cluster node may write some of its chunks (or local encoding is off). Otherwise the rung keeps its pinned key.
    /// </summary>
    private bool OpenRung(VideoTranscodeSpec rung) => _producers?.MayMix(rung) == true;

    /// <summary> The cluster nodes that may produce a playback's open rungs (the session view's <c>transcode.nodes</c>). </summary>
    private IReadOnlyList<string> NodesOf(SessionPlayback playback)
    {
        if (_producers == null || playback.Set is not { } set) return [];
        return set.Video.Where(v => v.Descriptor is { IsOpen: true, Transcode: not null })
                        .SelectMany(v => _producers.NodesFor(v.Descriptor.Transcode!))
                        .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    ///     The environment with the tone mappers validated on this host for an HDR or Dolby Vision source: the first such
    ///     session after an install or ffmpeg change waits for the validation runs (about a second; the micro-benchmark usually
    ///     did them when the media server started). Without the registry, or when validation was interrupted, the static rule
    ///     applies (zscale from the filter list).
    /// </summary>
    private async Task<PlaybackEnvironment> WithToneMappersAsync(PlaybackSource source, PlaybackEnvironment env, CancellationToken cancellationToken)
    {
        if (_encoders == null || (PlaybackDecider.RangeOf(source) == VideoRange.Sdr && source.Hdr != HdrFormat.DolbyVision)) return env;
        try
        {
            var mappers = await _encoders.ToneMappersAsync(cancellationToken);
            return env with { Capabilities = env.Capabilities with { ToneMappers = mappers.Mappers, DolbyVisionToneMapper = mappers.DolbyVision } };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return env;
        }
    }

    /// <summary>
    ///     Whether <paramref name="burnIn"/> can be burned in, as far as
    ///     <see cref="PlaybackSessionOptions.BurnInCheckWait"/> tells — its one-time extraction (shared with the chunks and the
    ///     prewarm), which publishes a track only after indexing it. False only for a definite failure (not PGS, empty, malformed, over the structure bounds);
    ///     true when it passed or was not known in time (its first chunk then reports a failure as <c>422</c>).
    /// </summary>
    private async Task<bool> BurnableAsync(LibraryFile file, BurnInSubtitle burnIn, CancellationToken cancellationToken)
    {
        var input = new PlaybackInput(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path);
        // Not tied to the request: an extraction still running when the wait ends keeps going until the session's prewarm has
        // joined it (it is shared), so a large file is not read twice; then this wait lets go.
        var wait = new CancellationTokenSource();
        var extraction = _vtt.GetImageTrackAsync(input, burnIn, wait.Token);
        try
        {
            if (await Task.WhenAny(extraction, Task.Delay(_manager.Options.BurnInCheckWait, cancellationToken)) != extraction) return true;
            // The published track was indexed (bounds included) before it was published: a failure for good is a refusal.
            try { await extraction; }
            catch (SubtitleFailedException) { return false; }
            catch (SubtitleUnavailableException) { return true; }
            catch (OperationCanceledException) { return true; }
            return true;
        }
        finally
        {
            if (extraction.IsCompleted) wait.Dispose();
            else
            {
                _ = extraction.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                _ = Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None).ContinueWith(_ => { wait.Cancel(); wait.Dispose(); }, TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    ///     The burn-in description of the selected subtitle when it is an image track, else null. A sidecar's own
    ///     version (size and modification time) is part of it: a <c>.sup</c> next to the video can change on its own.
    /// </summary>
    /// <remarks>
    ///     A sidecar also carries the shift text sidecars get — the video's container start time —
    ///     so its display sets are read on the same clock as an <c>.srt</c> next to it (sidecars are authored 0-based).
    /// </remarks>
    private BurnInSubtitle? BurnIn(LibraryFile file, IReadOnlyList<StoredSubtitleStream> tracks, string? subtitleId)
    {
        if (subtitleId == null || tracks.FirstOrDefault(t => t.Id == subtitleId) is not { ImageBased: true } track) return null;
        string? sidecarVersion = null;
        if (track.Source != "embedded" && track.File is { } name && !string.IsNullOrEmpty(file.Directory) && name == Path.GetFileName(name))
        {
            try
            {
                var info = new FileInfo(Path.Combine(file.Directory, name));
                if (info.Exists) sidecarVersion = FormattableString.Invariant($"{info.Length}-{info.LastWriteTimeUtc.Ticks}");
                // A VobSub pair's .sub (the pictures) changes on its own too: the version covers both files.
                if (sidecarVersion != null && track.Companion is { } companion && companion == Path.GetFileName(companion))
                {
                    var data = new FileInfo(Path.Combine(file.Directory, companion));
                    var both = FormattableString.Invariant($"{info.Length}|{info.LastWriteTimeUtc.Ticks}|{(data.Exists ? data.Length : -1)}|{(data.Exists ? data.LastWriteTimeUtc.Ticks : 0)}");
                    sidecarVersion = FormattableString.Invariant($"{info.Length}-{System.IO.Hashing.XxHash64.HashToUInt64(System.Text.Encoding.UTF8.GetBytes(both))}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The extraction reports a missing or unreadable sidecar.
            }
        }
        var burnIn = PlaybackDecider.BurnInFor(track, sidecarVersion);
        if (burnIn == null) return null;
        burnIn = burnIn with { SourceStartSeconds = file.StartTimeSeconds is { } start && double.IsFinite(start) ? start : 0 };
        return burnIn.SidecarFile != null ? burnIn with { SidecarShiftSeconds = _vtt.SidecarShiftSeconds(file) } : burnIn;
    }

    /// <summary>
    ///     For a fixed plan made before the file's packet scan (no keyframe index yet: a TS recording played at once), how the
    ///     engine reads the index when a chunk finds no frame to start from — the scan of this version, joined when it already runs
    ///     (<see cref="KeyframeIndexService.ScanAsync"/>); null for any other plan. A scan cut short gives no index.
    /// </summary>
    private Func<CancellationToken, Task<KeyframeIndex?>>? IndexScanFor(SegmentPlan plan, LibraryFile file, PlaybackSource source)
    {
        if (plan.Mode != SegmentPlanMode.Fixed || plan.SeekFrom != null) return null;
        var keyframeSource = new KeyframeSource(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path, file.Container, file.VideoCodec, UnratedCopiedAudio(source));
        var keyframes = _keyframes;
        return async token =>
        {
            try { return await keyframes.ScanAsync(keyframeSource, token).ConfigureAwait(false); }
            catch (KeyframeScanCutShortException) { return null; }
        };
    }

    /// <summary> Opens the engine stream set (HLS) and the source lease of a prepared playback. </summary>
    private SessionPlayback Open(string sessionId, LibraryFile file, PlaybackSource source, DeviceProfile profile, PlaybackOptions requested, Prepared built,
                                 IReadOnlyList<StoredSubtitleStream> tracks, string? subtitleId, double startSeconds, double? creditsStart, PlaybackEnvironment env,
                                 int? playingHeight = null, DetectedMarkers? detected = null)
    {
        var decision = built.Decision!;
        var lease = _manager.Leases.Acquire(file.Path, file.Size, file.Mtime);
        PlaybackStreamSet? set = null;
        try
        {
            if (decision.Method != PlaybackMethod.DirectPlay)
            {
                set = Engine.Open(new PlaybackStreamSetRequest
                {
                    OwnerId                 = sessionId,
                    Input                   = new PlaybackInput(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path),
                    Plan                    = built.Plan!,
                    FfmpegSignature         = env.RenditionSignature,
                    Video                   = decision.Variants.Select(v => v.IsOriginal
                                                  ? new VideoRenditionRequest(v.Id, Copy: decision.VideoCopy)
                                                  : new VideoRenditionRequest(v.Id, Transcode: v.Transcode, PerSegmentInit: PerSegmentInit(v.Transcode!),
                                                                              Open: OpenRung(v.Transcode!))).ToList(),
                    Audio                   = decision.Audio.Select(a => a.Spec).ToList(),
                    StartSeconds            = startSeconds,
                    InitialVariantId        = InitialVariant(decision, requested.Quality, playingHeight),
                    InitialAudioStreamIndex = decision.SelectedAudioIndex,
                    SourceClass             = PlaybackEncoderRegistry.SourceClassOf(source),
                    IndexScan               = IndexScanFor(built.Plan!, file, source),
                });
            }
        }
        catch
        {
            lease.Dispose();
            built.Reservation?.Dispose();
            throw;
        }
        return new SessionPlayback
        {
            Reservation         = built.Reservation,
            LimitedBy           = built.LimitedBy,
            File                = file,
            Source              = source,
            Decision            = decision,
            Profile             = profile,
            Options             = built.Options!,
            Plan                = built.Plan,
            Index               = built.Index,
            Set                 = set,
            Lease               = lease,
            Subtitles           = tracks,
            SubtitleId          = subtitleId,
            StartSeconds        = startSeconds,
            CreditsStartSeconds = creditsStart,
            DetectedMarkers     = detected,
        };
    }

    /// <summary>
    ///     The variant hls.js loads first: the one the requested quality locks (the player locks it client-side) — the best
    ///     variant whose class is at most the quality (<see cref="QualityClass"/>, the Original first in its class); after a PATCH
    ///     that swaps renditions (burn-in on/off), the rung at or below the height the client was playing; else the first.
    /// </summary>
    internal static string InitialVariant(PlaybackDecision decision, string quality, int? playingHeight = null)
    {
        if (quality == "original") return decision.Variants.FirstOrDefault(v => v.IsOriginal)?.Id ?? decision.Variants[0].Id;
        if (quality == "auto" && playingHeight is { } playing)
            return decision.Variants.Where(v => v.Height <= playing).OrderByDescending(v => v.Height).ThenBy(v => v.IsOriginal).Select(v => v.Id).FirstOrDefault()
                   ?? decision.Variants[^1].Id;
        if (int.TryParse(quality, NumberStyles.None, CultureInfo.InvariantCulture, out var cap))
            return decision.Variants.Select(v => (v.Id, v.IsOriginal, v.Height, Class: QualityClass.Of(v.Width, v.Height)))
                                    .Where(v => v.Class <= cap)
                                    .OrderByDescending(v => v.Class).ThenByDescending(v => v.IsOriginal).ThenByDescending(v => v.Height)
                                    .Select(v => v.Id).FirstOrDefault() ?? decision.Variants[0].Id;
        return decision.Variants[0].Id;
    }

    /// <summary>
    ///     Starts the WebVTT conversion of the selected text subtitle, so the player's first request finds it ready — or, for a
    ///     burned-in image track, its extraction: the chunks wait for it, and a waiter for the playback's lifetime keeps
    ///     a long extraction alive across chunk retries.
    /// </summary>
    private void Prewarm(SessionPlayback playback)
    {
        if (playback.Options.BurnIn is { } burnIn && playback.Set != null)
        {
            var input = playback.Set.Input;
            var token = playback.Lifetime.Token;
            _ = Task.Run(async () =>
            {
                try { await _vtt.GetImageTrackAsync(input, burnIn, token); }
                catch (OperationCanceledException) { /* the playback ended */ }
                catch (Exception ex) { _logger.LogWarning("Extracting image subtitle {Id} for burn-in failed: {Message}", burnIn.Id, ex.Message); }
            });
            return;
        }
        if (playback.SubtitleId is not { } id || playback.Subtitles.FirstOrDefault(t => t.Id == id) is not { } track || !VttService.IsConvertible(track)) return;
        // Bound to the playback: when the session ends (or a PATCH replaces it) and nobody else waits for the same
        // conversion, it stops — its ffmpeg is killed.
        var lifetime = playback.Lifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await _vtt.GetPathAsync(playback.File, track, playback.TimelineShift, lifetime);
                // An ASS track's original script too, so the next session knows whether it is styled.
                if (VttService.IsAss(track)) await _vtt.GetAssPathAsync(playback.File, track, playback.TimelineShift, lifetime);
            }
            catch (OperationCanceledException) { /* the playback ended */ }
            catch (Exception ex) { _logger.LogDebug(ex, "Pre-converting subtitle {Id} failed", id); }
        });
    }

    /// <summary>
    ///     The version to play when the client did not choose: the profile's last played version when it is
    ///     still available, else the first version (default first, then best first) the device can Direct Play, else the
    ///     best one within the device's size, else the best.
    /// </summary>
    private static LibraryFile? ChooseVersion(IReadOnlyList<LibraryFile> versions, int? defaultFileId, int? lastFileId, DeviceProfile profile,
                                              string quality, long? maxBitrate, PlaybackCapabilities capabilities)
    {
        var present = versions.Where(f => f.MissingSince == null).ToList();
        if (present.Count == 0) return null;
        if (lastFileId is { } last && present.FirstOrDefault(f => f.Id == last) is { } lastFile) return lastFile;
        var ordered = present.OrderByDescending(f => f.Id == defaultFileId)
                             .ThenBy(f => new VersionFacts(f.Id, f.Width, f.Height, f.HdrFormat, f.Bitrate, f.IsStackedPart, true), VersionPreference.BestFirst)
                             .ToList();
        var options = new PlaybackOptions { Quality = quality, MaxBitrate = maxBitrate };
        foreach (var file in ordered)
            if (PlaybackDecider.Decide(PlaybackSource.From(file), profile, options, capabilities) is { Method: PlaybackMethod.DirectPlay } plays
                && !PlaybackDecider.IsFallback(plays))
                return file;
        return ordered.Where(f => (f.Width ?? 0) <= profile.MaxWidth && (f.Height ?? 0) <= profile.MaxHeight)
                      .OrderBy(f => new VersionFacts(f.Id, f.Width, f.Height, f.HdrFormat, f.Bitrate, f.IsStackedPart, true), VersionPreference.BestFirst)
                      .FirstOrDefault() ?? ordered[0];
    }

    /// <summary>
    ///     Whether two versions' content lengths differ by more than 3 % (then resume starts at 0). Content lengths, not
    ///     durations: a Matroska duration is its end timestamp, so a version starting 2.5 s in would look 2.5 s longer than
    ///     the same cut starting at 0.
    /// </summary>
    private static bool DurationDiffers(LibraryFile a, LibraryFile b)
    {
        if (a.DurationSeconds is not > 0 || b.DurationSeconds is not > 0) return false;
        var x = PlaybackSource.From(a).ContentSeconds;
        var y = PlaybackSource.From(b).ContentSeconds;
        return Math.Abs(x - y) > 0.03 * Math.Max(x, y);
    }

    /// <summary> The first audio stream in the preferred language, else null (the decider then takes the default). </summary>
    private static int? PreferredAudio(PlaybackSource source, string? language)
    {
        var wanted = Language(language);
        if (wanted == null) return null;
        return source.Audio.Where(a => Language(a.Language) == wanted).OrderByDescending(a => a.Default).Select(a => (int?)a.Index).FirstOrDefault();
    }

    private static string? Language(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        return Library.Classification.SubtitleLanguages.TryNormalize(tag.Trim().Split('-', '_')[0], out var code) && code != "und" ? code : null;
    }

    /******************************************************************
     *  PATCH
     ******************************************************************/

    /// <summary> <c>PATCH /playback/sessions/{id}</c>. </summary>
    /// <param name="principal"> The request's profile (the session's owner). </param>
    /// <param name="session"> The live session. </param>
    /// <param name="body"> <c>{ audioIndex?, subtitleId?, quality?, maxBitrate?, versionId?, positionSeconds }</c>. </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    public async Task<IActionResult> PatchAsync(PlayerPrincipal principal, PlaybackSession session, JsonElement body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(session);
        if (body.ValueKind != JsonValueKind.Object) return MediaApiError.BadRequest("The body must be a JSON object.");
        if (!_manager.Rates.TryTake(principal.UserId, PlaybackRateKind.Patch, out var wait)) return TooManyRequests(wait);
        var current = session.Playback;
        var problems = new List<string>();

        double position = session.Position;
        if (Member(body, "positionSeconds") is { } p)
        {
            if (p.ValueKind != JsonValueKind.Number || !p.TryGetDouble(out position) || !double.IsFinite(position) || position < 0)
                problems.Add("positionSeconds must be ≥ 0");
        }
        var audioIndex = current.Options.AudioStreamIndex ?? current.Decision.SelectedAudioIndex;
        if (Member(body, "audioIndex") is { } a)
        {
            if (a.ValueKind == JsonValueKind.Null) audioIndex = null;
            else if (a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var value)) audioIndex = value;
            else problems.Add("audioIndex must be an integer or null");
        }
        var quality = current.Options.Quality;
        if (Member(body, "quality") is { } q)
        {
            if (q.ValueKind == JsonValueKind.Null) quality = "auto";
            else if (q.ValueKind == JsonValueKind.String && PlaybackOptions.Qualities.Contains(q.GetString()!)) quality = q.GetString()!;
            else problems.Add("quality must be one of " + string.Join(", ", PlaybackOptions.Qualities));
        }
        var maxBitrate = current.Options.MaxBitrate;
        if (Member(body, "maxBitrate") is { } m)
        {
            if (m.ValueKind == JsonValueKind.Null) maxBitrate = null;
            else if (m.ValueKind == JsonValueKind.Number && m.TryGetInt64(out var cap) && cap > 0) maxBitrate = cap;
            else problems.Add("maxBitrate must be a positive integer or null");
        }
        int? versionId = null;
        if (Member(body, "versionId") is { } v && v.ValueKind != JsonValueKind.Null)
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var id) && id > 0) versionId = id;
            else problems.Add("versionId must be a positive id");
        }
        string? subtitleRequest = null;
        var subtitleGiven = false;
        if (Member(body, "subtitleId") is { } s)
        {
            subtitleGiven = true;
            if (s.ValueKind == JsonValueKind.Null) subtitleRequest = "off";
            else if (s.ValueKind == JsonValueKind.String && (s.GetString() == "off" || SubtitleIdShape().IsMatch(s.GetString()!))) subtitleRequest = s.GetString();
            else problems.Add("subtitleId must be a subtitle id, \"off\" or null");
        }
        if (problems.Count > 0) return MediaApiError.BadRequest(string.Join("; ", problems) + ".");

        // The version: the current one, or another version of the item resolved through the profile's policy.
        var file = current.File;
        var detected = current.DetectedMarkers;
        if (versionId is { } wantedVersion && wantedVersion != file.Id)
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var itemId = session.Item.Id;
            var other = await PlayerPolicy.VersionsOf(db, principal, itemId).AsNoTracking().Where(f => f.Id == wantedVersion).FirstOrDefaultAsync(cancellationToken);
            if (other == null) return MediaApiError.NotFound("No such version of this title.");
            if (other.MissingSince != null || !File.Exists(other.Path)) return Unavailable();
            if (await ChangedOnDiskAsync(other, cancellationToken) is { } changedOnDisk) return changedOnDisk;
            file = other;
            detected = await MarkerAnalyzer.ForFileAsync(db, other, cancellationToken);
        }
        var source = file.Id == current.File.Id ? current.Source : PlaybackSource.From(file);
        var tracks = file.Id == current.File.Id ? current.Subtitles : StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson);
        if (audioIndex is { } audio && source.Audio.All(x => x.Index != audio)) audioIndex = null;

        var subtitleId = file.Id == current.File.Id ? current.SubtitleId : null;
        if (subtitleGiven)
        {
            if (subtitleRequest == "off") subtitleId = null;
            else
            {
                var track = tracks.FirstOrDefault(t => t.Id == subtitleRequest);
                if (track == null) return MediaApiError.BadRequest("subtitleId is not a subtitle track of this version.");
                if (track.ImageBased && PlaybackDecider.BurnInFor(track) == null) return Unplayable(UnplayableReasons.SubtitleBurnInUnavailable);
                subtitleId = track.Id;
            }
        }

        var env = Usable(await _probe.GetAsync(cancellationToken: cancellationToken));
        // Burn-in on or off: the image track selected is part of every rung's spec, so turning it on or off changes
        // the renditions (a swap; the player reloads on the burned id), and off decides again as without it — Direct Play or
        // Direct Stream where the file allows. The reload starts at the rung the client is playing now.
        var burnIn = BurnIn(file, tracks, subtitleId);
        // A newly selected image track is checked first; the session is left unchanged when it cannot be burned in (the
        // burned id it already plays was checked when it was selected).
        if (burnIn != null && subtitleGiven && subtitleId != current.SubtitleId && !await BurnableAsync(file, burnIn, cancellationToken))
            return Unplayable(UnplayableReasons.SubtitleBurnInUnavailable);
        var options = new PlaybackOptions { AudioStreamIndex = audioIndex, Quality = quality, MaxBitrate = maxBitrate, BurnIn = burnIn };
        var built = await PrepareAsync(file, source, current.Profile, options, env, cancellationToken, replacing: current.Reservation,
                                       planned: file.Id == current.File.Id ? current.Index : null);
        if (built.Failure != null) return built.Failure;
        source = built.Clamped ?? source;
        var previousView = current.View as SessionView;
        if (file.Id == current.File.Id && SameRenditions(current, built))
        {
            built.Reservation?.Dispose();                          // the current playback keeps its own share
            if (position >= current.TimelineEnd) position = Math.Max(0, current.TimelineEnd - 1);
            session.Move(position);
            // Nothing changes for the player's engine: subtitles are client-side, the position is a seek.
            current.SubtitleId = subtitleId;
            if (current.Set != null) Engine.Seek(current.Set, position);
            current.View = BuildView(session, current, position, previousView?.Next);
            return PlayerJson.Ok(current.View);
        }

        // The position is the current playback's time: carried over through the stored (container-start) form, so it
        // stays on the same frame when the new playback's timeline (another version, HLS ↔ Direct Play) differs.
        var shift = built.Plan?.Origin ?? 0;
        var (storeOffset, timelineEnd) = Offsets(source, shift);
        position = Math.Max(0, current.ToStored(position) + storeOffset);
        if (position >= timelineEnd) position = Math.Max(0, timelineEnd - 1);
        session.Move(position);

        var chapters = Shifted(VersionViews.Chapters(file), shift);
        var playing = current.Set?.ActiveVideoVariantId is { } activeId ? current.Decision.Variants.FirstOrDefault(v => v.Id == activeId)?.Height : null;
        var next = Open(session.Id, file, source, current.Profile, options, built, tracks, subtitleId, position, Markers(chapters, detected, shift).CreditsStartSeconds, env, playing,
                        detected);
        try
        {
            next.View = BuildView(session, next, position, previousView?.Next);
        }
        catch
        {
            // The new set and its lease must not outlive a failed PATCH.
            await _manager.DiscardAsync(next);
            throw;
        }
        if (!await _manager.ReplaceAsync(session, next)) return SessionExpired(session);
        Prewarm(next);
        _logger.LogInformation("Playback session {SessionId} changed to version {FileId} by {Method} ({Reason})",
                               session.Id, file.Id, next.Method, next.Decision.Reason ?? "direct play");
        return PlayerJson.Ok(next.View);
    }

    private static bool SameRenditions(SessionPlayback current, Prepared built)
    {
        var decision = built.Decision!;
        if (decision.Method != current.Method) return false;
        if (decision.Method == PlaybackMethod.DirectPlay) return decision.SelectedAudioIndex == current.Decision.SelectedAudioIndex;
        return Equals(decision.VideoCopy, current.Decision.VideoCopy)
               && decision.Variants.Select(v => (v.Id, v.Transcode)).SequenceEqual(current.Decision.Variants.Select(v => (v.Id, v.Transcode)))
               && decision.Audio.Select(x => x.Spec).SequenceEqual(current.Decision.Audio.Select(x => x.Spec))
               && built.Plan?.Hash == current.Plan?.Hash;
    }

    private static JsonElement? Member(JsonElement body, string name)
        => body.TryGetProperty(name, out var value) ? value : null;

    /******************************************************************
     *  Progress and end
     ******************************************************************/

    /// <summary> <c>POST /playback/sessions/{id}/progress</c>: lease renewal, playhead and the profile's resume point. </summary>
    /// <param name="session"> The live session. </param>
    /// <param name="body"> <c>{ positionSeconds, state, variantId?, bufferedSeconds? }</c>. </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    public async Task<IActionResult> ProgressAsync(PlaybackSession session, JsonElement body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (ReadReport(body, out var request, out var position, out var state) is { } problem) return MediaApiError.BadRequest(problem);

        var renewal  = _manager.Renew(session, position, state: state, playing: state == PlaybackClientState.Playing);
        AfterLeaseRenewed?.Invoke(session);
        var expires  = renewal.ExpiresAt;
        var playback = session.Playback;
        if (playback.Set is { } set)
        {
            Engine.ReportProgress(set, position, state);
            if (request.VariantId != null && set.Video.FirstOrDefault(v => v.VariantId == request.VariantId) is { } variant)
                Engine.SetActive(set, variant, null);
        }

        // The lease and playhead move on every report; the database write is skipped for reports less than 2 s after the
        // last saved one in the same state (a client may report as often as it likes).
        // The answer says what the report wrote (stored), with the stamp of that write and the server's clock — the lease end is
        // that clock plus the lease (Renew): the clock Renew used, not the end minus the lease read again (a lease saved in between
        // would skew that answer's serverTime by the change).
        // A report whose session ended while it was answered — a credential change that kept the profile's version (a device's
        // sign-out, a profile switch on it) — gets the 410 with what the end said (tokenRevoked, pinRequired / signedOut), as a
        // held request does, even when its save went through (only a version change fails the save).
        var serverTime = renewal.ServerTime;
        if (!session.ShouldSaveProgress(_manager.Now, state)) return session.IsEnded ? SessionExpired(session) : PlayerJson.Ok(new ProgressView(expires, serverTime, Stored: false));
        var saved = await SaveAsync(session, playback, position, cancellationToken);
        return saved.Ended || session.IsEnded ? SessionExpired(session) : PlayerJson.Ok(new ProgressView(expires, serverTime, saved.Stored, saved.Stored ? saved.LastPlayedAt : null));
    }

    /// <summary>
    ///     A progress report's position and state, read as <see cref="ProgressAsync"/> reads them (one reader for the live and
    ///     the late path) → null, or the <c>400</c> message of a report that is not one.
    /// </summary>
    private static string? ReadReport(JsonElement body, out ProgressRequest request, out double position, out PlaybackClientState state)
    {
        ProgressRequest? read;
        try { read = body.ValueKind == JsonValueKind.Object ? body.Deserialize<ProgressRequest>(PlayerJson.Options) : null; }
        catch (JsonException) { read = null; }
        request  = read ?? new ProgressRequest();
        position = 0;
        state    = PlaybackClientState.Playing;
        if (read?.PositionSeconds is not { } reported || !double.IsFinite(reported) || reported < 0) return "positionSeconds (≥ 0) is required.";
        position = reported;
        switch (read.State ?? "playing")
        {
            case "playing":   state = PlaybackClientState.Playing; break;
            case "paused":    state = PlaybackClientState.Paused; break;
            case "buffering": state = PlaybackClientState.Buffering; break;
            default: return "state must be playing, paused or buffering.";
        }
        return null;
    }

    /// <summary>
    ///     How long after its session ended a progress report's body may complete and still be saved — the
    ///     report was already sent when the session ended (its request began before the end) and its last bytes came just after (a slow
    ///     uplink; Kestrel's minimum body data rate bounds a trickle).
    /// </summary>
    public static readonly TimeSpan LateReportWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     <c>POST …/progress</c> of a session found ended. A report whose request began before the end
    ///     (<paramref name="began"/>, the session clock as the request reached its filters, before its body was read) and whose body
    ///     completed within <see cref="LateReportWindow"/> after the end is saved first, through <see cref="SaveEndedAsync"/> — the
    ///     DELETE path's late save: the request's own profile (the ended session is found by its owner), never over a newer play (the
    ///     tombstone's mark) — and never over a position the session wrote after the report began (its DELETE's final position, for
    ///     one). Then the same <c>410</c> as every request of an ended session. Saving only a report whose body was whole before
    ///     the end would lose the same pause report a fraction of a second slower. Every end that moves the
    ///     profile's version still refuses it — sign out everywhere, a password or PIN change, new rating limits or library access, the
    ///     household flag, a disabled profile — and a removed profile has none: the state write's version check refuses them all.
    /// </summary>
    /// <param name="principal"> The request's profile (the session's owner). </param>
    /// <param name="ended"> The ended session. </param>
    /// <param name="body"> The report. </param>
    /// <param name="began"> When the request began, on the session clock (null: unknown — nothing is saved). </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    public async Task<IActionResult> ProgressOfEndedAsync(PlayerPrincipal principal, EndedPlaybackSession ended, JsonElement body, DateTime? began,
                                                          CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ended);
        // The session's saved mark is read ONCE. The guard and the save's notPlayedAfter use the same time, so a DELETE of this
        // ended session recorded between them (its final position, written after this report began) is never overwritten: the
        // state write refuses this report, the title having been played after the time the guard saw. Reading the mark again
        // would pass the DELETE's own time, which its write does not exceed.
        var markAt = ended.Saved?.At;
        if (began is { } start && start < ended.EndedAt && _manager.Now - ended.EndedAt <= LateReportWindow
            && ReadReport(body, out _, out var position, out _) == null
            && (markAt is not { } at || at <= start))
        {
            if (LateSaveGuarded is { } guarded) await guarded();
            await SaveEndedAsync(principal, ended, position, markAt, cancellationToken);
        }
        return SessionExpired(ended);
    }

    /// <summary>
    ///     Test hook: awaited after a late report passed its guard (the mark read once) and before its save. Null in production.
    /// </summary>
    internal Func<Task>? LateSaveGuarded { get; set; }

    /// <summary> <c>DELETE /playback/sessions/{id}?positionSeconds=</c> of a live session: final save, then the end. </summary>
    /// <param name="session"> The live session. </param>
    /// <param name="positionSeconds"> The final position, if sent. </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    public async Task DeleteAsync(PlaybackSession session, double? positionSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (positionSeconds is { } position)
        {
            session.Move(position);
            await SaveAsync(session, session.Playback, position, cancellationToken);
        }
        await _manager.EndAsync(session, PlaybackEndReason.Deleted);
    }

    /// <summary> A final position for a session that already ended (it expired while the player was away). </summary>
    /// <param name="principal"> The request's profile (the session's owner). </param>
    /// <param name="ended"> The ended session. </param>
    /// <param name="positionSeconds"> The final position. </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    public async Task SaveEndedAsync(PlayerPrincipal principal, EndedPlaybackSession ended, double positionSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ended);
        await SaveEndedAsync(principal, ended, positionSeconds, ended.Saved?.At, cancellationToken);
    }

    /// <summary> <see cref="SaveEndedAsync(PlayerPrincipal, EndedPlaybackSession, double, CancellationToken)"/>, written only while the title was not played after <paramref name="notPlayedAfter"/>. </summary>
    private async Task SaveEndedAsync(PlayerPrincipal principal, EndedPlaybackSession ended, double positionSeconds, DateTime? notPlayedAfter,
                                      CancellationToken cancellationToken)
    {
        var stored = Math.Max(0, positionSeconds - ended.StoreOffset);
        // A late final position where the session last wrote changes nothing (a woken player's DELETE of a paused
        // session); any other is written only while no other write played the title since that save — the tombstone's mark,
        // not EndedAt (the lease lapses up to a minute after the last write) — checked inside the state transaction.
        // The mark's time comes from the caller, read once (a late report passes the time its guard saw).
        var mark = ended.Saved;
        if (mark != null && mark.Unchanged(stored)) return;
        var outcome = await _states.SaveProgressAsync(principal, ended.ItemId, stored, ended.FileId, null, false,
                                                      _manager.Options.MinimumResumeSeconds, cancellationToken, notPlayedAfter: notPlayedAfter,
                                                      writerSessionId: ended.SessionId);
        if (!outcome.Succeeded)
        {
            _logger.LogDebug("Saving the final position of ended session failed: {Code}", outcome.Failure!.Code);
            return;
        }
        if (outcome.Value!.Changed.Count == 0) return;
        mark?.Record(stored, _manager.Now);
        // The frame made when the session ended was of the earlier position; this one is the resume point now. Once per ended
        // session (a client looping late saves never queues a frame per call), and after a short quiet time, so the frame is
        // of the position stored last.
        _resumeFrames?.TriggerLate(ended);
    }

    /// <summary>
    ///     What a session's save did — the session had to end (<see cref="Ended"/>), or it wrote the profile's state
    ///     (<see cref="Stored"/>, with that state's <c>lastPlayedAt</c> as the write's <c>userState.changed</c> carries it).
    /// </summary>
    private readonly record struct SessionSave(bool Ended, bool Stored, DateTime? LastPlayedAt)
    {
        public static SessionSave Nothing => new(false, false, null);
    }

    /// <summary> Saves progress with the session's principal and played version (see <see cref="SessionSave"/>). </summary>
    private async Task<SessionSave> SaveAsync(PlaybackSession session, SessionPlayback playback, double position, CancellationToken cancellationToken)
    {
        // Stored positions (and the completion rule against the played version's duration) count from the container start.
        var countPlay = !session.CountedPlay;
        var stored    = Math.Max(0, playback.ToStored(position));
        // A report where the session last wrote (or started) moves nothing — a player left paused renews its lease
        // without overwriting what another device stored since, and without a userState.changed every heartbeat.
        if (session.Saved.Unchanged(stored)) return SessionSave.Nothing;
        var credits   = playback.CreditsStartSeconds is { } c ? playback.ToStored(c) : (double?)null;
        var outcome = await _states.SaveProgressAsync(session.Principal, session.Item.Id, stored, playback.File.Id, credits,
                                                      countPlay, _manager.Options.MinimumResumeSeconds, cancellationToken,
                                                      writerSessionId: session.Id);
        if (outcome.Succeeded)
        {
            var change = outcome.Value!;
            if (change.Changed.Count > 0) session.Saved.Record(stored, _manager.Now);
            if (countPlay && PlaybackRules.IsComplete(stored, playback.File.DurationSeconds ?? session.Item.DurationSeconds, credits)) session.MarkCounted();
            // Stored = the write committed (and was published); its stamp is the entry this very change carries.
            var own = change.Changed.FirstOrDefault(entry => entry.Id == session.Item.Id);
            return new SessionSave(false, change.Written, change.Written ? own?.UserState.LastPlayedAt : null);
        }
        // The profile changed under the session (restrictions, PIN, sign-out …) or the title is no longer visible to it.
        // Both are an access change — the session is ended "access", so its player recreates it at the position
        // and the create checks access again (a sign-out or a stop from another device ends the session "revoked" first, through
        // the credential change, before any save can see it).
        if (outcome.Failure!.Code is MediaApiErrorCodes.Unauthorized or MediaApiErrorCodes.NotFound)
        {
            // "unauthorized" is the profile's version changed under the session — every token of it stopped working;
            // "not_found" is the title out of its view (its token still works: the recreate is answered on its own).
            await _manager.EndAsync(session, PlaybackEndReason.Access, tokenRevoked: outcome.Failure.Code == MediaApiErrorCodes.Unauthorized);
            return new SessionSave(true, false, null);
        }
        // Any other failure (a busy database, a constraint) does not end the session: the lease was renewed, so the
        // report is answered 200 with stored: false — the player keeps the position as unsaved and its next report writes it. Logged
        // and counted (GET /api/media-server/sessions progressSaveFailures).
        _manager.CountProgressSaveFailure();
        _logger.LogWarning("Saving progress of playback session {SessionId} failed ({Code}): {Message}", session.Id, outcome.Failure.Code, outcome.Failure.Message);
        return SessionSave.Nothing;
    }

    /******************************************************************
     *  Hot paths (no database)
     ******************************************************************/

    /// <summary>
    ///     The master playlist of a playback (built once, then cached): the Original's <c>CODECS</c> comes from its init
    ///     (primed at create, ~0.1 s cold), the rung's from its spec; copy <c>BANDWIDTH</c> is the peak per-segment rate
    ///     estimated from the keyframe index's byte offsets.
    /// </summary>
    /// <param name="playback"> An HLS playback. </param>
    /// <param name="cancellationToken"> Request aborted. </param>
    /// <returns> The text, or the engine outcome that prevented it (timeout/failed/closed). </returns>
    public async Task<(string? Text, SegmentWaitOutcome Outcome, TimeSpan RetryAfter, string? Reason, double? ReadyIn)> MasterAsync(SessionPlayback playback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(playback);
        if (playback.MasterText is { } cached) return (cached, SegmentWaitOutcome.Ready, TimeSpan.Zero, null, null);
        var set = playback.Set ?? throw new InvalidOperationException("Not an HLS playback.");
        var decision = playback.Decision;
        var variants = new List<MasterVariant>();
        var window = PeakWindow(playback.Plan!);
        // A Direct Stream ladder's Original declares its measured peak; its rungs were planned under that peak (PrepareAsync),
        // so it tops the ladder without being inflated above a rung's bound (an Original raised to the highest rung's bound
        // + 1 kb/s — up to 2.2 × the copy's real peak — keeps hls.js on a 480p/720p encode on links that carry the copy).
        foreach (var handle in set.Video)
        {
            var planned = decision.Variants.First(v => v.Id == handle.VariantId);
            string codec;
            long peak, average;
            if (planned.IsOriginal)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_manager.Options.MasterInitTimeout);
                PlaybackFileResult init;
                try { init = await Engine.GetInitAsync(set, handle, timeout.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (null, SegmentWaitOutcome.Timeout, TimeSpan.FromSeconds(2), null, null); }
                using (init)
                {
                    // The master's 503 says what the Original's init answered — its reason (preparing, busy, no_encoder, none for
                    // a failure) and its estimate — not busy whatever the init waited for.
                    if (init.Outcome != SegmentWaitOutcome.Ready || init.Track == null) return (null, init.Outcome, init.RetryAfter, init.Reason, init.ReadyInSeconds);
                    codec = init.Track.Codec;
                }
                (peak, average) = CopyBandwidth(playback);
            }
            else
            {
                // Each rung declares its own spec: CODECS pinned by profile/level, AVERAGE-BANDWIDTH = its target,
                // BANDWIDTH = the most its VBV lets any counted window carry (the maximum rate alone is exceeded by libx264
                // segments over complexity steps — 5.21 Mb/s against 4.40 declared).
                var rung = planned.Transcode!;
                codec   = rung.Codec;
                peak    = rung.PeakBitrate(window);
                average = rung.Bitrate;
            }
            var rate = planned.FrameRate > 0 ? planned.FrameRate : 24000.0 / 1001;
            variants.Add(new MasterVariant($"video/{handle.VariantId}/{handle.Key}/index.m3u8", codec, planned.Width, planned.Height, rate, planned.Range, peak, average));
        }
        var audio = new List<MasterAudio>();
        foreach (var handle in set.Audio)
        {
            var planned = decision.Audio.First(a => a.StreamIndex == handle.AudioStreamIndex);
            audio.Add(new MasterAudio($"audio/{handle.AudioStreamIndex!.Value.ToString(CultureInfo.InvariantCulture)}/{handle.Key}/index.m3u8",
                                      AudioLabel(planned.Language, planned.Title, planned.Channels, handle.AudioStreamIndex.Value), planned.Language,
                                      planned.Channels, planned.Selected, planned.Codec, planned.Spec.Bitrate));
        }
        var text = PlaylistWriter.Master(variants, audio);
        playback.MasterText = text;
        return (text, SegmentWaitOutcome.Ready, TimeSpan.Zero, null, null);
    }

    /// <summary>
    ///     The shortest window a transcoded rung's <c>BANDWIDTH</c> counts over: the peak
    ///     segment bit rate is taken over contiguous segments lasting at least half the target duration (RFC 8216bis
    ///     §4.4.6.2), so the window is that, or the plan's shortest segment when it is longer.
    /// </summary>
    /// <param name="plan"> The playback's plan. </param>
    internal static double PeakWindow(SegmentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Count == 0) return 4;
        var shortest = double.MaxValue;
        for (var n = 0; n < plan.Count; n++) shortest = Math.Min(shortest, plan.DurationOf(n));
        return Math.Max(0.5 * plan.TargetDuration, shortest);
    }

    /// <summary>
    ///     The media playlist of one rendition of an HLS playback (every rendition shares the plan): one
    ///     <c>EXT-X-MAP:URI="init.mp4"</c>, or — for a rung whose segments may come from producers with different inits
    ///     (<see cref="RenditionDescriptor.PerSegmentInit"/>) — <c>init/{n}.mp4</c> before every segment.
    /// </summary>
    /// <param name="playback"> An HLS playback. </param>
    /// <param name="rendition"> One of its renditions. </param>
    public static string MediaPlaylist(SessionPlayback playback, RenditionHandle rendition)
    {
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(rendition);
        var plan = playback.Plan ?? throw new InvalidOperationException("Not an HLS playback.");
        return rendition.Descriptor.PerSegmentInit
            ? playback.PerSegmentMediaText ??= PlaylistWriter.Media(plan, perSegmentInit: true)
            : playback.MediaText ??= PlaylistWriter.Media(plan);
    }

    /// <summary>
    ///     fMP4 framing a copied video segment adds to its sample bytes: about 16 bytes a sample in its
    ///     <c>trun</c> and the <c>moof</c>/<c>mdat</c> headers — counted when the index's offsets are video sample bytes only.
    /// </summary>
    internal const int FramingBytesPerFrame = 16, FramingBytesPerSegment = 1024;

    /// <summary> The shortest lead that gets a filler sample (<c>BoxSplitter</c>: a millisecond; shorter moves into the first frame). </summary>
    internal const double FillerLeadSeconds = 0.001;

    /// <summary>
    ///     Peak and average bits per second of the copied video, from the keyframe index's byte offsets per plan segment —
    ///     an upper bound: MKV offsets are container bytes (every track); video-only offsets (MP4 sample tables, packet scans)
    ///     get the fMP4 framing added, and segment 0 its filler copy of the first keyframe when the video starts after it.
    ///     Without offsets: the file bitrate, with a 1.5× peak.
    /// </summary>
    internal static (long Peak, long Average) CopyBandwidth(SessionPlayback playback)
        => CopyBandwidth(playback.Plan!, playback.Index, playback.Source.Bitrate, playback.Source.FrameRate);

    /// <summary>
    ///     <see cref="CopyBandwidth(SessionPlayback)"/> of a copy <paramref name="plan"/> over <paramref name="index"/> — also
    ///     what a Direct Stream ladder's rungs are planned under before the playback exists.
    /// </summary>
    /// <param name="plan"> The copy plan. </param>
    /// <param name="index"> The keyframe index (byte offsets), if any. </param>
    /// <param name="sourceBitrate"> The file's bitrate (the fallback without offsets). </param>
    /// <param name="frameRate"> The video's frame rate (the framing of video-only offsets; 60 when unknown). </param>
    internal static (long Peak, long Average) CopyBandwidth(SegmentPlan plan, KeyframeIndex? index, long? sourceBitrate, double? frameRate)
    {
        var fallback = sourceBitrate ?? 8_000_000;
        if (index?.ByteOffsets is not { Length: > 0 } offsets || offsets.Length != index.Keyframes.Length || plan.Count == 0)
            return ((long)(fallback * 1.5), fallback);
        long Offset(int n)
        {
            if (n >= plan.Count) return index.EndByteOffset ?? -1;
            var at = Array.BinarySearch(index.Keyframes, KeyframeIndex.RoundMicroseconds(plan.KeyframeAt[n] + plan.Origin));
            if (at < 0) at = Math.Max(0, ~at - 1);
            return offsets[Math.Min(at, offsets.Length - 1)];
        }
        // Video-only offsets leave out the copied segments' fMP4 framing, so it is added here (without it a 119.88 fps title
        // is declared under its measured peak).
        var framed = index.ByteSpan == KeyframeByteSpan.Video;
        var fps = frameRate is > 1 and < 1000 ? frameRate.Value : 60;
        double peak = 0, totalBytes = 0;
        for (var n = 0; n < plan.Count; n++)
        {
            var start = Offset(n);
            var end   = Offset(n + 1);
            if (start < 0 || end <= start) continue;
            var bytes = end - start;
            if (framed) bytes += FramingBytesPerSegment + (long)Math.Ceiling(plan.DurationOf(n) * fps) * FramingBytesPerFrame;
            // Video that starts after segment 0 does (audio leading it by an encoder delay, an MP4 edit
            // list, a file starting late) gets its first keyframe repeated in front of it as segment 0's filler (BoxSplitter's
            // anchor). Count that sample once more — for a non-IDR first picture, which is stretched instead, this over-counts by
            // one keyframe, never under.
            if (framed && n == 0 && index.FirstKeyframeBytes is { } firstKeyframe && plan.KeyframeAt[0] - plan.Boundaries[0] >= FillerLeadSeconds)
                bytes += firstKeyframe + FramingBytesPerFrame;
            totalBytes += bytes;
            var duration = Math.Max(0.5, plan.DurationOf(n));
            peak = Math.Max(peak, bytes * 8 / duration);
        }
        if (peak <= 0) return ((long)(fallback * 1.5), fallback);
        var average = (long)(totalBytes * 8 / Math.Max(1, plan.Duration));
        return ((long)Math.Ceiling(peak), Math.Max(1, average));
    }

    /******************************************************************
     *  Views
     ******************************************************************/

    /// <summary>
    ///     Test seam: invoked first in <see cref="BuildView"/>; a throw stands for a view that cannot be built,
    ///     so the PATCH path that must then discard the new stream set and its lease can be exercised. Null in production.
    /// </summary>
    internal Action<SessionPlayback>? ViewFault { get; set; }

    /// <summary> Test seam: invoked as a create's decision is done, just before its timeline stamps it. Null in production. </summary>
    internal Action? DecisionFault { get; set; }

    /// <summary> Test hook: runs right after a progress report renewed the lease, before the answer is built. </summary>
    internal Action<PlaybackSession>? AfterLeaseRenewed { get; set; }

    /// <summary>
    ///     Test hook: runs as a progress report's request is stamped (<see cref="ProgressStartAttribute"/>),
    ///     before its body is read. Null in production.
    /// </summary>
    internal Action? ProgressStarted { get; set; }

    /// <summary> The contract session shape of <paramref name="playback"/>. </summary>
    /// <param name="session"> The session. </param>
    /// <param name="playback"> Its (current or new) playback. </param>
    /// <param name="startSeconds"> Where it starts. </param>
    /// <param name="next"> The next episode. </param>
    public SessionView BuildView(PlaybackSession session, SessionPlayback playback, double startSeconds, ItemSummaryView? next)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(playback);
        ViewFault?.Invoke(playback);
        var basePath = "/api/media/v1/playback/sessions/" + session.Id;
        var decision = playback.Decision;
        var source   = playback.Source;
        var hls      = playback.IsHls;

        IReadOnlyList<VariantView> variants = hls
            ? decision.Variants.Select(v => new VariantView(v.Id, v.Label, v.Height, v.Bitrate, v.Codec, v.Hdr, QualityOf(v))).ToList()
            : [OriginalVariant(source, playback.Profile)];
        var audio = source.Audio.Select(a => new AudioTrackView(
            a.Index, AudioLabel(a.Language, a.Title, a.Channels, a.Index), a.Language, PlaybackDecider.Normalize(a.Codec), a.Channels,
            a.Index == decision.SelectedAudioIndex,
            hls || (playback.Profile.AudioTrackSwitching && DirectPlaysAudio(playback.Profile, a.Codec)))).ToList();
        var labels = SubtitleLabels(playback.Subtitles);
        // An ASS/SSA track also offers its original script (its WebVTT stays the default) and says whether it is
        // styled once the server has extracted it.
        var subtitles = playback.Subtitles.Select((t, i) => new SubtitleTrackViewForSession(
            t.Id, labels[i], t.Language, t.Forced, t.ImageBased, t.Id == playback.SubtitleId,
            !t.ImageBased && VttService.IsConvertible(t) && SubtitleIdShape().IsMatch(t.Id) ? $"{basePath}/subtitles/{t.Id}.vtt" : null,
            VttService.IsAss(t) && SubtitleIdShape().IsMatch(t.Id) ? $"{basePath}/subtitles/{t.Id}.ass" : null,
            VttService.IsAss(t) && SubtitleIdShape().IsMatch(t.Id) ? _vtt.Styled(playback.File, t, playback.TimelineShift) : null,
            Codec: string.IsNullOrEmpty(t.Codec) ? null : t.Codec)).ToList();
        var chapters = Shifted(VersionViews.Chapters(playback.File), playback.TimelineShift);

        return new SessionView
        {
            SessionId            = session.Id,
            ItemId               = session.Item.Id,
            VersionId            = playback.File.Id,
            Method               = PlaybackNames.Method(playback.Method),
            PlaybackUrl          = basePath + (hls ? "/master.m3u8" : "/file"),
            MimeType             = hls ? PlaylistWriter.PlaylistMimeType : VideoContentType(playback.File),
            DurationSeconds      = Math.Round(playback.TimelineEnd, 3),
            StartPositionSeconds = Math.Round(startSeconds, 3),
            Variants             = variants,
            AudioTracks          = audio,
            SubtitleTracks       = subtitles,
            Chapters             = chapters,
            Markers              = Markers(chapters, playback.DetectedMarkers, playback.TimelineShift),
            // Whenever this version can have a set (video, a duration, a usable tone mapper for HDR); asking for it here
            // queues it at the Playing priority (off the request) — create and every PATCH build their view through this.
            TrickplayUrl         = _trickplay?.RequestForSession(playback) == true ? TrickplayPath(basePath) : null,
            SubtitleFontsUrl     = subtitles.Any(t => t.AssUrl != null) ? basePath + "/fonts" : null,
            Next                 = next,
            HeartbeatSeconds     = _manager.Options.HeartbeatSeconds,
            ExpiresAt            = session.ExpiresAt,
            LeaseSeconds         = (int)Math.Round(_manager.Options.Lease.TotalSeconds),
            ServerTime           = _manager.Now,
            Transcode            = playback.Method == PlaybackMethod.DirectPlay ? null : new TranscodeInfoView(decision.Reason, NodesOf(playback), playback.LimitedBy),
            FirstFrameSeconds    = Math.Round(Math.Max(0, (source.StartTimeSeconds is { } first && double.IsFinite(first) ? first : 0) - playback.TimelineShift), 3),
        };
    }

    /// <summary>
    ///     The quality class of a planned variant (contract <c>variants[].quality</c>): <c>original</c>, or 1080/720/480 — the class
    ///     of its size (<see cref="QualityClass"/>: the box it was fitted into).
    /// </summary>
    /// <param name="variant"> A planned variant. </param>
    internal static string QualityOf(PlannedVariant variant)
        => variant.IsOriginal || variant.Transcode is not { } rung
            ? "original"
            : QualityClass.Of(rung.Width, rung.Height).ToString(CultureInfo.InvariantCulture);

    private static VariantView OriginalVariant(PlaybackSource source, DeviceProfile profile)
    {
        // A direct-played Dolby Vision file reaches only a device that shows its profile as Dolby Vision (PlaybackDecider).
        var dolbyVision = source.Hdr == HdrFormat.DolbyVision && source.DolbyVisionProfile is { } dvProfile && profile.DolbyVisionProfiles.Contains(dvProfile);
        var hdr = dolbyVision ? "dolbyvision" : PlaybackDecider.RangeOf(source) switch
        {
            VideoRange.Pq  => source.Hdr == HdrFormat.Hdr10Plus ? "hdr10plus" : "hdr10",
            VideoRange.Hlg => "hlg",
            _              => null,
        };
        var label = "Original · " + PlaybackDecider.ResolutionLabel(source.DisplayWidth ?? 0, source.DisplayHeight ?? 0)
                    + (dolbyVision ? " Dolby Vision" : hdr == null ? "" : " " + hdr.ToUpperInvariant());
        return new VariantView(PlaybackDecider.OriginalVariantId, label, source.DisplayHeight ?? 0, source.Bitrate ?? 0, PlaybackDecider.Normalize(source.VideoCodec), hdr);
    }

    private static bool DirectPlaysAudio(DeviceProfile profile, string codec)
    {
        var name = PlaybackDecider.Normalize(codec);
        return (profile.ExactCodecs || !PlaybackDecider.NeverDirectPlayAudio.Contains(name)) && profile.DirectPlayAudioCodecs.Contains(name);
    }

    /// <summary> <c>English · 5.1</c> (the stream title when its language is unknown). </summary>
    internal static string AudioLabel(string? language, string? title, int channels, int index)
    {
        var name = PlaybackNames.LanguageName(language) ?? (string.IsNullOrWhiteSpace(title) ? null : title.Trim())
                   ?? "Track " + index.ToString(CultureInfo.InvariantCulture);
        return channels > 0 ? name + " · " + PlaybackNames.Layout(channels) : name;
    }

    /// <summary>
    ///     The labels of a session's subtitle tracks: by language (<see cref="SubtitleLabel"/>); tracks that read the same ("English",
    ///     "English") are told apart by their format — every member of such a clash, the clash read on the unsuffixed labels (so
    ///     none keeps the bare label beside "English · ASS") — and those that still read the same (two English
    ///     ASS tracks) by their own title ("English · ASS · Signs", "English · ASS · Full"; none when it is empty or just the language).
    /// </summary>
    /// <param name="tracks"> The tracks, in order. </param>
    internal static List<string> SubtitleLabels(IReadOnlyList<StoredSubtitleStream> tracks)
    {
        var bare = tracks.Select(SubtitleLabel).ToList();
        var labels = bare.Select((label, i) => !tracks[i].ImageBased && bare.Count(l => l == label) > 1 ? label + " · " + SubtitleFormat(tracks[i].Codec) : label).ToList();
        var formatted = labels.ToList();
        for (var i = 0; i < labels.Count; i++)
        {
            if (formatted.Count(l => l == formatted[i]) < 2 || string.IsNullOrWhiteSpace(tracks[i].Title)) continue;
            var title = tracks[i].Title!.Trim();
            if (!string.Equals(title, PlaybackNames.LanguageName(tracks[i].Language), StringComparison.OrdinalIgnoreCase)) labels[i] += " · " + title;
        }
        return labels;
    }

    private static string SubtitleLabel(StoredSubtitleStream track)
    {
        var name = PlaybackNames.LanguageName(track.Language) ?? (string.IsNullOrWhiteSpace(track.Title) ? null : track.Title.Trim()) ?? "Subtitles";
        if (track.Forced) name += " (Forced)";
        else if (track.HearingImpaired) name += " (SDH)";
        if (track.ImageBased)
            name += " (" + PlaybackDecider.ImageFormatOf(track.Codec) switch
            {
                BurnInFormat.Pgs    => "PGS",
                BurnInFormat.VobSub => "VobSub",
                BurnInFormat.Dvb    => "DVB",
                _                   => track.Codec.ToUpperInvariant(),
            } + ")";
        return name;
    }

    private static string SubtitleFormat(string codec) => (codec ?? "").ToLowerInvariant() switch
    {
        "subrip" or "srt"   => "SRT",
        "ass" or "ssa"      => "ASS",
        "webvtt" or "vtt"   => "WebVTT",
        "mov_text"          => "MP4 text",
        var other           => other.ToUpperInvariant(),
    };

    /// <summary> The video MIME type of a Direct Play file from its probed container. </summary>
    /// <param name="file"> The file. </param>
    public static string VideoContentType(LibraryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var container = (file.Container ?? "").ToLowerInvariant();
        var extension = Path.GetExtension(file.Path).ToLowerInvariant();
        if (container.Contains("webm") || extension == ".webm") return "video/webm";
        if (container.Contains("matroska") || extension == ".mkv") return "video/x-matroska";
        if (container == "mov" || extension == ".mov") return "video/quicktime";
        return "video/mp4";
    }

    /// <summary>
    ///     A playback's markers, from its chapter titles and what was detected in its season (<c>MarkerAnalyzer</c>):
    ///     <list type="bullet">
    ///         <item>Intro: a chapter titled <c>Opening</c> or <c>OP</c>; else the detected intro (two episodes agreeing on
    ///               the theme beat a chapter title: releases name cold opens and cast credits <c>Intro</c>); else a chapter
    ///               titled <c>Intro</c>.</item>
    ///         <item>Credits: a chapter titled <c>Credits</c>, <c>End Credits</c>, <c>Ending</c> or <c>ED</c>; else the
    ///               detected credits.</item>
    ///     </list>
    ///     Title matching is anchored at the start, so "Bed" or "Shopping" never match.
    /// </summary>
    /// <param name="chapters"> The version's chapters, on the playback's timeline. </param>
    /// <param name="detected"> The detected markers (source timestamps), if any. </param>
    /// <param name="shift"> The playback's timeline shift (source PTS of its time 0). </param>
    public static MarkersView Markers(IReadOnlyList<ChapterView> chapters, DetectedMarkers? detected = null, double shift = 0)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        double? On(double? seconds) => seconds is { } s ? Math.Max(0, s - shift) : null;
        var opening = chapters.FirstOrDefault(c => ChapterMarkers.IsOpening(c.Title));
        var titled  = chapters.FirstOrDefault(c => ChapterMarkers.IsIntro(c.Title));
        var credits = chapters.FirstOrDefault(c => ChapterMarkers.IsCredits(c.Title));
        var (introStart, introEnd) = opening is not null ? (opening.StartSeconds, opening.EndSeconds)
            : detected is { IntroStart: { } start, IntroEnd: { } end } ? (On(start), On(end))
            : (titled?.StartSeconds, titled?.EndSeconds);
        return new MarkersView(introStart, introEnd, credits?.StartSeconds ?? On(detected?.CreditsStart));
    }

    /// <summary>
    ///     The episode after this one in its show's order (regular episodes, or specials for a special); for a
    ///     multi-episode file, the one after the last episode it covers.
    /// </summary>
    private static async Task<ItemSummaryView?> NextEpisodeAsync(MediaServerDbContext db, PlayerPrincipal principal, int episodeId, int? showId, int? season,
                                                                 int fileId, CancellationToken cancellationToken)
    {
        if (showId is not { } show) return null;
        var special  = (season ?? 0) == 0;
        var siblings = await PlayerPolicy.Items(db, principal)
            .Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == show && (special ? (e.ParentIndex ?? 0) == 0 : e.ParentIndex > 0))
            .Select(e => new EpisodeFacts(e.Id, show, e.ParentIndex ?? 0, e.Index, e.SortTitle, e.IsAvailable, e.DefaultFileId, false, 0, null, null))
            .ToListAsync(cancellationToken);
        var ordered = NextUpResolver.InOrder(siblings);
        var covered = await db.CatalogItemFiles.AsNoTracking().Where(l => l.LibraryFileId == fileId).Select(l => l.CatalogItemId).ToListAsync(cancellationToken);
        var last = ordered.FindLastIndex(e => e.Id == episodeId || covered.Contains(e.Id));
        if (last < 0 || last + 1 >= ordered.Count) return null;
        return (await ItemSummaries.LoadAsync(db, principal, [ordered[last + 1].Id], cancellationToken)).FirstOrDefault();
    }

    /******************************************************************
     *  Lists
     ******************************************************************/

    /// <summary> <c>/me/sessions</c> entries of a profile (also <c>stream_limit.activeSessions</c>). </summary>
    /// <param name="principal"> The profile. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public async Task<List<ActiveSessionView>> ActiveAsync(PlayerPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var sessions = _manager.SessionsOf(principal.UserId);
        if (sessions.Count == 0) return [];
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var summaries = (await ItemSummaries.LoadAsync(db, principal, sessions.Select(s => s.Item.Id).Distinct().ToList(), cancellationToken))
                        .ToDictionary(s => s.Id);
        return sessions.Select(s => new ActiveSessionView
        {
            SessionId  = s.Id,
            DeviceName = s.DeviceName,
            Item       = summaries.GetValueOrDefault(s.Item.Id),
            StartedAt  = s.StartedAt,
            Method     = PlaybackNames.Method(s.Playback.Method),
        }).ToList();
    }

    private async Task<IActionResult> StreamLimitAsync(PlayerPrincipal principal, CancellationToken cancellationToken)
    {
        var active = await ActiveAsync(principal, cancellationToken);
        var limit  = active.Count;
        return MediaApiError.Result(StatusCodes.Status429TooManyRequests, MediaApiErrorCodes.StreamLimit,
            $"This profile is already playing on {limit} device{(limit == 1 ? "" : "s")}. Stop one of them to watch here.",
            extra: new Dictionary<string, object?> { ["activeSessions"] = JsonSerializer.SerializeToElement(active, PlayerJson.Options) });
    }

    /******************************************************************
     *  Timeline helpers
     ******************************************************************/

    /// <summary>
    ///     The session's <c>trickplayUrl</c>: the manifest route, with no query — the version, method and timeline shift never
    ///     ride in one, as SnacksPlayer's shell, whose route declares no query, refuses such a URL (no seek thumbnails). The
    ///     manifest is <c>no-store</c> and always the session's current playback; a client re-reads it when <c>versionId</c>,
    ///     <c>method</c> or <c>playbackUrl</c> changes, as SnacksPlayer does.
    /// </summary>
    internal static string TrickplayPath(string basePath) => basePath + "/trickplay.json";

    /// <summary> Copy segments longer than this (seconds) are not Direct Streamed: the file is transcoded on a fixed plan. </summary>
    internal const double MaxCopySegmentSeconds = 20;

    /// <summary> Copy segments larger than this (bytes, from the keyframe index) are not Direct Streamed either. </summary>
    internal const long MaxCopySegmentBytes = 96L << 20;

    /// <summary>
    ///     A playback's store offset (what a position minus gives the stored, container-start based resume point) and the
    ///     end of its timeline, for a playback whose time 0 is source PTS <paramref name="shift"/>.
    /// </summary>
    internal static (double StoreOffset, double TimelineEnd) Offsets(PlaybackSource source, double shift)
    {
        var start = source.StartTimeSeconds is { } s && double.IsFinite(s) ? s : 0;
        return (start - shift, source.TimelineEnd - shift);
    }

    /// <summary> Chapters moved onto a playback's timeline (source PTS − <paramref name="shift"/>). </summary>
    internal static IReadOnlyList<ChapterView> Shifted(IReadOnlyList<ChapterView> chapters, double shift)
        => shift == 0 ? chapters : chapters.Select(c => c with { StartSeconds = Math.Max(0, c.StartSeconds - shift), EndSeconds = Math.Max(0, c.EndSeconds - shift) }).ToList();

    /// <summary>
    ///     Whether a plan's copy segments (the spans between chunk starts) are too long or too large to copy: keyframes
    ///     minutes apart would make one segment of minutes (or hundreds of MB) that the player's buffer cannot take.
    /// </summary>
    internal static bool TooLongToCopy(SegmentPlan plan, KeyframeIndex index) => CopyLimit(plan, index).Refusal != CopyRefusal.None;

    /// <summary>
    ///     Which limit a plan's copy segments break, and by how much — the longest span between two
    ///     keyframes inside the file (<see cref="CopyRefusal.KeyframesTooFarApart"/>, seconds), else the last span, from the last
    ///     keyframe to the end of the timeline (<see cref="CopyRefusal.EndsFarPastLastKeyframe"/>, seconds: a last GOP that long,
    ///     or audio running on after the video — one plan serves every rendition, so the last video segment spans the audio's
    ///     tail too), else the largest span in bytes (<see cref="CopyRefusal.SegmentTooLarge"/>); <see cref="CopyRefusal.None"/>
    ///     when every span fits.
    /// </summary>
    internal static (CopyRefusal Refusal, double Amount) CopyLimit(SegmentPlan plan, KeyframeIndex index)
    {
        var starts = Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).ToList();
        long Offset(int n)
        {
            if (index.ByteOffsets is not { } offsets || offsets.Length != index.Keyframes.Length) return -1;
            if (n >= plan.Count) return index.EndByteOffset ?? -1;
            var at = Array.BinarySearch(index.Keyframes, KeyframeIndex.RoundMicroseconds(plan.KeyframeAt[n] + plan.Origin));
            if (at < 0) at = Math.Max(0, ~at - 1);
            return offsets[Math.Min(at, offsets.Length - 1)];
        }
        double inner = 0, last = 0, bytes = 0;
        for (var i = 0; i < starts.Count; i++)
        {
            var from = starts[i];
            var to   = i + 1 < starts.Count ? starts[i + 1] : plan.Count;
            var end  = to < plan.Count ? plan.Boundaries[to] : plan.Duration;
            var span = end - plan.Boundaries[from];
            if (span > MaxCopySegmentSeconds)
            {
                if (to < plan.Count) inner = Math.Max(inner, span);
                else last = span;
            }
            var bytesFrom = Offset(from);
            var bytesTo   = Offset(to);
            if (bytesFrom >= 0 && bytesTo > bytesFrom && bytesTo - bytesFrom > MaxCopySegmentBytes) bytes = Math.Max(bytes, bytesTo - bytesFrom);
        }
        if (inner > 0) return (CopyRefusal.KeyframesTooFarApart, inner);
        if (last > 0) return (CopyRefusal.EndsFarPastLastKeyframe, last);
        return bytes > 0 ? (CopyRefusal.SegmentTooLarge, bytes) : (CopyRefusal.None, 0);
    }

    /// <summary>
    ///     <c>503 capacity</c> when the file on disk is not the version its row describes (replaced in place — same name —
    ///     before the library noticed): its plan, keyframe index and cache keys would mix the two. The library is asked to
    ///     re-read the folder; the player retries after <c>Retry-After</c>.
    /// </summary>
    private async Task<IActionResult?> ChangedOnDiskAsync(LibraryFile file, CancellationToken cancellationToken)
    {
        var changed = LocalChunkExecutor.SourceDiffers(new PlaybackInput(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path));
        if (changed == null) return null;
        _logger.LogInformation("Playback of file {FileId} deferred: {Reason}; the library re-reads its folder", file.Id, changed);
        _keyframes.Invalidate(file.Id);
        if (_scans != null && !string.IsNullOrEmpty(file.Directory))
        {
            try
            {
                await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
                var libraries = await db.LibraryFileMembers.AsNoTracking().Where(m => m.LibraryFileId == file.Id).Select(m => m.LibraryId).ToListAsync(cancellationToken);
                foreach (var library in libraries) _scans.RequestFolderRescan(library, file.Directory, TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Requesting a rescan of file {FileId} failed", file.Id);
            }
        }
        // The folder re-read starts at once and takes about a second for one changed file; a short Retry-After lets the
        // player's create succeed right after it (a long one, such as 15 s, keeps the player waiting long after the re-read finished).
        return Capacity("This file changed on disk and is being read again. Try again in a moment.", ChangedOnDiskRetryAfterSeconds);
    }

    /// <summary> <c>Retry-After</c> (seconds) of the <c>503 capacity</c> for a file found changed on disk at create or PATCH. </summary>
    internal const int ChangedOnDiskRetryAfterSeconds = 2;

    /// <summary> <c>429 too_many_attempts</c> + <c>Retry-After</c> for a profile creating or changing sessions too fast. </summary>
    private static IActionResult TooManyRequests(TimeSpan wait)
        => MediaApiError.Result(StatusCodes.Status429TooManyRequests, MediaApiErrorCodes.TooManyAttempts,
                                "Playback is being started or changed too often. Wait a moment.", Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)));

    /******************************************************************
     *  Errors
     ******************************************************************/

    /// <summary> <c>409 media_unavailable</c>. </summary>
    public static IActionResult Unavailable()
        => MediaApiError.Result(StatusCodes.Status409Conflict, MediaApiErrorCodes.MediaUnavailable, "The file for this title is missing or offline.");

    /// <summary>
    ///     <c>410 session_expired</c>, with the end <c>reason</c> when it is known (backward-compatible):
    ///     <c>deleted</c> | <c>expired</c> | <c>revoked</c> | <c>source_changed</c> | <c>admin</c> | <c>disabled</c> | <c>shutdown</c>
    ///     (<c>session.ended</c>'s names), so a player tells "stopped elsewhere" from "timed out".
    /// </summary>
    /// <param name="reason"> Why the session ended, if known. </param>
    /// <param name="tokenRevoked"> <c>tokenRevoked</c> (additive), when the end says it (<c>access</c>, <c>revoked</c>). </param>
    /// <param name="pinRequired"> <c>pinRequired</c> (additive), beside <c>tokenRevoked: true</c> when the end knows it. </param>
    /// <param name="signedOut">
    ///     <c>signedOut</c> (additive; <c>device</c> / <c>profile</c>), beside <c>tokenRevoked: true</c> when the end
    ///     left the device unable to mint a token for the profile (then never <c>pinRequired</c>).
    /// </param>
    /// <remarks>
    ///     <c>tokenRevoked</c> answers for the token the request carries — <c>true</c> only while that token is no
    ///     longer valid (a request made with the token the end revoked: held or in flight when it ended, or sent before the client signed in
    ///     again); a request whose token is valid now (minted after the end, or never revoked) is told <c>false</c>, so a client that already
    ///     signed in again recreates at once instead of signing in a second time. Decided when the answer is written
    ///     (<see cref="SessionExpiredResult"/>).
    /// </remarks>
    public static IActionResult SessionExpired(PlaybackEndReason? reason = null, bool? tokenRevoked = null, bool? pinRequired = null, string? signedOut = null)
        => new SessionExpiredResult(reason, tokenRevoked, pinRequired, signedOut);

    /// <summary> <c>410 session_expired</c> for <paramref name="session"/>, naming why it ended (and whether its token went with it). </summary>
    /// <param name="session"> An ended session. </param>
    public static IActionResult SessionExpired(PlaybackSession session)
        => SessionExpired(session?.EndReason, session?.EndTokenRevoked, session?.EndPinRequired, session?.EndSignedOut);

    /// <summary> <c>410 session_expired</c> for an ended session record, naming why it ended (and whether its token went with it). </summary>
    /// <param name="ended"> The record of an ended session. </param>
    public static IActionResult SessionExpired(EndedPlaybackSession ended) => SessionExpired(ended?.Reason, ended?.TokenRevoked, ended?.PinRequired, ended?.SignedOut);

    /// <summary>
    ///     The <c>410 session_expired</c> envelope, its <c>tokenRevoked</c> answered for the requesting token when it is written: an
    ///     end that revoked a token says <c>true</c> only while the request's bearer is invalid in the database
    ///     (<see cref="PlayerAuthenticator.IsValidNowAsync"/>); a bearer valid now gets <c>false</c> (and no <c>pinRequired</c>) —
    ///     the end's own value, said to every request, would send a client that already signed in again through a second sign-in.
    ///     <para><c>signedOut</c> goes with <c>tokenRevoked: true</c> as <c>pinRequired</c> does (a valid bearer means a signed-in
    ///     device: neither is said). A request whose client went away while the bearer was read is not answered and nothing is
    ///     logged (that read's <see cref="OperationCanceledException"/> never escapes the result).</para>
    /// </summary>
    internal sealed class SessionExpiredResult(PlaybackEndReason? reason, bool? tokenRevoked, bool? pinRequired, string? signedOut = null) : IActionResult
    {
        /// <summary> Why the session ended. </summary>
        public PlaybackEndReason? Reason => reason;

        /// <inheritdoc/>
        public async Task ExecuteResultAsync(ActionContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            Dictionary<string, object?>? extra = null;
            if (reason is { } why)
            {
                extra = new Dictionary<string, object?> { ["reason"] = PlaybackSessionManager.ReasonName(why) };
                var revoked = tokenRevoked;
                if (revoked == true)
                {
                    bool valid;
                    try
                    {
                        valid = await RequestTokenValidAsync(context.HttpContext);
                    }
                    catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
                    {
                        // The client went away (a held request it gave up on): nobody to answer.
                        return;
                    }
                    if (valid) revoked = false;
                }
                if (revoked is { } said)
                {
                    extra["tokenRevoked"] = said;
                    if (said && signedOut is { } gone) extra["signedOut"] = gone;
                    else if (said && pinRequired is { } pin) extra["pinRequired"] = pin;
                }
            }
            await MediaApiError.Result(StatusCodes.Status410Gone, MediaApiErrorCodes.SessionExpired, "This playback session has ended. Start playback again.", extra: extra)
                               .ExecuteResultAsync(context);
        }

        /// <summary> Whether the request's bearer is a valid access token now (false when it cannot be told: the end's own word stands). </summary>
        private static async Task<bool> RequestTokenValidAsync(HttpContext http)
        {
            if (http.RequestServices.GetService(typeof(PlayerAuthenticator)) is not PlayerAuthenticator authenticator) return false;
            try
            {
                return await authenticator.IsValidNowAsync(PlayerTokenFormat.ReadBearer(http), http.RequestAborted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false;
            }
        }
    }

    /// <summary>
    ///     <c>503 capacity</c> + <c>Retry-After</c>, with — backward-compatible — the additive <c>reason</c>
    ///     when it is known: <see cref="CapacityReasons.Busy"/> or <see cref="CapacityReasons.NoEncoder"/>.
    /// </summary>
    /// <param name="message"> Why. </param>
    /// <param name="retryAfterSeconds"> When to retry. </param>
    /// <param name="reason"> The cause's code, if known. </param>
    public static IActionResult Capacity(string message, int retryAfterSeconds, string? reason = null)
        => MediaApiError.Result(StatusCodes.Status503ServiceUnavailable, MediaApiErrorCodes.Capacity, message, Math.Max(1, retryAfterSeconds),
                                reason == null ? null : new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary> <c>422</c> with the decider's reason as the code. </summary>
    private static IActionResult Unplayable(string reason) => MediaApiError.Result(StatusCodes.Status422UnprocessableEntity, reason, reason switch
    {
        UnplayableReasons.DolbyVisionProfile5   => "This version uses Dolby Vision profile 5, which this server cannot convert for this device.",
        UnplayableReasons.HdrToneMapUnavailable => "This HDR version needs tone mapping for this display, and this server's FFmpeg cannot tone-map.",
        UnplayableReasons.TranscodeUnavailable  => "This version needs a transcode, and this server has no H.264 encoder.",
        UnplayableReasons.NoVideo               => "This version has no playable video stream.",
        UnplayableReasons.SubtitleBurnInUnavailable => "This image subtitle cannot be burned in on this server; choose a text subtitle or none.",
        UnplayableReasons.DurationUnsupported   => "This version's duration is longer than this server can stream; its file may report a wrong one.",
        _                                       => "This version cannot play on this device.",
    });

    /// <summary> A prepared decision (or the error that stops it), with its admission reservation. </summary>
    private sealed record Prepared(PlaybackDecision? Decision, PlaybackOptions? Options, SegmentPlan? Plan, KeyframeIndex? Index, IActionResult? Failure = null,
                                   IDisposable? Reservation = null, string? LimitedBy = null)
    {
        public Prepared(IActionResult failure) : this(null, null, null, null, failure) { }

        /// <summary> The source clamped to its keyframe index, when its duration was not believed; the caller plays it. </summary>
        public PlaybackSource? Clamped { get; init; }

        /// <summary> Refused because no producer online burns the chosen image subtitle in. </summary>
        public bool BurnInUnplaceable { get; init; }
    }
}
