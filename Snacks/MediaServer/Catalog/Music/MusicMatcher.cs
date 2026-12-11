using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Catalog.Music;

/// <summary> Timings and limits of <see cref="MusicMatcher"/> and <see cref="MusicMatchWorker"/>. </summary>
public sealed class MusicMatcherOptions
{
    /// <summary> Albums and artists per pass (8); MusicBrainz's one request a second bounds the throughput anyway. </summary>
    public int BatchSize { get; set; } = 8;

    /// <summary> First pass after the media server starts (20 s, after the first scan's batches and the TMDB matcher). </summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary> Idle re-check interval (1 min): new music, due refreshes and expired backoffs. </summary>
    public TimeSpan IdleTick { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary> Wait after a library change before the next pass (3 s). </summary>
    public TimeSpan WakeDebounce { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary> Refresh interval of matched artists and albums (90 days; MusicBrainz asks clients not to poll). </summary>
    public TimeSpan Refresh { get; set; } = TimeSpan.FromDays(90);

    /// <summary> Retry of an item one of whose optional sources (pictures, biography) was briefly unavailable (6 h). </summary>
    public TimeSpan PartialRetry { get; set; } = TimeSpan.FromHours(6);

    /// <summary> First wait after MusicBrainz was unavailable (30 s; doubles per consecutive failure). </summary>
    public TimeSpan TransientBase { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Longest wait after consecutive failures (15 min). </summary>
    public TimeSpan TransientMax { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary> Genres kept per artist or album (3). </summary>
    public int GenreCount { get; set; } = 3;

    /// <summary>
    ///     Whether Commons photos whose licence requires a credit (CC BY, CC BY-SA) may become artist photos. Off until the
    ///     players show <c>credits</c> next to the photo: only photos that need no credit (CC0, public domain) are taken.
    /// </summary>
    public bool CommonsPhotosNeedingCredit { get; set; }
}

/// <summary> Why a music pass ended. </summary>
public enum MusicPassStop
{
    /// <summary> More work may be due: run again. </summary>
    Continue,

    /// <summary> Nothing due. </summary>
    Idle,

    /// <summary> Online music metadata is off (setting, or demo mode). </summary>
    Off,

    /// <summary> MusicBrainz is unavailable for now: wait <see cref="MusicPassResult.RetryAfter"/>. </summary>
    Transient,
}

/// <summary> The outcome of one pass. </summary>
public sealed record MusicPassResult(MusicPassStop Stop, int Processed, int Written, TimeSpan? RetryAfter, string? Message)
{
    /// <summary> Nothing was due. </summary>
    public static MusicPassResult Idle { get; } = new(MusicPassStop.Idle, 0, 0, null, null);

    /// <summary> Online music metadata is off. </summary>
    public static MusicPassResult Off { get; } = new(MusicPassStop.Off, 0, 0, null, null);
}

/// <summary>
///     Online music metadata: matches albums and artists with MusicBrainz and fetches what the files lack.
///     <list type="bullet">
///         <item><b>Albums</b> (before their artists): the release group from the tags, else from the tagged release, else a
///         conservative search (unique exact title and artist, year within one; ambiguity is never guessed). Writes genres
///         when the tags have none, the year when missing, and a cover from the Cover Art Archive (then fanart.tv) only
///         while the album has no cover from its files. The release group's artist id is kept on an untagged album artist
///         of the same name, so its own match needs no search.</item>
///         <item><b>Artists</b>: the tagged or corroborated MBID, else a unique exact name search, else the MusicBrainz id
///         TheAudioDB names for its one artist of exactly that name (as Jellyfin finds artists). Writes genres (the sort
///         title stays the name as shown: Bob Dylan sorts under B), a biography from Wikipedia (metadata language, else English, with its credit), a photo from
///         fanart.tv, else TheAudioDB, else Wikimedia Commons (only licences that need no credit unless
///         <see cref="MusicMatcherOptions.CommonsPhotosNeedingCredit"/>), and a background and logo from fanart.tv, else
///         TheAudioDB. TheAudioDB is asked with its free key, or the user's own (Settings → Connections), within its 30
///         requests a minute (<see cref="MusicBucket.AudioDb"/>). Artists without a photo looked up before a source was added
///         are looked up again once (<see cref="PhotoSources"/>).</item>
///         <item><b>Never</b> renames anything (names come from the tags), never re-keys or merges (the MBID found goes to
///         <see cref="CatalogItem.MusicBrainzMatchId"/>), never touches a locked item, never replaces local art, and never
///         calls a source while holding <see cref="LibraryMutationGate"/>. Music stays <see cref="MatchState.Local"/>: names
///         keep following the tags.</item>
///         <item><b>Off</b> while the media server's <see cref="MediaServerSettings.FetchMusicMetadata"/> is off or demo mode
///         is on: no request is made at all.</item>
///     </list>
/// </summary>
public sealed class MusicMatcher
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly LibraryChangeNotifier _notifier;
    private readonly MusicSources _sources;
    private readonly IArtworkStore _store;
    private readonly MusicCoverService _covers;
    private readonly MediaServerSettingsStore _settings;
    private readonly ICatalogIntegrations _integrations;
    private readonly CatalogMatchingOptions _matching;
    private readonly MusicMatcherOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _passLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private int _consecutiveTransient;
    private int _fanartWarned;
    private int _audioDbWarned;
    /// <summary> Whether this process already scheduled the artists looked up before the current photo sources. </summary>
    private bool _photoSourcesChecked;

    /// <summary>
    ///     The artist photo sources a lookup asks, stamped on each artist (<see cref="ArtworkMeta.PhotoSources"/>):
    ///     2 = fanart.tv, TheAudioDB and Wikimedia Commons. Raise it when a source is added: every artist without a photo
    ///     whose stamp is lower is looked up again once.
    /// </summary>
    internal const int PhotoSources = 2;
    /// <summary> The Wikipedia language the last pass ran with (<see langword="null"/>: none yet in this process). </summary>
    private string? _language;

    /// <summary> Creates the matcher. </summary>
    public MusicMatcher(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, LibraryChangeNotifier notifier, MusicSources sources,
                        IArtworkStore store, MusicCoverService covers, MediaServerSettingsStore settings, ICatalogIntegrations integrations,
                        CatalogMatchingOptions matching, MusicMatcherOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(covers);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(integrations);
        ArgumentNullException.ThrowIfNull(matching);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _contextFactory = contextFactory;
        _gate           = gate;
        _notifier       = notifier;
        _sources        = sources;
        _store          = store;
        _covers         = covers;
        _settings       = settings;
        _integrations   = integrations;
        _matching       = matching;
        _options        = options;
        _time           = time;
        // Turning the setting on (or changing the metadata language) queues work at once.
        _settings.Saved += Wake;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary> Whether online music metadata may be fetched now. </summary>
    public bool IsOn => _settings.Current.FetchMusicMetadata && !DemoMode.IsEnabled && _sources.CanSend;

    /// <summary> Asks the worker to look for work soon. </summary>
    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    /// <summary> Waits up to <paramref name="timeout"/> for <see cref="Wake"/>; <see langword="true"/> when woken. </summary>
    internal Task<bool> WaitForWakeAsync(TimeSpan timeout, CancellationToken cancellationToken) => _wake.WaitAsync(timeout, cancellationToken);

    /******************************************************************
     *  Passes
     ******************************************************************/

    /// <summary> One pass: select due albums and artists, fetch them one by one (no gate), write them in one gated transaction. </summary>
    /// <param name="cancellationToken"> Canceled when the media server is disabled or the host stops. </param>
    public async Task<MusicPassResult> RunPassAsync(CancellationToken cancellationToken)
    {
        if (!IsOn) return MusicPassResult.Off;
        await _passLock.WaitAsync(cancellationToken);
        try
        {
            if (!IsOn) return MusicPassResult.Off;
            await ApplyLanguageChangeAsync(cancellationToken);
            await ApplyPhotoSourcesAsync(cancellationToken);
            var work = await SelectAsync(Now, cancellationToken);
            if (work.Count == 0) return MusicPassResult.Idle;

            var outcomes = new List<Outcome>(work.Count);
            Outcome.Transient? transient = null;
            foreach (var item in work)
            {
                var outcome = await ResolveAsync(item, cancellationToken);
                outcomes.Add(outcome);
                if (outcome is Outcome.Transient stop)
                {
                    transient = stop;
                    break;
                }
            }

            var delay = transient != null ? NextTransientDelay(transient.RetryAfter) : (TimeSpan?)null;
            if (transient == null) _consecutiveTransient = 0;
            var (written, coverArtists) = await ApplyAsync(outcomes, delay ?? _options.TransientBase, cancellationToken);
            if (coverArtists.Count > 0) await _covers.RefreshArtistsAsync(coverArtists, cancellationToken);
            if (written > 0) Log.Information("Media server: music info fetched for {Count} albums and artists", written);

            return transient != null
                ? new MusicPassResult(MusicPassStop.Transient, outcomes.Count, written, delay, transient.Message)
                : new MusicPassResult(MusicPassStop.Continue, outcomes.Count, written, null, null);
        }
        finally
        {
            _passLock.Release();
        }
    }

    /// <summary>
    ///     A metadata language changed while this process runs: every looked-at, unlocked artist becomes due, so its
    ///     biography is fetched again in the new language (a change made while the server was off waits for the regular
    ///     refresh). The first pass only records the language.
    /// </summary>
    private async Task ApplyLanguageChangeAsync(CancellationToken cancellationToken)
    {
        var language = MusicSources.WikipediaLanguage(_settings.Current.EffectiveMetadataLanguage);
        var previous = _language;
        _language = language;
        if (previous == null || previous == language) return;
        var now = Now;
        int scheduled;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            scheduled = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Artist && i.MetadataRefreshedAt != null && !i.MatchLocked)
                                .ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, (DateTime?)now), cancellationToken);
        }
        if (scheduled > 0) Log.Information("Media server: {Count} artist biographies are fetched again in the language {Language}", scheduled, language);
    }

    /// <summary>
    ///     Once per process: every artist looked up before the current photo sources (<see cref="PhotoSources"/>) is stamped
    ///     with them, and the ones without a photo, matched or not, are looked up again now. Locked artists, Various Artists
    ///     and artists never looked up (they are due anyway) are left alone.
    /// </summary>
    /// <summary> As after a restart: the next pass checks the artists' photo-source stamps again (<see cref="ApplyPhotoSourcesAsync"/>). </summary>
    internal void RestartedForTests() => _photoSourcesChecked = false;

    private async Task ApplyPhotoSourcesAsync(CancellationToken cancellationToken)
    {
        if (_photoSourcesChecked) return;
        _photoSourcesChecked = true;
        var now = Now;
        var scheduled = 0;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var artists = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Artist && !i.MatchLocked && i.IdentityKey != IdentityKeys.VariousArtists
                                                           && (i.MetadataRefreshedAt != null || i.MatchAttempts > 0))
                                  .ToListAsync(cancellationToken);
            foreach (var row in artists)
            {
                var meta = ArtworkMeta.Parse(row.ArtworkMetaJson);
                if (meta.PhotoSources >= PhotoSources) continue;
                row.ArtworkMetaJson = (meta with { PhotoSources = PhotoSources }).ToJson();
                if (meta.PosterOnline) continue;
                row.NextMatchAttemptAt = now;
                scheduled++;
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        if (scheduled > 0) Log.Information("Media server: {Count} artists without a photo are looked up again (TheAudioDB was added)", scheduled);
    }

    private TimeSpan NextTransientDelay(TimeSpan? retryAfter)
    {
        var count = Interlocked.Increment(ref _consecutiveTransient);
        var backoff = TimeSpan.FromTicks(_options.TransientBase.Ticks * (1L << Math.Clamp(count - 1, 0, 6)));
        var delay = new[] { backoff, retryAfter ?? TimeSpan.Zero }.Max();
        return delay > _options.TransientMax ? _options.TransientMax : delay;
    }

    /******************************************************************
     *  Administrator actions (Catalog & matching)
     ******************************************************************/

    /// <summary> A Fix-match candidate. </summary>
    /// <param name="MusicBrainzId"> Artist MBID, or the album's release-group MBID. </param>
    /// <param name="Kind"> <c>artist</c> or <c>album</c>. </param>
    /// <param name="Title"> Name or title. </param>
    /// <param name="Year"> First release year (album) or the year the artist began. </param>
    /// <param name="Type"> Album / Single / EP (+ Compilation, Live …), or Person / Group … </param>
    /// <param name="Disambiguation"> MusicBrainz's comment telling namesakes apart. </param>
    /// <param name="Country"> Artists: ISO country code. </param>
    /// <param name="Artist"> Albums: the artist credit. </param>
    public sealed record Candidate(string MusicBrainzId, string Kind, string Title, int? Year, string? Type, string? Disambiguation, string? Country, string? Artist);

    /// <summary>
    ///     The Fix-match picker's search: MusicBrainz artists, or release groups (with the album artist when given), in
    ///     MusicBrainz's order with exact year matches first. Ahead of the background work in MusicBrainz's queue.
    /// </summary>
    public async Task<(IReadOnlyList<Candidate> Results, string? Error)> SearchAsync(CatalogItemType type, string query, string? artist, int? year,
                                                                                   CancellationToken cancellationToken)
    {
        if (!IsOn) return ([], OffMessage);
        using var _ = _sources.Interactive();
        try
        {
            if (type == CatalogItemType.Artist)
                return ((await _sources.FindArtistsAsync(query, cancellationToken))
                        .Select(h => new Candidate(h.Id, "artist", h.Name, h.Year, h.Type, h.Disambiguation, h.Country, null))
                        .OrderBy(c => year != null && c.Year != year).ToList(), null);
            return ((await _sources.FindReleaseGroupsAsync(query, artist, cancellationToken))
                    .Select(g => new Candidate(g.Id, "album", g.Title, g.Year,
                                               string.Join(" + ", new[] { g.PrimaryType }.Concat(g.SecondaryTypes ?? []).Where(t => !string.IsNullOrEmpty(t))) is { Length: > 0 } kinds ? kinds : null,
                                               g.Disambiguation, null, g.ArtistName))
                    .OrderBy(c => year != null && c.Year != year).ToList(), null);
        }
        catch (MetadataProviderException ex)
        {
            return ([], ex.Message);
        }
    }

    /// <summary>
    ///     Fix match: fetches the chosen artist or album (a release group, or a release of one) now and writes it as the
    ///     administrator's match: manual and locked, so the worker never changes it. Local art and the tag names stay.
    /// </summary>
    public async Task<CatalogActionResult> FixMatchAsync(int itemId, string musicBrainzId, CancellationToken cancellationToken)
    {
        if (ParseMbid(musicBrainzId) is not { } mbid) return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Enter a MusicBrainz id or link.");
        if (await ReadMusicItemAsync(itemId, cancellationToken) is not { } item)
            return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");
        if (item.Type is not (CatalogItemType.Artist or CatalogItemType.Album))
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Only artists and albums are matched with MusicBrainz.");
        if (!IsOn) return CatalogActionResult.Fail(CatalogActionError.BadRequest, OffMessage);

        var outcome = await RunAdminAsync(await WorkForAsync(item, cancellationToken) with { Forced = mbid, Bypass = true }, Writer.Fix, cancellationToken);
        return outcome switch
        {
            Outcome.Transient transient => Busy(transient),
            Outcome.NotMatched missed   => CatalogActionResult.Fail(missed.Issue == MatchIssue.Gone ? CatalogActionError.NotFound : CatalogActionError.BadRequest, missed.Note),
            Outcome.Album album         => CatalogActionResult.Ok(itemId, $"Matched to the MusicBrainz album {album.Group.Title}{(album.Group.Year is { } y ? $" ({y})" : "")}."),
            Outcome.Artist artist       => CatalogActionResult.Ok(itemId, $"Matched to the MusicBrainz artist {artist.Info.Name}."),
            _                           => CatalogActionResult.Ok(itemId, "Nothing to match."),
        };
    }

    /// <summary>
    ///     Refresh: fetches an artist's or album's music info and art again now, past cached answers. A fixed match is
    ///     re-read by its id and stays fixed; anything else — also an item kept as it is or unmatched by an administrator —
    ///     is unlocked and matched again (tags first, then an exact search).
    /// </summary>
    public async Task<CatalogActionResult> RefreshItemAsync(int itemId, CancellationToken cancellationToken)
    {
        if (await ReadMusicItemAsync(itemId, cancellationToken) is not { } item)
            return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");
        if (item.Type is not (CatalogItemType.Artist or CatalogItemType.Album))
            return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Only artists and albums have music info to refresh.");
        if (!IsOn) return CatalogActionResult.Fail(CatalogActionError.BadRequest, OffMessage);

        var fixedMatch = item.MatchState == MatchState.Manual && item.MatchLocked && item.MusicBrainzMatchId != null;
        var work = await WorkForAsync(item, cancellationToken) with { Bypass = true, Forced = fixedMatch ? item.MusicBrainzMatchId : null };
        var outcome = await RunAdminAsync(work, Writer.Refresh, cancellationToken);
        return outcome switch
        {
            Outcome.Transient transient => Busy(transient),
            Outcome.NotMatched missed   => CatalogActionResult.Ok(itemId, missed.Note),
            _                           => CatalogActionResult.Ok(itemId, "Refreshed from MusicBrainz."),
        };
    }

    /// <summary>
    ///     Unmatch: removes everything fetched online for an artist or album — the MusicBrainz match, the genres it brought,
    ///     the biography and its credits, the online photo, cover, background and logo — and keeps the item as it is
    ///     (locked) until an administrator refreshes it or fixes its match. Local art and the tag names stay; an artist
    ///     shows the mosaic of its covers again.
    /// </summary>
    public async Task<CatalogActionResult> UnmatchAsync(int itemId, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<int, long> revisions;
        bool coverRemoved;
        int? artistId;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var row = await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
            if (row == null) return CatalogActionResult.Fail(CatalogActionError.NotFound, "Title not found.");
            if (row.Type is not (CatalogItemType.Artist or CatalogItemType.Album))
                return CatalogActionResult.Fail(CatalogActionError.BadRequest, "Only artists and albums can be unmatched.");
            var session = new CatalogWriteSession(db, Now);
            coverRemoved = await ClearOnlineAsync(db, row, cancellationToken);
            row.MusicBrainzMatchId  = null;
            row.MatchState          = MatchState.Local;
            row.MatchLocked         = true;
            row.MatchIssue          = MatchIssue.None;
            row.MatchNote           = "Unmatched by you: Refresh or Fix match looks it up in MusicBrainz again.";
            row.MatchAttempts       = 0;
            row.MetadataRefreshedAt = null;
            row.NextMatchAttemptAt  = null;
            row.UpdatedAt           = session.Now;
            session.ChangedItems.Add(row.Id);
            artistId = row.Type == CatalogItemType.Artist ? row.Id : row.ParentId;
            await db.SaveChangesAsync(cancellationToken);
            revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        _notifier.Publish(revisions, [itemId]);
        // The files' own art takes the cleared place: the album's folder or embedded picture (the sweep), the artist's mosaic.
        if (coverRemoved) await _covers.SweepAsync(cancellationToken);
        if (artistId is { } artist) await _covers.RefreshArtistsAsync([artist], cancellationToken);
        return CatalogActionResult.Ok(itemId, "Unmatched: what was fetched online is removed, and it is not looked up again until you refresh it or fix its match.");
    }

    /// <summary>
    ///     Refresh all (music): every unlocked artist and album is due now — unmatched ones with their backoff reset — and the
    ///     worker is woken. Returns how many were queued (0 while online music info is off).
    /// </summary>
    public async Task<int> RequestRefreshAllAsync(CancellationToken cancellationToken)
    {
        if (!IsOn) return 0;
        var now = Now;
        int queued;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            queued = await db.CatalogItems
                .Where(i => (i.Type == CatalogItemType.Artist || i.Type == CatalogItemType.Album) && i.IdentityKey != null && !i.MatchLocked)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, i => i.MetadataRefreshedAt == null ? (DateTime?)null : now)
                                          .SetProperty(i => i.MatchAttempts, 0), cancellationToken);
        }
        _consecutiveTransient = 0;
        Wake();
        return queued;
    }

    private const string OffMessage = "Online music info is off in the media server settings (Fetch music info and artwork online).";

    /// <summary> A MusicBrainz id from an id or a musicbrainz.org link. </summary>
    internal static string? ParseMbid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Host.EndsWith("musicbrainz.org", StringComparison.OrdinalIgnoreCase))
            text = url.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "";
        return IdentityKeys.NormalizeMusicBrainzId(text);
    }

    private static CatalogActionResult Busy(Outcome.Transient transient)
        => CatalogActionResult.Fail(CatalogActionError.Unavailable, transient.Message,
                                    (int)Math.Ceiling(Math.Max(1, (transient.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds)));

    private async Task<CatalogItem?> ReadMusicItemAsync(int itemId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
    }

    /// <summary> The work for one item, with its album artist's name for an album (as the worker builds it). </summary>
    private async Task<Work> WorkForAsync(CatalogItem item, CancellationToken cancellationToken)
    {
        var work = Of(item);
        if (item.Type != CatalogItemType.Album || item.ParentId is not { } parentId) return work;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var parent = await db.CatalogItems.AsNoTracking().Where(i => i.Id == parentId)
                             .Select(i => new { i.Title, i.NormalizedTitle, i.IdentityKey }).FirstOrDefaultAsync(cancellationToken);
        return work with
        {
            ArtistName = parent?.Title, ArtistNormalized = parent?.NormalizedTitle, Compilation = parent?.IdentityKey == IdentityKeys.VariousArtists,
        };
    }

    /// <summary> Fetches one item for an administrator (ahead of the worker) and writes it, serialized with the worker's passes. </summary>
    private async Task<Outcome> RunAdminAsync(Work work, Writer writer, CancellationToken cancellationToken)
    {
        Outcome outcome;
        using (_sources.Interactive())
            outcome = await ResolveAsync(work, cancellationToken);
        if (outcome is Outcome.Transient) return outcome;
        await _passLock.WaitAsync(cancellationToken);
        try
        {
            var (_, coverArtists) = await ApplyAsync([outcome], _options.TransientBase, cancellationToken, writer);
            if (coverArtists.Count > 0) await _covers.RefreshArtistsAsync(coverArtists, cancellationToken);
        }
        finally
        {
            _passLock.Release();
        }
        return outcome;
    }

    /******************************************************************
     *  Selection (read-only, no gate)
     ******************************************************************/

    /// <summary> One album or artist to fetch. </summary>
    private sealed record Work(int ItemId, CatalogItemType Type, string IdentityKey, string Title, string NormalizedTitle, int? Year, string? TagMbid,
                               string? MatchId, int Attempts, int? ParentId, bool HasCover, bool CoverOnline, bool Refresh)
    {
        /// <summary> Albums: the album artist's display name ("Various Artists" for compilations). </summary>
        public string? ArtistName { get; init; }

        /// <summary> Albums: the album artist's normalized name. </summary>
        public string? ArtistNormalized { get; init; }

        /// <summary> Albums: a Various Artists compilation. </summary>
        public bool Compilation { get; init; }

        /// <summary> Fix match: the MusicBrainz id an administrator chose (an artist; for an album its release group or a release of it). </summary>
        public string? Forced { get; init; }

        /// <summary> An administrator's refresh: skip cached answers. </summary>
        public bool Bypass { get; init; }
    }

    private async Task<List<Work>> SelectAsync(DateTime now, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var batch = Math.Max(1, _options.BatchSize);
        IQueryable<CatalogItem> Due(CatalogItemType type)
            => db.CatalogItems.AsNoTracking()
                 .Where(i => i.Type == type && i.IdentityKey != null && i.IsAvailable && !i.MatchLocked
                             && ((i.MetadataRefreshedAt == null && (i.NextMatchAttemptAt == null || i.NextMatchAttemptAt <= now))
                                 || (i.MetadataRefreshedAt != null && i.NextMatchAttemptAt != null && i.NextMatchAttemptAt <= now)));

        // An artist waits for its albums' first attempt (their matches may name its MusicBrainz id). Artists that are ready
        // get at least half of every pass, so a large library shows artist photos while its albums are still queued.
        var ready = await Due(CatalogItemType.Artist)
            .Where(i => !db.CatalogItems.Any(a => a.Type == CatalogItemType.Album && a.ParentId == i.Id && a.IsAvailable && !a.MatchLocked
                                                  && a.MetadataRefreshedAt == null && a.MatchAttempts == 0))
            .OrderBy(i => i.MetadataRefreshedAt != null).ThenBy(i => i.MatchAttempts).ThenBy(i => i.Id).Take(batch)
            .ToListAsync(cancellationToken);

        // Albums are fetched first in a pass: a matched album tells its untagged artist which MusicBrainz artist it is.
        var albums = await Due(CatalogItemType.Album)
            .OrderBy(i => i.MetadataRefreshedAt != null).ThenBy(i => i.MatchAttempts).ThenBy(i => i.Id).Take(batch - Math.Min(ready.Count, batch / 2))
            .ToListAsync(cancellationToken);
        var parentIds = albums.Where(a => a.ParentId != null).Select(a => a.ParentId!.Value).Distinct().ToList();
        var parents = await db.CatalogItems.AsNoTracking().Where(i => parentIds.Contains(i.Id))
                              .Select(i => new { i.Id, i.Title, i.NormalizedTitle, i.IdentityKey })
                              .ToDictionaryAsync(i => i.Id, cancellationToken);
        var work = albums.Select(a =>
        {
            var parent = a.ParentId is { } id ? parents.GetValueOrDefault(id) : null;
            return Of(a) with
            {
                ArtistName = parent?.Title, ArtistNormalized = parent?.NormalizedTitle,
                Compilation = parent?.IdentityKey == IdentityKeys.VariousArtists,
            };
        }).ToList();

        work.AddRange(ready.Take(batch - work.Count).Select(Of));
        return work;
    }

    private static Work Of(CatalogItem item)
    {
        var meta = ArtworkMeta.Parse(item.ArtworkMetaJson);
        return new Work(item.Id, item.Type, item.IdentityKey!, item.Title, item.NormalizedTitle, item.Year, IdentityKeys.NormalizeMusicBrainzId(item.MusicBrainzId),
                        IdentityKeys.NormalizeMusicBrainzId(item.MusicBrainzMatchId), item.MatchAttempts, item.ParentId, item.PosterKey != null,
                        item.PosterKey != null && meta.PosterOnline, item.MetadataRefreshedAt != null);
    }

    /******************************************************************
     *  Resolve & fetch (no gate)
     ******************************************************************/

    /// <summary> What fetching one item produced. </summary>
    private abstract record Outcome(Work Work)
    {
        public sealed record Album(Work Work, MbReleaseGroup Group, ArtworkIngestResult? Cover, bool Partial) : Outcome(Work);

        public sealed record Artist(Work Work, MbArtist Info, ArtworkIngestResult? Photo, MusicCredit? PhotoCredit, ArtworkIngestResult? Backdrop,
                                    ArtworkIngestResult? Logo, WikiSummary? Biography, bool Partial, MusicCredit? BackdropCredit = null,
                                    MusicCredit? LogoCredit = null) : Outcome(Work);

        /// <summary> Nothing to fetch (Various Artists): marked as looked at. </summary>
        public sealed record Nothing(Work Work) : Outcome(Work);

        public sealed record NotMatched(Work Work, MatchIssue Issue, string Note) : Outcome(Work);

        public sealed record Transient(Work Work, TimeSpan? RetryAfter, string Message) : Outcome(Work);
    }

    private async Task<Outcome> ResolveAsync(Work work, CancellationToken cancellationToken)
    {
        try
        {
            return work.Type == CatalogItemType.Album ? await ResolveAlbumAsync(work, cancellationToken) : await ResolveArtistAsync(work, cancellationToken);
        }
        catch (MetadataProviderException ex) when (ex.Kind == MetadataErrorKind.Transient)
        {
            return new Outcome.Transient(work, ex.RetryAfter, ex.Message);
        }
        catch (MetadataProviderException ex)
        {
            return new Outcome.NotMatched(work, MatchIssue.ProviderError, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Media server: fetching music info for catalog item {ItemId} failed unexpectedly; it is retried later", work.ItemId);
            return new Outcome.NotMatched(work, MatchIssue.ProviderError, "Fetching music info failed unexpectedly; it is retried later.");
        }
    }

    private async Task<Outcome> ResolveAlbumAsync(Work work, CancellationToken cancellationToken)
    {
        MbReleaseGroup? group;
        if (work.Forced is { } forced)
        {
            // The administrator's choice: a release group, or a release of one.
            group = await _sources.GetReleaseGroupAsync(forced, true, cancellationToken)
                    ?? (await _sources.GetReleaseGroupIdOfReleaseAsync(forced, true, cancellationToken) is { } ofRelease
                        ? await _sources.GetReleaseGroupAsync(ofRelease, true, cancellationToken) : null);
            if (group == null) return new Outcome.NotMatched(work, MatchIssue.Gone, $"MusicBrainz has no release group or release {forced}.");
        }
        else
        {
            // The match, else the tracks' own tags (also after an unmatch cleared the match), else a search.
            var groupId = work.MatchId ?? await TaggedReleaseGroupAsync(work.ItemId, cancellationToken);
            if (groupId == null && work.TagMbid != null) groupId = await _sources.GetReleaseGroupIdOfReleaseAsync(work.TagMbid, work.Bypass, cancellationToken);
            if (groupId == null)
            {
                var (found, issue, note) = await SearchAlbumAsync(work, cancellationToken);
                if (found == null) return new Outcome.NotMatched(work, issue, note);
                groupId = found;
            }
            group = await _sources.GetReleaseGroupAsync(groupId, work.Bypass, cancellationToken);
            if (group == null) return new Outcome.NotMatched(work, MatchIssue.Gone, $"MusicBrainz no longer has the release group {groupId}.");
        }

        ArtworkIngestResult? cover = null;
        var partial = false;
        if (!work.HasCover || work.CoverOnline)
        {
            try
            {
                // Cover Art Archive covers can be replaced under the same address, so they are downloaded again on a refresh.
                var bytes = work.TagMbid != null ? await _sources.GetFrontCoverAsync(work.TagMbid, releaseGroup: false, cancellationToken) : null;
                bytes ??= await _sources.GetFrontCoverAsync(group.Id, releaseGroup: true, cancellationToken);
                if (bytes != null) cover = await IngestAsync(bytes, cancellationToken);
                else if (group.ArtistId != null && await FanartAsync(group.ArtistId, cancellationToken) is { } fanart
                         && fanart.AlbumCovers.GetValueOrDefault(group.Id) is { Count: > 0 } covers)
                    cover = await TryImageAsync(() => _sources.GetFanartImageAsync(covers[0].Url, cancellationToken), () => partial = true, cancellationToken,
                                                FanartSource(covers[0].Url));
            }
            catch (MetadataProviderException ex)
            {
                partial |= ex.IsTransient;
                Log.Debug("Media server: no online cover for album {ItemId} this time ({Reason})", work.ItemId, ex.Message);
            }
        }
        return new Outcome.Album(work, group, cover, partial);
    }

    /// <summary> The release group most of an album's tracks are tagged with (Picard's <c>MUSICBRAINZ_RELEASEGROUPID</c>), or <see langword="null"/>. </summary>
    private async Task<string?> TaggedReleaseGroupAsync(int albumId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var tags = await (from track in db.CatalogItems.AsNoTracking()
                          join link in db.CatalogItemFiles.AsNoTracking() on track.Id equals link.CatalogItemId
                          join file in db.LibraryFiles.AsNoTracking() on link.LibraryFileId equals file.Id
                          where track.ParentId == albumId && track.Type == CatalogItemType.Track && file.MusicTagsJson != null
                          select file.MusicTagsJson).Take(50).ToListAsync(cancellationToken);
        return tags.Select(json => IdentityKeys.NormalizeMusicBrainzId(Library.Probing.StoredJson.DeserializeTags(json)?.MusicBrainzReleaseGroupId))
                   .Where(id => id != null).GroupBy(id => id).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
    }

    /// <summary> The release group of an untagged album: a unique exact title and artist match, else why not. </summary>
    private async Task<(string? Id, MatchIssue Issue, string Note)> SearchAlbumAsync(Work work, CancellationToken cancellationToken)
    {
        if (work.NormalizedTitle.Length == 0) return (null, MatchIssue.NotFound, "The album has no title to search for.");
        var hits = await _sources.SearchReleaseGroupsAsync(work.Title, work.Compilation ? null : work.ArtistName, false, cancellationToken);
        var exact = hits.Where(h => TitleNormalizer.Normalize(h.Title) == work.NormalizedTitle
                                    && (work.Compilation
                                            ? TitleNormalizer.Normalize(h.ArtistName) == TitleNormalizer.Normalize(IdentityKeys.VariousArtistsName)
                                            : work.ArtistNormalized != null && TitleNormalizer.Normalize(h.ArtistName) == work.ArtistNormalized)
                                    && (work.Year == null || h.Year == null || Math.Abs(h.Year.Value - work.Year.Value) <= 1))
                        .DistinctBy(h => h.Id).ToList();
        if (exact.Count > 1 && work.Year != null && exact.Count(h => h.Year == work.Year) == 1) exact = exact.Where(h => h.Year == work.Year).ToList();
        if (exact.Count > 1 && exact.Count(h => h.PrimaryType == "Album") == 1) exact = exact.Where(h => h.PrimaryType == "Album").ToList();
        var by = work.ArtistName is { Length: > 0 } artist ? $" by “{artist}”" : "";
        return exact.Count switch
        {
            1 => (exact[0].Id, MatchIssue.None, ""),
            0 => (null, MatchIssue.NotFound, $"No album named “{work.Title}”{by} was found in MusicBrainz."),
            _ => (null, MatchIssue.Ambiguous, $"Several albums in MusicBrainz match “{work.Title}”{by}: "
                                              + string.Join(", ", exact.Take(4).Select(h => h.Year is { } y ? $"{h.Title} ({y}, {h.Id})" : $"{h.Title} ({h.Id})")) + "."),
        };
    }

    private async Task<Outcome> ResolveArtistAsync(Work work, CancellationToken cancellationToken)
    {
        if (work.IdentityKey == IdentityKeys.VariousArtists && work.Forced == null) return new Outcome.Nothing(work);

        // An administrator's choice wins; then the tagged id over one found earlier (search, an album's credit): the files
        // say who it is.
        var mbid = work.Forced ?? work.TagMbid ?? work.MatchId;
        if (mbid == null)
        {
            var (found, issue, note) = await SearchArtistAsync(work, cancellationToken);
            // MusicBrainz has no artist of that name, or several: TheAudioDB's one artist of exactly that name names its
            // MusicBrainz id, as Jellyfin finds artists.
            found ??= await AudioDbArtistIdAsync(work, cancellationToken);
            if (found == null) return new Outcome.NotMatched(work, issue, note);
            mbid = found;
        }
        var info = await _sources.GetArtistAsync(mbid, work.Bypass || work.Forced != null, cancellationToken);
        if (info == null) return new Outcome.NotMatched(work, MatchIssue.Gone, $"MusicBrainz no longer has the artist {mbid}.");

        var partial = false;
        FanartArtist? fanart = null;
        try
        {
            fanart = await FanartAsync(info.Id, cancellationToken);
        }
        catch (MetadataProviderException ex)
        {
            partial |= ex.IsTransient;
        }

        ArtworkIngestResult? photo = null, backdrop = null, logo = null;
        MusicCredit? photoCredit = null;
        var fanartPage = $"https://fanart.tv/artist/{info.Id}";
        if (fanart?.Thumbs.FirstOrDefault() is { } thumb
            && await TryImageAsync(() => _sources.GetFanartImageAsync(thumb.Url, cancellationToken), () => partial = true, cancellationToken, FanartSource(thumb.Url)) is { } fanartPhoto)
        {
            photo = fanartPhoto;
            photoCredit = new MusicCredit("fanart.tv", fanartPage);
        }
        if (fanart?.Backgrounds.FirstOrDefault() is { } background)
            backdrop = await TryImageAsync(() => _sources.GetFanartImageAsync(background.Url, cancellationToken), () => partial = true, cancellationToken,
                                           FanartSource(background.Url));
        if (fanart?.Logos.FirstOrDefault() is { } fanartLogo)
            logo = await TryImageAsync(() => _sources.GetFanartImageAsync(fanartLogo.Url, cancellationToken), () => partial = true, cancellationToken,
                                       FanartSource(fanartLogo.Url));
        MusicCredit? backdropCredit = backdrop == null ? null : new MusicCredit("fanart.tv", fanartPage);
        MusicCredit? logoCredit = logo == null ? null : new MusicCredit("fanart.tv", fanartPage);

        // TheAudioDB for what fanart.tv does not have.
        if (photo == null || backdrop == null || logo == null)
        {
            AudioDbArtist? audioDb = null;
            try
            {
                audioDb = await AudioDbAsync(info.Id, cancellationToken);
            }
            catch (MetadataProviderException ex)
            {
                partial |= ex.IsTransient;
            }
            if (audioDb != null)
            {
                var audioDbCredit = new MusicCredit("TheAudioDB", $"https://www.theaudiodb.com/artist/{Uri.EscapeDataString(audioDb.Id)}");
                if (photo == null && audioDb.Thumb is { } audioDbThumb
                    && await TryImageAsync(() => _sources.GetAudioDbImageAsync(audioDbThumb, cancellationToken), () => partial = true, cancellationToken,
                                           AudioDbSource(audioDbThumb)) is { } audioDbPhoto)
                {
                    photo = audioDbPhoto;
                    photoCredit = audioDbCredit;
                }
                if (backdrop == null && audioDb.Fanart.FirstOrDefault() is { } audioDbFanart
                    && await TryImageAsync(() => _sources.GetAudioDbImageAsync(audioDbFanart, cancellationToken), () => partial = true, cancellationToken,
                                           AudioDbSource(audioDbFanart)) is { } audioDbBackdrop)
                {
                    backdrop = audioDbBackdrop;
                    backdropCredit = audioDbCredit;
                }
                if (logo == null && audioDb.Logo is { } audioDbLogo
                    && await TryImageAsync(() => _sources.GetAudioDbImageAsync(audioDbLogo, cancellationToken), () => partial = true, cancellationToken,
                                           AudioDbSource(audioDbLogo)) is { } audioDbLogoImage)
                {
                    logo = audioDbLogoImage;
                    logoCredit = audioDbCredit;
                }
            }
        }

        WikiSummary? biography = null;
        if (info.WikidataId is { } qid)
        {
            try
            {
                var language = MusicSources.WikipediaLanguage(_settings.Current.EffectiveMetadataLanguage);
                var links = await _sources.GetSitelinksAsync(qid, language, false, cancellationToken);
                if (links != null)
                {
                    if (links.GetValueOrDefault(language + "wiki") is { } local) biography = await _sources.GetWikipediaSummaryAsync(language, local, false, cancellationToken);
                    if (biography == null && language != "en" && links.GetValueOrDefault("enwiki") is { } english)
                        biography = await _sources.GetWikipediaSummaryAsync("en", english, false, cancellationToken);
                }
                if (photo == null && await _sources.GetImageFileAsync(qid, false, cancellationToken) is { } file
                    && await _sources.GetCommonsPhotoAsync(file, false, cancellationToken) is { } commons && AcceptablePhoto(commons)
                    && await TryImageAsync(() => _sources.GetCommonsImageAsync(commons.Url, cancellationToken), () => partial = true, cancellationToken,
                                           commons.Sha1 is { Length: > 0 } sha1 ? $"v1|music|commons|{sha1}|{commons.Url.AbsolutePath}" : null) is { } commonsPhoto)
                {
                    photo = commonsPhoto;
                    photoCredit = new MusicCredit("Wikimedia Commons", commons.PageUrl, commons.License, commons.Author);
                }
            }
            catch (MetadataProviderException ex)
            {
                partial |= ex.IsTransient;
                Log.Debug("Media server: Wikipedia/Wikimedia did not answer for artist {ItemId} ({Reason})", work.ItemId, ex.Message);
            }
        }
        return new Outcome.Artist(work, info, photo, photoCredit, backdrop, logo, biography, partial, backdropCredit, logoCredit);
    }

    /// <summary> The MBID of an artist without one: a unique exact name (or alias) match, else why not. </summary>
    private async Task<(string? Id, MatchIssue Issue, string Note)> SearchArtistAsync(Work work, CancellationToken cancellationToken)
    {
        if (work.NormalizedTitle.Length == 0) return (null, MatchIssue.NotFound, "The artist has no name to search for.");
        var hits = await _sources.SearchArtistsAsync(work.Title, false, cancellationToken);
        var byName = hits.Where(h => TitleNormalizer.Normalize(h.Name) == work.NormalizedTitle).DistinctBy(h => h.Id).ToList();
        var matches = byName.Count > 0
            ? byName
            : hits.Where(h => h.Aliases.Any(a => TitleNormalizer.Normalize(a) == work.NormalizedTitle)).DistinctBy(h => h.Id).ToList();
        return matches.Count switch
        {
            1 => (matches[0].Id, MatchIssue.None, ""),
            0 => (null, MatchIssue.NotFound, $"No artist named “{work.Title}” was found in MusicBrainz."),
            _ => (null, MatchIssue.Ambiguous, $"Several artists in MusicBrainz are named “{work.Title}”: "
                                              + string.Join(", ", matches.Take(4).Select(h => string.IsNullOrWhiteSpace(h.Disambiguation)
                                                  ? $"{h.Name} ({h.Id})" : $"{h.Name} — {h.Disambiguation} ({h.Id})")) + "."),
        };
    }

    /// <summary> A Commons photo fit for a round artist portrait, under a licence Snacks can honour today. </summary>
    private bool AcceptablePhoto(CommonsPhoto photo)
    {
        if (photo.AttributionRequired && !_options.CommonsPhotosNeedingCredit) return false;
        if (photo.Width <= 0 || photo.Height <= 0 || Math.Min(photo.Width, photo.Height) < 500) return false;
        var aspect = photo.Width / (double)photo.Height;
        return aspect is >= 0.66 and <= 1.5;
    }

    /// <summary> fanart.tv's images for an artist, or <see langword="null"/> without a key or when fanart.tv refuses it (logged once). </summary>
    private async Task<FanartArtist?> FanartAsync(string artistMbid, CancellationToken cancellationToken)
    {
        if (!_sources.HasFanart) return null;
        try
        {
            return await _sources.GetFanartArtistAsync(artistMbid, _integrations.FanartTv.PersonalKey, false, cancellationToken);
        }
        catch (MetadataProviderException ex) when (ex.Kind == MetadataErrorKind.Configuration)
        {
            if (Interlocked.Exchange(ref _fanartWarned, 1) == 0)
                Log.Warning("Media server: fanart.tv refused the key; check the personal key under Settings → Connections → fanart.tv");
            return null;
        }
    }

    /// <summary> TheAudioDB's artist for a MusicBrainz id, or <see langword="null"/> (no key, none there, or the key refused: logged once). </summary>
    private async Task<AudioDbArtist?> AudioDbAsync(string artistMbid, CancellationToken cancellationToken)
    {
        var key = _integrations.TheAudioDb.ApiKey;
        if (!_sources.HasAudioDb(key)) return null;
        try
        {
            return await _sources.GetAudioDbArtistAsync(artistMbid, key, false, cancellationToken);
        }
        catch (MetadataProviderException ex) when (ex.Kind == MetadataErrorKind.Configuration)
        {
            WarnAudioDbKey();
            return null;
        }
    }

    /// <summary>
    ///     The MusicBrainz id TheAudioDB names for its one artist of exactly this name, or <see langword="null"/> (none, several,
    ///     no id, no key, or TheAudioDB not answering: the artist stays unmatched and is tried again later).
    /// </summary>
    private async Task<string?> AudioDbArtistIdAsync(Work work, CancellationToken cancellationToken)
    {
        var key = _integrations.TheAudioDb.ApiKey;
        if (work.NormalizedTitle.Length == 0 || !_sources.HasAudioDb(key)) return null;
        try
        {
            var hits = await _sources.SearchAudioDbArtistsAsync(work.Title, key, false, cancellationToken);
            var ids = hits.Where(h => h.MusicBrainzId != null && TitleNormalizer.Normalize(h.Name) == work.NormalizedTitle).Select(h => h.MusicBrainzId!).Distinct().ToList();
            return ids.Count == 1 ? ids[0] : null;
        }
        catch (MetadataProviderException ex)
        {
            if (ex.Kind == MetadataErrorKind.Configuration) WarnAudioDbKey();
            else Log.Debug("Media server: TheAudioDB did not answer a name search for artist {ItemId} ({Reason})", work.ItemId, ex.Message);
            return null;
        }
    }

    private void WarnAudioDbKey()
    {
        if (Interlocked.Exchange(ref _audioDbWarned, 1) == 0)
            Log.Warning("Media server: TheAudioDB refused the key; check the key under Settings → Connections → TheAudioDB");
    }

    /// <summary>
    ///     Downloads and ingests one optional picture; a refused or failed one is skipped (<paramref name="onTransient"/> on a
    ///     passing failure). With a <paramref name="source"/> name (a fanart.tv file, a Commons file's SHA-1: both never
    ///     change content under that name) a picture the store already holds is reused without a download, as the TMDB
    ///     matcher's source memo does.
    /// </summary>
    private async Task<ArtworkIngestResult?> TryImageAsync(Func<Task<byte[]?>> download, Action onTransient, CancellationToken cancellationToken,
                                                          string? source = null)
    {
        try
        {
            if (source != null && await KnownSourceAsync(source, cancellationToken) is { } known) return known;
            var bytes = await download();
            if (bytes == null) return null;
            var result = await IngestAsync(bytes, cancellationToken);
            if (result != null && source != null) await RememberSourceAsync(source, result.Key, cancellationToken);
            return result;
        }
        catch (MetadataProviderException ex)
        {
            if (ex.IsTransient) onTransient();
            return null;
        }
    }

    private async Task<ArtworkIngestResult?> KnownSourceAsync(string source, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.FindSourceAsync(source, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;   // fetched again
        }
    }

    private async Task RememberSourceAsync(string source, string key, CancellationToken cancellationToken)
    {
        try
        {
            await _store.RememberSourceAsync(source, key, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the next refresh's download is lost.
        }
    }

    /// <summary> The memo name of a fanart.tv image (its file name is unique to that content). </summary>
    private static string FanartSource(Uri url) => "v1|music|fanart|" + url.AbsolutePath;

    /// <summary> The memo name of a TheAudioDB image (its file name is unique to that content). </summary>
    private static string AudioDbSource(Uri url) => "v1|music|theaudiodb|" + url.AbsolutePath;

    /// <summary> Stores downloaded bytes; a refused picture is <see langword="null"/>, an unwritable store a transient failure. </summary>
    private async Task<ArtworkIngestResult?> IngestAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.IngestFromBytesAsync(bytes, cancellationToken);
        }
        catch (ArtworkRejectedException ex)
        {
            Log.Debug("Media server: a downloaded music picture was refused ({Reason})", ex.Reason);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MetadataProviderException("artwork", MetadataErrorKind.Transient,
                                                "The artwork folder could not be written (is the metadata volume full or missing?); music matching retries shortly.");
        }
    }

    /******************************************************************
     *  Write (one short gated transaction per pass)
     ******************************************************************/

    /// <summary> Who writes: the background worker, or an administrator's Refresh or Fix match (which may write a locked item). </summary>
    private enum Writer
    {
        /// <summary> The worker: locked items are left alone. </summary>
        Background,

        /// <summary> Refresh: a fixed match stays fixed and locked; anything else is unlocked and matched as usual. </summary>
        Refresh,

        /// <summary> Fix match: the administrator's choice, written as <see cref="MatchState.Manual"/> and locked. </summary>
        Fix,
    }

    private async Task<(int Written, IReadOnlyCollection<int> CoverArtists)> ApplyAsync(IReadOnlyList<Outcome> outcomes, TimeSpan transientDelay,
                                                                                     CancellationToken cancellationToken, Writer writer = Writer.Background)
    {
        var coverArtists = new HashSet<int>();
        var written = 0;
        IReadOnlyDictionary<int, long> revisions;
        IReadOnlyCollection<int> changed;
        using (await _gate.EnterAsync(cancellationToken))
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var session = new CatalogWriteSession(db, Now);
            foreach (var outcome in outcomes)
            {
                var row = await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == outcome.Work.ItemId, cancellationToken);
                if (row == null || row.Type != outcome.Work.Type || (row.MatchLocked && writer == Writer.Background)) continue;
                var keepsFix = writer == Writer.Fix || (row.MatchState == MatchState.Manual && row.MatchLocked);
                switch (outcome)
                {
                    case Outcome.Album album:
                        if (await WriteAlbumAsync(db, row, album, cancellationToken)) coverArtists.Add(row.ParentId ?? 0);
                        Done(session, row, album.Partial);
                        Matched(row, keepsFix);
                        written++;
                        break;
                    case Outcome.Artist artist:
                        if (await WriteArtistAsync(db, row, artist, cancellationToken)) coverArtists.Add(row.Id);
                        Done(session, row, artist.Partial);
                        Matched(row, keepsFix);
                        written++;
                        break;
                    case Outcome.Nothing:
                        Done(session, row, partial: false);
                        session.ChangedItems.Remove(row.Id);
                        break;
                    case Outcome.NotMatched missed:
                        row.MatchAttempts++;
                        row.MatchIssue = missed.Issue;
                        row.MatchNote = missed.Note.Length > 1000 ? missed.Note[..1000] : missed.Note;
                        row.NextMatchAttemptAt = session.Now + CatalogMatchingOptions.BackoffFor(row.MatchAttempts);
                        if (missed.Issue == MatchIssue.Gone) row.MusicBrainzMatchId = null;
                        if (row.Type == CatalogItemType.Artist) row.ArtworkMetaJson = (ArtworkMeta.Parse(row.ArtworkMetaJson) with { PhotoSources = PhotoSources }).ToJson();
                        if (!keepsFix)
                        {
                            row.MatchState = MatchState.Unmatched;
                            row.MatchLocked = false;
                        }
                        break;
                    case Outcome.Transient:
                        row.NextMatchAttemptAt = session.Now + transientDelay;
                        break;
                }
            }
            await db.SaveChangesAsync(cancellationToken);
            revisions = await session.CommitAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            changed = session.ChangedItems.ToList();
        }
        if (changed.Count > 0) _notifier.Publish(revisions, changed);
        coverArtists.Remove(0);
        return (written, coverArtists);
    }

    /// <summary> A match was written: <see cref="MatchState.Matched"/>, or the administrator's fix (manual and locked). </summary>
    private static void Matched(CatalogItem row, bool fix)
    {
        row.MatchState  = fix ? MatchState.Manual : MatchState.Matched;
        row.MatchLocked = fix;
    }

    private void Done(CatalogWriteSession session, CatalogItem row, bool partial)
    {
        row.MetadataRefreshedAt = session.Now;
        row.NextMatchAttemptAt  = session.Now + (partial ? _options.PartialRetry : _matching.Jittered(_options.Refresh, row.Id));
        row.MatchIssue          = MatchIssue.None;
        row.MatchNote           = null;
        row.MatchAttempts       = 0;
        row.UpdatedAt           = session.Now;
        session.ChangedItems.Add(row.Id);
    }

    /// <summary> Writes an album; <see langword="true"/> when its cover changed (its artist's mosaic is recomposed). </summary>
    private async Task<bool> WriteAlbumAsync(MediaServerDbContext db, CatalogItem row, Outcome.Album album, CancellationToken cancellationToken)
    {
        var group = album.Group;
        // Another album now (a fix): nothing fetched for the earlier one stays.
        var coverRemoved = row.MusicBrainzMatchId != null && row.MusicBrainzMatchId != group.Id && await ClearOnlineAsync(db, row, cancellationToken);
        row.MusicBrainzMatchId = group.Id;
        if (row.Year == null && group.Year != null) row.Year = group.Year;
        // Genres from the tags stay; MusicBrainz's fill an album without any (and replace the ones it gave before).
        var credits = new Dictionary<string, MusicCredit>(MusicCredits.Parse(row.CreditsJson), StringComparer.Ordinal);
        var ownGenres = credits.ContainsKey("genres");
        if (group.Genres.Count > 0 && (ownGenres || !await db.ItemGenres.AnyAsync(g => g.CatalogItemId == row.Id, cancellationToken)))
        {
            if (ownGenres) await db.ItemGenres.Where(g => g.CatalogItemId == row.Id).ExecuteDeleteAsync(cancellationToken);
            await AddGenresAsync(db, row.Id, group.Genres, cancellationToken);
            credits["genres"] = new MusicCredit("MusicBrainz", $"https://musicbrainz.org/release-group/{group.Id}", "CC BY-NC-SA 3.0");
            row.CreditsJson = MusicCredits.ToJson(credits);
        }

        // The artist the album is credited to tells an untagged album artist of that name which MusicBrainz artist it is.
        if (group.ArtistId != null && row.ParentId is { } parentId
            && await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == parentId && i.Type == CatalogItemType.Artist, cancellationToken) is { } artist
            && artist.MusicBrainzId == null && artist.MusicBrainzMatchId == null && !artist.MatchLocked
            && artist.IdentityKey != IdentityKeys.VariousArtists && TitleNormalizer.Normalize(group.ArtistName) == artist.NormalizedTitle)
            artist.MusicBrainzMatchId = group.ArtistId;

        var meta = ArtworkMeta.Parse(row.ArtworkMetaJson);
        if (album.Cover is not { } cover || (row.PosterKey != null && !meta.PosterOnline)) return coverRemoved;
        if (row.PosterKey == cover.Key) return coverRemoved;
        var size = ArtworkSize.Of(cover.Width, cover.Height);
        row.PosterKey       = cover.Key;
        row.ThumbKey        = cover.Key;
        row.ColorsJson      = cover.ColorsJson;
        row.ArtworkMetaJson = (meta with { Poster = size, Thumb = size, PosterOnline = true }).ToJson();
        return true;
    }

    /// <summary>
    ///     Removes what was fetched online for an artist or album — the genres MusicBrainz gave, the biography and its
    ///     credit, an online photo or cover, background and logo — and its credits; <see langword="true"/> when an online
    ///     poster went (the files' art or the artist mosaic takes its place). Tag names, tag genres and local art stay.
    /// </summary>
    private static async Task<bool> ClearOnlineAsync(MediaServerDbContext db, CatalogItem row, CancellationToken cancellationToken)
    {
        var credits = MusicCredits.Parse(row.CreditsJson);
        if (credits.ContainsKey("genres") || (row.Type == CatalogItemType.Artist && row.MusicBrainzMatchId != null))
            await db.ItemGenres.Where(g => g.CatalogItemId == row.Id).ExecuteDeleteAsync(cancellationToken);
        var meta = ArtworkMeta.Parse(row.ArtworkMetaJson);
        var posterRemoved = meta.PosterOnline && row.PosterKey != null;
        if (posterRemoved)
        {
            row.PosterKey  = null;
            row.ThumbKey   = null;
            row.ColorsJson = null;
            meta = meta with { Poster = null, Thumb = null, PosterOnline = false };
        }
        if (credits.ContainsKey("backdrop")) { row.BackdropKey = null; meta = meta with { Backdrop = null }; }
        if (credits.ContainsKey("logo")) { row.LogoKey = null; meta = meta with { Logo = null, LogoTone = null }; }
        if (credits.ContainsKey("overview")) { row.Overview = null; row.MetadataLanguage = null; }
        row.ArtworkMetaJson = meta.ToJson();
        row.CreditsJson     = null;
        return posterRemoved;
    }

    /// <summary> Writes an artist; <see langword="true"/> when an earlier match's online photo was removed (its mosaic is recomposed). </summary>
    private async Task<bool> WriteArtistAsync(MediaServerDbContext db, CatalogItem row, Outcome.Artist artist, CancellationToken cancellationToken)
    {
        var info = artist.Info;
        // Another artist now (a fix): nothing fetched for the earlier one stays.
        var photoRemoved = row.MusicBrainzMatchId != null && row.MusicBrainzMatchId != info.Id && await ClearOnlineAsync(db, row, cancellationToken);
        row.MusicBrainzMatchId = info.Id;
        var credits = new Dictionary<string, MusicCredit>(MusicCredits.Parse(row.CreditsJson), StringComparer.Ordinal);
        if (info.Genres.Count > 0)
        {
            await db.ItemGenres.Where(g => g.CatalogItemId == row.Id).ExecuteDeleteAsync(cancellationToken);
            await AddGenresAsync(db, row.Id, info.Genres, cancellationToken);
            credits["genres"] = new MusicCredit("MusicBrainz", $"https://musicbrainz.org/artist/{info.Id}", "CC BY-NC-SA 3.0");
        }

        if (artist.Biography is { } biography)
        {
            row.Overview = biography.Text;
            row.MetadataLanguage = biography.Language;
            credits["overview"] = new MusicCredit("Wikipedia", biography.Url, "CC BY-SA 4.0");
        }

        var meta = ArtworkMeta.Parse(row.ArtworkMetaJson);
        if (artist.Photo is { } photo)
        {
            var size = ArtworkSize.Of(photo.Width, photo.Height);
            row.PosterKey  = photo.Key;
            row.ThumbKey   = photo.Key;
            row.ColorsJson = photo.ColorsJson;
            meta = meta with { Poster = size, Thumb = size, PosterOnline = true };
            if (artist.PhotoCredit != null) credits["poster"] = artist.PhotoCredit;
        }
        if (artist.Backdrop is { } backdrop)
        {
            row.BackdropKey = backdrop.Key;
            meta = meta with { Backdrop = ArtworkSize.Of(backdrop.Width, backdrop.Height) };
            credits["backdrop"] = artist.BackdropCredit ?? new MusicCredit("fanart.tv", $"https://fanart.tv/artist/{info.Id}");
        }
        if (artist.Logo is { } logo)
        {
            row.LogoKey = logo.Key;
            meta = meta with { Logo = ArtworkSize.Of(logo.Width, logo.Height), LogoTone = logo.Tone };
            credits["logo"] = artist.LogoCredit ?? new MusicCredit("fanart.tv", $"https://fanart.tv/artist/{info.Id}");
        }
        row.ArtworkMetaJson = (meta with { PhotoSources = PhotoSources }).ToJson();
        row.CreditsJson = MusicCredits.ToJson(credits);
        return photoRemoved && artist.Photo == null;
    }

    /// <summary> Links the first <see cref="MusicMatcherOptions.GenreCount"/> genres (title-cased; an existing genre of any case is reused). </summary>
    private async Task AddGenresAsync(MediaServerDbContext db, int itemId, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var linked = new HashSet<int>();
        foreach (var raw in names.Take(Math.Max(0, _options.GenreCount)))
        {
            var name = GenreName(raw);
            if (name.Length is 0 or > 128) continue;
            var lower = name.ToLowerInvariant();
            var genre = db.Genres.Local.FirstOrDefault(g => g.Name.ToLowerInvariant() == lower)
                        ?? await db.Genres.FirstOrDefaultAsync(g => g.Name.ToLower() == lower, cancellationToken);
            if (genre == null)
            {
                genre = new Genre { Name = name };
                db.Genres.Add(genre);
                await db.SaveChangesAsync(cancellationToken);
            }
            if (linked.Add(genre.Id)) db.ItemGenres.Add(new ItemGenre { GenreId = genre.Id, CatalogItemId = itemId });
        }
    }

    /// <summary> <c>alternative rock</c> → <c>Alternative Rock</c>; <c>rock and roll</c> → <c>Rock and Roll</c>. </summary>
    internal static string GenreName(string raw)
    {
        var words = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            if (i > 0 && word is "and" or "of" or "the" or "n" or "a") continue;
            words[i] = string.Concat(word[..1].ToUpper(CultureInfo.InvariantCulture), word[1..]);
        }
        return string.Join(' ', words);
    }
}
