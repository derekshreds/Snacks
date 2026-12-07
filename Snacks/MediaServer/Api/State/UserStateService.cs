using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Api.State;

/// <summary> A <c>PUT /items/{id}/state</c> body (members not sent are <see langword="null"/>). </summary>
/// <param name="PositionSeconds"> New resume position (movies/episodes). </param>
/// <param name="Completed"> Watched / unwatched (movies/episodes). </param>
/// <param name="InMyList"> On / off My List (any type). </param>
public sealed record StateEdit(double? PositionSeconds, bool? Completed, bool? InMyList);

/// <summary>
///     Every write to a profile's item state — and the hook playback sessions use for progress
///     and completion. Each operation runs in one transaction under a per-profile lock, then answers with the contract
///     <c>StateChange</c> (<see cref="BuildChangeAsync"/>) and publishes it as <c>userState.changed</c> through
///     <see cref="UserStateNotifier"/> (which also moves the profile's ETag revision). Rules:
///     <list type="bullet">
///         <item>items are resolved through <see cref="PlayerPolicy"/>: not visible → <c>404 not_found</c>; a principal whose
///               profile <c>Version</c> moved on since it was validated (a session holding an old policy) is refused with
///               <c>401 unauthorized</c>, so nothing is written or published under a policy that no longer applies;</item>
///         <item>rows are created on first write and never deleted (the database's Restrict rules stay in force);</item>
///         <item>completion = <c>completed: true</c> or a position at ≥ 90 % of the duration (<see cref="PlaybackRules"/>): it
///               sets <c>completed</c>, resets the position and stamps <c>lastPlayedAt</c>. A play is counted by an explicit
///               <c>completed: true</c> on an unwatched title, by a session's completion (<c>countPlay</c>), and by a
///               position-based completion only for a title never counted before — seeking back and forth past 90 % in
///               one viewing is not two plays;</item>
///         <item>a multi-episode file (<c>S01E02-E03</c>) moves together: completing or un-watching one of its episodes does
///               the same to the profile's visible episodes that share the file (the played version, else the default);</item>
///         <item>a play (position &gt; 0 or completion) stamps the item's ancestors' rows too (season + show, album + artist),
///               so containers carry the latest play below them, and clears "hidden from Continue watching" on the item and
///               its show;</item>
///         <item>container watched/unwatched touches only the profile's visible leaves.</item>
///     </list>
/// </summary>
public sealed class UserStateService
{
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly UserStateNotifier                       _notifier;
    private readonly TimeProvider                            _clock;
    private readonly Snacks.MediaServer.Playback.Music.MusicListeningTracker?   _listening;
    private readonly SemaphoreSlim[]                         _locks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary> Creates the service. </summary>
    /// <param name="contextFactory"> mediaserver.db. </param>
    /// <param name="notifier"> <c>userState.changed</c> publisher and ETag revisions. </param>
    /// <param name="clock"> Time source. </param>
    /// <param name="listening"> How /stream served each device's tracks (a music play's History method); absent → Direct Play. </param>
    public UserStateService(IDbContextFactory<MediaServerDbContext> contextFactory, UserStateNotifier notifier, TimeProvider clock,
                            Snacks.MediaServer.Playback.Music.MusicListeningTracker? listening = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(clock);
        _contextFactory = contextFactory;
        _notifier       = notifier;
        _clock          = clock;
        _listening      = listening;
    }

    /******************************************************************
     *  Operations
     ******************************************************************/

    /// <summary> <c>PUT /items/{id}/state</c>. </summary>
    /// <param name="principal"> The profile. </param>
    /// <param name="itemId"> The item. </param>
    /// <param name="edit"> What to change (at least one member). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public Task<PlayerOutcome<StateChangeView>> SetStateAsync(PlayerPrincipal principal, int itemId, StateEdit edit, CancellationToken cancellationToken)
        => WriteAsync(principal, itemId, async (db, item, rows, now) =>
        {
            var leaf = item.Type is CatalogItemType.Movie or CatalogItemType.Episode;
            if ((edit.PositionSeconds != null || edit.Completed != null) && !leaf)
                return PlayerFailure.BadRequest("positionSeconds and completed apply to movies and episodes only.");

            var row    = rows.Ensure(item.Id);
            var played = false;
            if (edit.Completed == true) { Complete(row, now, countPlay: true); played = true; }
            else if (edit.Completed == false) Unwatch(row, now);
            if (edit.PositionSeconds is { } position && edit.Completed != true)
            {
                // A position is judged against the version the profile last played (the one it resumes), when known.
                var duration = await VersionDurationAsync(db, item, row.LastFileId, cancellationToken) ?? item.DurationSeconds;
                played = ApplyPosition(row, position, duration, null, now) || played;
            }
            if (edit.InMyList is { } listed) SetListed(row, listed, now);
            if (played) await rows.PlayedAsync(item, now, cancellationToken);

            // The episodes sharing its file follow a completion or an explicit un-watch.
            List<int> siblings = [];
            if (leaf && (row.Completed && (edit.Completed == true || edit.PositionSeconds != null) || edit.Completed == false))
                siblings = await rows.FollowFileAsync(principal, item, null, row.Completed, countPlay: true, cancellationToken);
            return new Touched([item.Id, .. item.Ancestors, .. siblings], ShowOf(item));
        }, cancellationToken);

    /// <summary> <c>POST /items/{id}/watched</c> (<paramref name="watched"/>) / <c>DELETE /items/{id}/watched</c>. </summary>
    /// <param name="principal"> The profile. </param>
    /// <param name="itemId"> A movie, show, season or episode. </param>
    /// <param name="watched"> Mark watched (or unwatched). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public Task<PlayerOutcome<StateChangeView>> SetWatchedAsync(PlayerPrincipal principal, int itemId, bool watched, CancellationToken cancellationToken)
        => WriteAsync(principal, itemId, async (db, item, rows, now) =>
        {
            if (item.Type is not (CatalogItemType.Movie or CatalogItemType.Show or CatalogItemType.Season or CatalogItemType.Episode))
                return PlayerFailure.BadRequest("Watched state applies to movies and TV; music counts plays with /items/{id}/played.");

            var leaves = item.Type switch
            {
                CatalogItemType.Show => await PlayerPolicy.Items(db, principal)
                    .Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == item.Id)
                    .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index).ThenBy(e => e.Id)
                    .Select(e => new { e.Id, e.ParentId }).ToListAsync(cancellationToken),
                CatalogItemType.Season => await PlayerPolicy.Items(db, principal)
                    .Where(e => e.Type == CatalogItemType.Episode && e.ParentId == item.Id)
                    .OrderBy(e => e.Index).ThenBy(e => e.Id)
                    .Select(e => new { e.Id, e.ParentId }).ToListAsync(cancellationToken),
                _ => [new { item.Id, item.ParentId }],
            };

            var seasons = item.Type == CatalogItemType.Show
                ? leaves.Where(e => e.ParentId != null).Select(e => e.ParentId!.Value).Distinct().ToList()
                : [];
            await rows.LoadAsync(leaves.Select(e => e.Id).Concat(seasons), cancellationToken);
            foreach (var leaf in leaves)
            {
                var row = rows.Ensure(leaf.Id);
                if (watched) Complete(row, now, countPlay: true);
                else Unwatch(row, now);
            }
            // One episode of a multi-episode file: the episodes sharing the file follow (containers cover theirs already).
            var siblings = item.Type == CatalogItemType.Episode
                ? await rows.FollowFileAsync(principal, item, null, watched, countPlay: true, cancellationToken)
                : [];
            if (watched && leaves.Count > 0)
            {
                // Containers carry the latest play below them: the item's ancestors, the item itself when it is a show or
                // season, and a show's seasons.
                var containers = item.Type is CatalogItemType.Show or CatalogItemType.Season ? [item.Id] : new List<int>();
                foreach (var id in item.Ancestors.Concat(containers).Concat(seasons).Distinct())
                    Stamp(rows.Ensure(id), now);
            }

            List<int> touched = [item.Id, .. item.Ancestors, .. seasons, .. leaves.Select(e => e.Id), .. siblings];
            return new Touched(touched, ShowOf(item));
        }, cancellationToken);

    /// <summary>
    ///     <c>DELETE /me/continue/{id}</c>: hides a movie, an episode's show card, or a show from Continue watching until
    ///     the profile plays it again.
    /// </summary>
    /// <param name="principal"> The profile. </param>
    /// <param name="itemId"> The card's item (movie, episode or show). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public Task<PlayerOutcome<StateChangeView>> HideFromContinueAsync(PlayerPrincipal principal, int itemId, CancellationToken cancellationToken)
        => WriteAsync(principal, itemId, (db, item, rows, now) =>
        {
            if (item.Type is not (CatalogItemType.Movie or CatalogItemType.Episode or CatalogItemType.Show))
                return Task.FromResult<PlayerOutcome<Touched>>(PlayerFailure.BadRequest("Only movies, episodes and shows appear in Continue watching."));
            var targets = item.Type == CatalogItemType.Episode && item.GrandparentId is { } show ? [item.Id, show] : new List<int> { item.Id };
            foreach (var id in targets)
            {
                var row = rows.Ensure(id);
                row.HiddenFromContinueAt = now;
                row.UpdatedAt            = now;
            }
            return Task.FromResult<PlayerOutcome<Touched>>(new Touched(targets, ShowOf(item)));
        }, cancellationToken);

    /// <summary>
    ///     <c>POST /items/{id}/played</c>: counts a track play (≥ 50 % or ≥ 240 s listened) — play count, last played (track,
    ///     album, artist) and a history row (<c>directplay</c>). A shorter listen changes nothing and answers an empty
    ///     <c>StateChange</c> (no event).
    /// </summary>
    /// <param name="principal"> The profile. </param>
    /// <param name="itemId"> A track. </param>
    /// <param name="secondsPlayed"> Seconds listened to. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public Task<PlayerOutcome<StateChangeView>> RecordPlayedAsync(PlayerPrincipal principal, int itemId, double secondsPlayed, CancellationToken cancellationToken)
        => WriteAsync(principal, itemId, async (db, item, rows, now) =>
        {
            if (item.Type != CatalogItemType.Track) return PlayerFailure.BadRequest("Only tracks report plays.");
            if (!PlaybackRules.CountsAsPlay(secondsPlayed, item.DurationSeconds)) return new Touched([], null);

            // The file /stream served this profile: the default version unless library access excludes it.
            var fileId = principal.Policy is { AllLibraries: false }
                ? (await VersionViews.PlayableFileAsync(db, principal, item.Id, item.DefaultFileId, cancellationToken))?.Id
                : item.DefaultFileId;
            var row = rows.Ensure(item.Id);
            row.PlayCount   += 1;
            row.LastPlayedAt = now;
            row.UpdatedAt    = now;
            if (fileId != null) row.LastFileId = fileId;
            await rows.PlayedAsync(item, now, cancellationToken);
            db.PlaybackHistory.Add(new PlaybackHistory
            {
                PlayerUserId  = principal.UserId,
                CatalogItemId = item.Id,
                TitleSnapshot = Snapshot(item.Title),
                LibraryFileId = fileId,
                DeviceId      = principal.DeviceId > 0 ? principal.DeviceId : null,
                StartedAt     = now - TimeSpan.FromSeconds(Math.Min(secondsPlayed, 86_400)),
                EndedAt       = now,
                StartPosition = 0,
                EndPosition   = secondsPlayed,
                Completed     = true,
                // As /stream served it to this device: the original file, or a transcode of it.
                PlayMethod    = _listening?.DeliveryOf(principal.DeviceId, item.Id) is Snacks.MediaServer.Playback.Music.MusicDelivery.Flac or Snacks.MediaServer.Playback.Music.MusicDelivery.Aac
                                    ? PlayMethod.Transcode : PlayMethod.DirectPlay,
            });
            return new Touched([item.Id, .. item.Ancestors], null);
        }, cancellationToken);

    /// <summary>
    ///     The progress/completion hook for playback sessions: saves <paramref name="positionSeconds"/> of a movie or
    ///     episode — completing it at ≥ 90 % or past <paramref name="creditsStartSeconds"/> — and remembers
    ///     <paramref name="fileId"/> as the version last played — it must be a version of the item the profile may use
    ///     (<see cref="PlayerPolicy.VersionsOf"/>), else <c>400 bad_request</c> and nothing is written. A completion counts a play only when
    ///     <paramref name="countPlay"/> (once per session). Positions under <paramref name="minimumResumeSeconds"/> are not
    ///     saved (a play that just started). Publishes the <c>StateChange</c> like the routes do.
    /// </summary>
    /// <param name="principal"> The profile (from the session). </param>
    /// <param name="itemId"> The movie or episode. </param>
    /// <param name="positionSeconds"> Playback-timeline position. </param>
    /// <param name="fileId"> The version being played, if known. </param>
    /// <param name="creditsStartSeconds"> Credits marker, if known. </param>
    /// <param name="countPlay"> Whether a completion now increments <c>playCount</c>. </param>
    /// <param name="minimumResumeSeconds"> Shortest position worth saving. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    /// <param name="notPlayedAfter">
    ///     Write only while the title's row was not played after this time (a late final position of an ended
    ///     session: another device's progress or completion since the session's last save wins). Nothing is written — an empty
    ///     <c>StateChange</c>, no event — when it was.
    /// </param>
    /// <param name="writerSessionId">
    ///     The playback session whose report or <c>DELETE</c> this is — every <c>changed[]</c> entry of the write (its
    ///     event and the returned change) carries <c>writer: { sessionId }</c>. Null for any other caller.
    /// </param>
    public Task<PlayerOutcome<StateChangeView>> SaveProgressAsync(PlayerPrincipal principal, int itemId, double positionSeconds, int? fileId,
                                                                   double? creditsStartSeconds, bool countPlay, double minimumResumeSeconds,
                                                                   CancellationToken cancellationToken, DateTime? notPlayedAfter = null,
                                                                   string? writerSessionId = null)
        => WriteAsync(principal, itemId, async (db, item, rows, now) =>
        {
            if (item.Type is not (CatalogItemType.Movie or CatalogItemType.Episode))
                return PlayerFailure.BadRequest("Progress applies to movies and episodes only.");
            // The played version must be one of this item's versions the profile may use: no caller can store a foreign
            // LastFileId (it decides resume, edition checks and multi-episode completion). The same read gives the
            // played version's duration, which the completion threshold and the clamp use (a 2 h 40 extended cut next to a 2 h
            // theatrical default is not watched at 1 h 48).
            var duration = item.DurationSeconds;
            if (fileId is { } played)
            {
                var version = await PlayerPolicy.VersionsOf(db, principal, item.Id).Where(f => f.Id == played)
                                                .Select(f => new { f.DurationSeconds }).FirstOrDefaultAsync(cancellationToken);
                if (version == null) return PlayerFailure.BadRequest("fileId is not a version of this title.");
                duration = version.DurationSeconds ?? item.DurationSeconds;
            }
            // Checked under the profile's lock, on the row loaded in this unit of work: no other write of the profile can interleave.
            if (notPlayedAfter is { } limit && rows.Find(item.Id) is { LastPlayedAt: { } lastPlayed } && lastPlayed > limit)
                return new Touched([], null);
            var complete = PlaybackRules.IsComplete(positionSeconds, duration, creditsStartSeconds);
            if (!complete && positionSeconds < minimumResumeSeconds) return new Touched([], null);

            var row = rows.Ensure(item.Id);
            if (complete) Complete(row, now, countPlay);
            else ApplyPosition(row, positionSeconds, duration, creditsStartSeconds, now);
            if (fileId != null) row.LastFileId = fileId;
            await rows.PlayedAsync(item, now, cancellationToken);
            var siblings = complete ? await rows.FollowFileAsync(principal, item, fileId, true, countPlay, cancellationToken) : [];
            return new Touched([item.Id, .. item.Ancestors, .. siblings], ShowOf(item));
        }, cancellationToken, writerSessionId);

    /******************************************************************
     *  StateChange
     ******************************************************************/

    /// <summary>
    ///     The contract <c>StateChange</c> for <paramref name="touched"/> (first 200, in order; hidden ids dropped) with their
    ///     current <c>userState</c>, and the NextUp episode of <paramref name="showId"/> (the first episode when nothing
    ///     was watched; <see langword="null"/> when caught up or no show).
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="touched"> Changed items (the item, its ancestors, affected seasons and leaves). </param>
    /// <param name="showId"> The touched show, if any. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<StateChangeView> BuildChangeAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<int> touched,
                                                               int? showId, CancellationToken cancellationToken)
    {
        var ordered   = touched.Distinct().ToList();
        var truncated = ordered.Count > PlaybackRules.MaxChanged;
        var listed    = ordered.Take(PlaybackRules.MaxChanged).ToArray();

        var types = listed.Length == 0
            ? new Dictionary<int, CatalogItemType>()
            : await PlayerPolicy.Items(db, principal).Where(i => listed.Contains(i.Id)).Select(i => new { i.Id, i.Type })
                                .ToDictionaryAsync(i => i.Id, i => i.Type, cancellationToken);
        var visible = listed.Where(types.ContainsKey).Select(id => (id, types[id])).ToList();
        var states  = await UserStates.ReadAsync(db, principal, visible, cancellationToken);
        var changed = visible.Select(entry => new ChangedStateView(entry.id, states[entry.id])).ToList();

        ItemSummaryView? next = null;
        if (showId is { } show)
        {
            var picks = await NextUpResolver.ResolveAsync(db, principal, [show], firstWhenUnwatched: true, cancellationToken);
            if (picks.TryGetValue(show, out var pick))
                next = (await ItemSummaries.LoadAsync(db, principal, [pick.EpisodeId], cancellationToken)).FirstOrDefault();
        }
        return new StateChangeView(changed, truncated, next);
    }

    /******************************************************************
     *  Rules
     ******************************************************************/

    private static void Complete(UserItemState row, DateTime now, bool countPlay)
    {
        if (!row.Completed && countPlay) row.PlayCount += 1;
        row.Completed       = true;
        row.PositionSeconds = 0;
        row.LastPlayedAt    = now;
        row.UpdatedAt       = now;
    }

    private static void Unwatch(UserItemState row, DateTime now)
    {
        row.Completed       = false;
        row.PositionSeconds = 0;
        row.PlayCount       = 0;
        row.UpdatedAt       = now;
    }

    /// <summary> Applies a position; returns whether it counts as playing (position &gt; 0 or completion). </summary>
    private static bool ApplyPosition(UserItemState row, double position, double? duration, double? creditsStart, DateTime now)
    {
        if (PlaybackRules.IsComplete(position, duration, creditsStart))
        {
            // A position reaching the end counts a play only for a title never counted: a re-watch's (or a seek's) second
            // pass is the same viewing. Explicit completions and sessions count through countPlay.
            Complete(row, now, countPlay: row.PlayCount == 0);
            return true;
        }
        row.UpdatedAt = now;
        if (position <= 0)
        {
            row.PositionSeconds = 0;
            return false;
        }
        // A position before the end of a watched title is a re-watch in progress: it resumes (and shows in Continue).
        row.PositionSeconds = duration is > 0 ? Math.Min(position, duration.Value) : position;
        row.Completed       = false;
        row.LastPlayedAt    = now;
        return true;
    }

    private static void SetListed(UserItemState row, bool listed, DateTime now)
    {
        row.InMyList      = listed;
        row.MyListAddedAt = listed ? row.MyListAddedAt ?? now : null;
        row.UpdatedAt     = now;
    }

    private static void Stamp(UserItemState row, DateTime now)
    {
        if (row.LastPlayedAt == null || row.LastPlayedAt < now) row.LastPlayedAt = now;
        row.UpdatedAt = now;
    }

    /// <summary>
    ///     The duration of <paramref name="fileId"/> when it is a version of <paramref name="item"/> (one indexed
    ///     read), else <see langword="null"/>.
    /// </summary>
    private static async Task<double?> VersionDurationAsync(MediaServerDbContext db, ItemFacts item, int? fileId, CancellationToken cancellationToken)
    {
        if (fileId is not { } id) return null;
        int itemId = item.Id;
        return await (from link in db.CatalogItemFiles
                      join file in db.LibraryFiles on link.LibraryFileId equals file.Id
                      where link.CatalogItemId == itemId && link.LibraryFileId == id
                      select file.DurationSeconds).FirstOrDefaultAsync(cancellationToken);
    }

    private static int? ShowOf(ItemFacts item) => item.Type switch
    {
        CatalogItemType.Show    => item.Id,
        CatalogItemType.Season  => item.ParentId,
        CatalogItemType.Episode => item.GrandparentId,
        _                       => null,
    };

    private static string Snapshot(string title) => title.Length <= 1024 ? title : title[..1024];

    /******************************************************************
     *  Bulk writes
     ******************************************************************/

    /// <summary> A profile's state rows inside <see cref="UnderProfileLockAsync{T}"/>: read when asked, created on first use. </summary>
    public sealed class ProfileRows
    {
        private readonly StateRows _rows;

        internal ProfileRows(object rows) => _rows = (StateRows)rows;

        /// <summary> Reads the profile's rows of <paramref name="itemIds"/> (those not read yet). </summary>
        /// <param name="itemIds"> Catalog item ids. </param>
        /// <param name="cancellationToken"> Cancellation. </param>
        public Task LoadAsync(IEnumerable<int> itemIds, CancellationToken cancellationToken) => _rows.LoadAsync(itemIds, cancellationToken);

        /// <summary> The read row of <paramref name="itemId"/>, or <see langword="null"/> (none is created). </summary>
        /// <param name="itemId"> A catalog item. </param>
        public UserItemState? Find(int itemId) => _rows.Find(itemId);

        /// <summary> The row of <paramref name="itemId"/>, created when the profile has none (load it first). </summary>
        /// <param name="itemId"> A catalog item. </param>
        public UserItemState Ensure(int itemId) => _rows.Ensure(itemId);
    }

    /// <summary>
    ///     A bulk write to one profile's state (the watch-history import): <paramref name="work"/> runs under the profile's lock — the
    ///     one every state write takes, so a playback session's progress and a bulk write never interleave — in one transaction. It
    ///     reads the rows it needs now (never a copy read before the lock), changes them and may add rows of its own through the
    ///     context; anything changed is then saved and the profile's revision moves, so cached views revalidate (no per-item
    ///     <c>userState.changed</c>: a client re-reads what it shows).
    /// </summary>
    /// <param name="userId"> The profile. </param>
    /// <param name="work"> Reads, decides and changes (context, rows, UTC now). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    /// <typeparam name="T"> What <paramref name="work"/> answers. </typeparam>
    public async Task<T> UnderProfileLockAsync<T>(int userId, Func<MediaServerDbContext, ProfileRows, DateTime, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        var gate = _locks[(userId & int.MaxValue) % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var now = _clock.GetUtcNow().UtcDateTime;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var result = await work(db, new ProfileRows(new StateRows(db, userId, now)), now);
            if (db.ChangeTracker.HasChanges())
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                _notifier.Bump(userId);
            }
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /******************************************************************
     *  Unit of work
     ******************************************************************/

    private async Task<PlayerOutcome<StateChangeView>> WriteAsync(PlayerPrincipal principal, int itemId,
                                                                   Func<MediaServerDbContext, ItemFacts, StateRows, DateTime, Task<PlayerOutcome<Touched>>> work,
                                                                   CancellationToken cancellationToken, string? writerSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var gate = _locks[(principal.UserId & int.MaxValue) % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var item = await PlayerPolicy.Items(db, principal).Where(i => i.Id == itemId)
                .Select(i => new ItemFacts(i.Id, i.Type, i.ParentId, i.GrandparentId, i.DurationSeconds, i.Title, i.DefaultFileId))
                .FirstOrDefaultAsync(cancellationToken);
            if (item == null) return PlayerFailure.NotFound("Item not found.");

            var now  = _clock.GetUtcNow().UtcDateTime;
            var rows = new StateRows(db, principal.UserId, now);
            await rows.LoadAsync([item.Id, .. item.Ancestors], cancellationToken);

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // A principal validated under an older profile Version (a playback session created before a restriction change)
            // must not write or publish under the policy it carries.
            var version = await db.PlayerUsers.Where(u => u.Id == principal.UserId).Select(u => (int?)u.Version).FirstOrDefaultAsync(cancellationToken);
            if (version != principal.UserVersion) return PlayerFailure.Unauthorized("Your sign-in has expired or was revoked. Sign in again.");
            var outcome = await work(db, item, rows, now);
            if (!outcome.Succeeded) return outcome.Failure!;
            var touched = outcome.Value!;
            if (touched.Ids.Count == 0) return StateChangeView.None;

            var wrote = db.ChangeTracker.HasChanges();
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsConstraintFailure(ex))
            {
                // The item (or an ancestor) was merged away or purged between the lookup and the write (FK constraint).
                // Anything else (a busy database …) is a server error, not "not found".
                return PlayerFailure.NotFound("Item not found.");
            }

            var change = await BuildChangeAsync(db, principal, touched.Ids, touched.ShowId, cancellationToken);
            // Who wrote (a playback session's progress or DELETE), and whether anything was written — the session's
            // progress answer says exactly that (stored), with the stamp this very change carries.
            if (writerSessionId != null)
            {
                var writer = new StateWriterView(writerSessionId);
                change = change with { Changed = change.Changed.Select(entry => entry with { Writer = writer }).ToList() };
            }
            change = change with { Written = wrote };
            if (wrote) _notifier.Publish(principal.UserId, change);
            return change;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary> Whether a failed save was an SQLite constraint violation (error 19), e.g. a foreign key to a deleted item. </summary>
    private static bool IsConstraintFailure(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
            if (current is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 }) return true;
        return false;
    }

    /// <summary> The item being written, with what the rules need. </summary>
    private sealed record ItemFacts(int Id, CatalogItemType Type, int? ParentId, int? GrandparentId, double? DurationSeconds, string Title, int? DefaultFileId)
    {
        /// <summary> Season + show of an episode, album + artist of a track, show of a season, artist of an album. </summary>
        public IReadOnlyList<int> Ancestors => Type switch
        {
            CatalogItemType.Episode or CatalogItemType.Track => new[] { ParentId, GrandparentId }.OfType<int>().ToArray(),
            CatalogItemType.Season or CatalogItemType.Album  => ParentId is { } parent ? [parent] : [],
            _                                               => [],
        };
    }

    /// <summary> What an operation touched (for the StateChange). </summary>
    private sealed record Touched(IReadOnlyList<int> Ids, int? ShowId);

    /// <summary> The profile's tracked state rows of one unit of work, created on first use. </summary>
    private sealed class StateRows(MediaServerDbContext db, int userId, DateTime now)
    {
        private readonly Dictionary<int, UserItemState> _rows = new();

        public async Task LoadAsync(IEnumerable<int> itemIds, CancellationToken cancellationToken)
        {
            var missing = itemIds.Where(id => !_rows.ContainsKey(id)).Distinct().ToArray();
            if (missing.Length == 0) return;
            foreach (var chunk in missing.Chunk(500))
                foreach (var row in await db.UserItemStates.Where(s => s.PlayerUserId == userId && chunk.Contains(s.CatalogItemId)).ToListAsync(cancellationToken))
                    _rows[row.CatalogItemId] = row;
        }

        /// <summary> The loaded row of <paramref name="itemId"/>, or <see langword="null"/> when the profile has none (none is created). </summary>
        public UserItemState? Find(int itemId) => _rows.GetValueOrDefault(itemId);

        public UserItemState Ensure(int itemId)
        {
            if (_rows.TryGetValue(itemId, out var row)) return row;
            row = new UserItemState { PlayerUserId = userId, CatalogItemId = itemId, UpdatedAt = now };
            db.UserItemStates.Add(row);
            _rows[itemId] = row;
            return row;
        }

        /// <summary>
        ///     Applies a completion (<paramref name="completed"/>) or an un-watch to the profile's other visible episodes of
        ///     <paramref name="item"/>'s show that share its file — <paramref name="fileId"/> when it is one of the
        ///     episode's files, else its default version. Returns their ids (none for movies or single-episode files).
        /// </summary>
        public async Task<List<int>> FollowFileAsync(PlayerPrincipal principal, ItemFacts item, int? fileId, bool completed, bool countPlay,
                                                     CancellationToken cancellationToken)
        {
            if (item.Type != CatalogItemType.Episode || item.GrandparentId is not { } showId) return [];
            int itemId = item.Id;
            var file = fileId != null && await db.CatalogItemFiles.AnyAsync(l => l.CatalogItemId == itemId && l.LibraryFileId == fileId, cancellationToken)
                ? fileId
                : item.DefaultFileId;
            if (file is not { } shared) return [];

            var linked   = db.CatalogItemFiles.Where(l => l.LibraryFileId == shared && l.CatalogItemId != itemId).Select(l => l.CatalogItemId);
            var siblings = await PlayerPolicy.Items(db, principal)
                .Where(e => e.Type == CatalogItemType.Episode && e.GrandparentId == showId && linked.Contains(e.Id))
                .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index).ThenBy(e => e.Id)
                .Select(e => e.Id).ToListAsync(cancellationToken);
            if (siblings.Count == 0) return [];
            await LoadAsync(siblings, cancellationToken);
            foreach (var id in siblings)
            {
                var row = Ensure(id);
                if (completed) Complete(row, now, countPlay);
                else Unwatch(row, now);
            }
            return siblings;
        }

        /// <summary> A leaf was played: stamp its ancestors and clear "hidden from Continue" on it and its show. </summary>
        public async Task PlayedAsync(ItemFacts item, DateTime at, CancellationToken cancellationToken)
        {
            await LoadAsync(item.Ancestors, cancellationToken);
            foreach (var ancestor in item.Ancestors) Stamp(Ensure(ancestor), at);
            foreach (var id in item.Type == CatalogItemType.Episode && item.GrandparentId is { } show ? [item.Id, show] : new[] { item.Id })
                if (_rows.TryGetValue(id, out var row) && row.HiddenFromContinueAt != null)
                {
                    row.HiddenFromContinueAt = null;
                    row.UpdatedAt            = at;
                }
        }
    }
}
